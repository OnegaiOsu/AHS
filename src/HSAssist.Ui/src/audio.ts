// Playback on one Web Audio clock: the song (or the song without drums) and the sample pattern are
// scheduled against the same AudioContext time, so they stay sample-accurate to each other.
//
// The engine is the only owner of sound: starting anything (the song, a sample preview, a sound
// group's audition) first stops everything else. Every start belongs to a "generation"; work that
// was still loading when something newer started (a sample buffer, the song file) finds its
// generation stale and never plays, so nothing can leak in after a stop.
import { useSyncExternalStore } from 'react'
import { api, type ClipTrim, type Hit, type Project } from './api'

export type SourceMode = 'original' | 'pattern' | 'layered' | 'replaced'

/** Slider positions 0..1 (gain is the square, so the middle of a slider sounds like half as loud). */
export type Levels = { master: number; song: number; drums: number; lanes: Record<string, number> }

/**
 * Mixer channels: the song, the sample pattern, the separated drum stem and each kit stem
 * (kit_kick, kit_snare, ...). Mute and solo are per listening session; stems start muted.
 */
export type Channel = { mute: boolean; solo: boolean }
export type Channels = Record<string, Channel>
export const STEM_CHANNELS = (stems: string[]) => ['drums', ...stems.map(s => `kit_${s}`)]

/** A sample heard in place of a lane's own while the song plays (live audition in the picker). */
export type Trial = { lane: string; path: string } | null

/** What is sounding now: the song, one sample (tag = its path), or a group's audition (tag = group id). */
export type Playback = { kind: 'song' | 'sample' | 'clips'; tag?: string } | null

export const DEFAULT_LEVELS: Levels = { master: 0.85, song: 1, drums: 0.95, lanes: {} }
const LEVELS_KEY = 'hsassist.levels'

const LOOKAHEAD = 0.25     // seconds of pattern scheduled ahead of the playhead
const TICK_MS = 40

/** Slider position to linear gain. */
export const gainOf = (level: number) => level * level

/** Stems that are not muted (and so play with the song). */
const STEM_NAMES_PLAYING = (engine: { stemChannels: string[]; channel: (n: string) => Channel }) =>
  engine.stemChannels.filter(s => !engine.channel(s).mute)

function loadLevels(): Levels {
  try {
    const saved = JSON.parse(localStorage.getItem(LEVELS_KEY) ?? 'null')
    if (saved && typeof saved === 'object') return { ...DEFAULT_LEVELS, ...saved, lanes: { ...(saved.lanes ?? {}) } }
  } catch { /* storage unavailable: defaults */ }
  return { ...DEFAULT_LEVELS, lanes: {} }
}

export class AudioEngine {
  private readonly context = new AudioContext({ latencyHint: 'interactive' })
  private readonly masterGain = this.context.createGain()
  private readonly limiter = this.context.createDynamicsCompressor()
  private readonly songGain = this.context.createGain()
  private readonly patternGain = this.context.createGain()
  private readonly laneGains = new Map<string, GainNode>()
  private readonly buffers = new Map<string, Promise<AudioBuffer>>()
  private readonly listeners = new Set<() => void>()
  private sources: AudioScheduledSourceNode[] = []
  private timer: number | null = null
  private generation = 0
  private startedAt = 0          // context time when song position `offset` was playing
  private offset = 0
  private scheduledUntil = 0      // song time up to which pattern hits are scheduled
  private project: Project | null = null
  private snapshot: { now: Playback; levels: Levels; trial: Trial; channels: Channels }
  private readonly stemGains = new Map<string, GainNode>()

  mode: SourceMode = 'layered'
  /** A click on every beat of the project's grid while the song plays (the control bar's Click). */
  private metronome = false
  setMetronome(on: boolean) {
    if (this.metronome === on) return
    this.metronome = on
    if (this.native) this.sendNativeMix()
    else void this.refresh()
  }
  loop: { start: number; end: number } | null = null
  muted = new Set<string>()

  // ---- Native playback (Settings > Arrangement playback: the app's own output, WASAPI or ASIO) ----
  // The server mixes and plays; this side sends the mixer state with each command and follows the
  // server's position (polled, and run on between polls).
  private native = false
  private nativePosition = 0
  private nativeAt = 0
  private nativePoll: number | null = null
  private nativeMixTimer: number | null = null
  /** Waiting for the engine to start: the playhead holds still until it does (no run-ahead, no jump back). */
  private nativeStarting = false
  /** Where native playback reports a failure (set by the app). */
  private onError: (message: string) => void = () => {}
  setOnError(report: (message: string) => void) { this.onError = report }
  get backend(): 'browser' | 'native' { return this.native ? 'native' : 'browser' }
  setBackend(backend: 'browser' | 'native') {
    if ((backend === 'native') === this.native) return
    this.stopAll()
    this.native = backend === 'native'
    this.update({})          // the control bar shows which one plays
    if (this.native) this.prepareNative()
  }

  /** Live playback: gets the open project ready in the engine (audio decoded, plug-ins loaded) before the first Play. */
  prepareNative() {
    if (this.native && this.project) void this.nativeCall('POST', '/api/engine/prepare')
  }

  private nativeMix() {
    const { master, song, drums } = this.levels
    return {
      mode: this.mode, loop: this.loop ? [this.loop.start, this.loop.end] : null, metronome: this.metronome,
      master: gainOf(master), song: this.audible('song') ? gainOf(song) : 0, pattern: this.audible('pattern') ? gainOf(drums) : 0,
      stems: Object.fromEntries(STEM_NAMES_PLAYING(this).map(s => [s, this.audible(s) ? gainOf(this.stemLevel(s)) : 0])),
      lanes: Object.fromEntries((this.project?.instruments ?? []).map(i => [i.id, gainOf(this.laneLevel(i.id))])),
      mutedLanes: [...this.muted], trial: this.trial,
    }
  }

  private async nativeCall(method: string, url: string, body?: unknown): Promise<{ playing: boolean; position: number; now: string | null; nowTag: string | null; error: string | null } | null> {
    try {
      const response = await fetch(url, { method, headers: body === undefined ? undefined : { 'Content-Type': 'application/json' }, body: body === undefined ? undefined : JSON.stringify(body) })
      const result = await response.json()
      if (!response.ok) { this.onError(result.error ?? `${response.status} ${response.statusText}`); return null }
      if (result.error) this.onError(`Native playback: ${result.error}`)
      return result
    } catch (e) {
      this.onError((e as Error).message)
      return null
    }
  }

  /** Follows the server while something plays: its position, and when it stops by itself. */
  private followNative(generation: number) {
    if (this.nativePoll !== null) window.clearInterval(this.nativePoll)
    this.nativePoll = window.setInterval(async () => {
      const state = await this.nativeCall('GET', '/api/engine')
      if (!state || generation !== this.generation) return
      if (state.playing) { this.nativePosition = state.position; this.nativeAt = performance.now() }
      else if (!state.now && this.now) {
        if (this.now.kind === 'song') this.offset = state.position
        if (this.nativePoll !== null) window.clearInterval(this.nativePoll)
        this.nativePoll = null
        this.update({ now: null })
      }
    }, 120)
  }

  private sendNativeMix() {
    if (!this.native || !this.now) return
    if (this.nativeMixTimer !== null) window.clearTimeout(this.nativeMixTimer)
    this.nativeMixTimer = window.setTimeout(() => void this.nativeCall('PUT', '/api/engine/mix', this.nativeMix()), 30)
  }

  constructor() {
    // Song and pattern meet in a peak limiter (like the MP3 export's), so stacked samples never
    // clip; the master volume after it is only the listening level.
    this.limiter.threshold.value = -1
    this.limiter.knee.value = 0
    this.limiter.ratio.value = 20
    this.limiter.attack.value = 0.003
    this.limiter.release.value = 0.08
    this.limiter.connect(this.masterGain)
    this.masterGain.connect(this.context.destination)
    this.songGain.connect(this.limiter)
    this.patternGain.connect(this.limiter)
    this.snapshot = { now: null, levels: loadLevels(), trial: null, channels: { song: { mute: false, solo: false }, pattern: { mute: false, solo: false } } }
    this.applyLevels()
  }

  // ---- State for React -------------------------------------------------------------------

  subscribe = (listener: () => void) => {
    this.listeners.add(listener)
    return () => { this.listeners.delete(listener) }
  }

  getSnapshot = () => this.snapshot

  private update(change: Partial<{ now: Playback; levels: Levels; trial: Trial; channels: Channels }>) {
    this.snapshot = { ...this.snapshot, ...change }
    for (const listener of this.listeners) listener()
  }

  get now(): Playback { return this.snapshot.now }
  get trial(): Trial { return this.snapshot.trial }

  /**
   * Live audition: while the song plays, a lane's hits play this sample instead of its own, from the
   * next hit on, without stopping anything. Cleared by using a sample or going back.
   */
  setTrial(lane: string, path: string) {
    if (this.native) { this.update({ trial: { lane, path } }); this.sendNativeMix(); return }
    void this.load(api.sampleUrl(path))      // fetched now, so the next hit already has it
    this.update({ trial: { lane, path } })
  }

  clearTrial() { if (this.trial) { this.update({ trial: null }); this.sendNativeMix() } }
  get levels(): Levels { return this.snapshot.levels }
  get playing() { return this.snapshot.now?.kind === 'song' }

  /** Current song position in seconds. */
  get position(): number {
    if (!this.playing) return this.offset
    if (this.native) {
      if (this.nativeStarting) return this.nativePosition
      const t = this.nativePosition + (performance.now() - this.nativeAt) / 1000
      return this.loop && t >= this.loop.end ? this.loop.start + ((t - this.loop.start) % (this.loop.end - this.loop.start)) : t
    }
    const t = this.offset + (this.context.currentTime - this.startedAt)
    return this.loop && t >= this.loop.end ? this.loop.start + ((t - this.loop.start) % (this.loop.end - this.loop.start)) : t
  }

  setProject(project: Project) { this.project = project }

  /**
   * Lane automation for playback: a hit takes the lane's volume (percent), pan and pitch at its
   * start, rounded as the export rounds them, so what plays here is what osu! will play.
   */
  private automation: ((lane: string, time: number) => { volume: number; pan: number; pitch: number }) | null = null
  setAutomation(automation: ((lane: string, time: number) => { volume: number; pan: number; pitch: number }) | null) { this.automation = automation }

  // ---- Levels ----------------------------------------------------------------------------

  setLevel(key: 'master' | 'song' | 'drums', value: number) {
    this.saveLevels({ ...this.levels, [key]: value })
  }

  setLaneLevel(lane: string, value: number) {
    this.saveLevels({ ...this.levels, lanes: { ...this.levels.lanes, [lane]: value } })
  }

  laneLevel(lane: string) { return this.levels.lanes[lane] ?? 1 }

  /** The levels saved with a project: song, drums and each lane (the master stays the listening level). */
  projectLevels(): Record<string, number> {
    const { song, drums, lanes } = this.levels
    return { song, drums, ...Object.fromEntries(Object.entries(lanes).map(([lane, v]) => [`lane.${lane}`, v])) }
  }

  applyProjectLevels(saved: Record<string, number>) {
    const lanes: Record<string, number> = {}
    for (const [key, v] of Object.entries(saved)) if (key.startsWith('lane.')) lanes[key.slice(5)] = v
    this.saveLevels({ ...this.levels, song: saved.song ?? this.levels.song, drums: saved.drums ?? this.levels.drums, lanes })
  }

  private saveLevels(levels: Levels) {
    this.update({ levels })
    this.applyLevels()
    try { localStorage.setItem(LEVELS_KEY, JSON.stringify(levels)) } catch { /* not remembered */ }
  }

  private applyLevels() {
    this.sendNativeMix()
    const { master, song, drums } = this.levels
    const now = this.context.currentTime
    // Short ramps, so dragging a slider never clicks.
    this.masterGain.gain.setTargetAtTime(gainOf(master), now, 0.015)
    this.songGain.gain.setTargetAtTime(this.audible('song') ? gainOf(song) : 0, now, 0.015)
    this.patternGain.gain.setTargetAtTime(this.audible('pattern') ? gainOf(drums) : 0, now, 0.015)
    for (const [lane, node] of this.laneGains) node.gain.setTargetAtTime(gainOf(this.laneLevel(lane)), now, 0.015)
    for (const [stem, node] of this.stemGains) node.gain.setTargetAtTime(this.audible(stem) ? gainOf(this.stemLevel(stem)) : 0, now, 0.015)
  }

  // ---- Mixer -------------------------------------------------------------------------------

  get channels(): Channels { return this.snapshot.channels }

  channel(name: string): Channel { return this.channels[name] ?? { mute: name !== 'song' && name !== 'pattern', solo: false } }

  /** Heard: not muted, and soloed if anything is soloed. */
  audible(name: string) {
    const anySolo = Object.values(this.channels).some(c => c.solo)
    const c = this.channel(name)
    return !c.mute && (!anySolo || c.solo)
  }

  stemLevel(stem: string) { return this.levels.lanes[`stem.${stem}`] ?? 1 }

  setStemLevel(stem: string, value: number) { this.setLaneLevel(`stem.${stem}`, value) }

  /** Mute or solo a channel. A stem that starts sounding while the song plays joins it in sync. */
  async setChannel(name: string, change: Partial<Channel>) {
    const wasPlaying = this.playing
    const before = STEM_NAMES_PLAYING(this)
    this.update({ channels: { ...this.channels, [name]: { ...this.channel(name), ...change } } })
    this.applyLevels()
    const added = STEM_NAMES_PLAYING(this).filter(s => !before.includes(s))
    if (wasPlaying && added.length > 0) {
      await Promise.all(added.map(s => this.load(`/api/audio/${s}`)))      // loaded first, so the restart is instant
      await this.refresh()
    }
  }

  private stems: string[] = []

  /** The song's kit stems (from the project), so the mixer knows which channels exist. */
  setStems(stems: string[]) { this.stems = stems }

  get stemChannels() { return STEM_CHANNELS(this.stems) }

  private stemGain(stem: string): GainNode {
    let node = this.stemGains.get(stem)
    if (!node) {
      node = this.context.createGain()
      node.gain.value = this.audible(stem) ? gainOf(this.stemLevel(stem)) : 0
      node.connect(this.limiter)
      this.stemGains.set(stem, node)
    }
    return node
  }

  private laneGain(lane: string): GainNode {
    let node = this.laneGains.get(lane)
    if (!node) {
      node = this.context.createGain()
      node.gain.value = gainOf(this.laneLevel(lane))
      node.connect(this.patternGain)
      this.laneGains.set(lane, node)
    }
    return node
  }

  // ---- Starting and stopping ---------------------------------------------------------------

  /** Stops every sound the engine has started or is about to start. */
  stopAll() {
    if (this.playing) this.offset = this.position
    this.generation++
    if (this.native) {
      if (this.nativePoll !== null) window.clearInterval(this.nativePoll)
      this.nativePoll = null
      if (this.now) void this.nativeCall('POST', '/api/engine/stop')
    }
    if (this.timer !== null) window.clearInterval(this.timer)
    this.timer = null
    for (const s of this.sources) { try { s.stop() } catch { /* never started or already ended */ } }
    this.sources = []
    if (this.now) this.update({ now: null })
  }

  /** Stops playback (the playhead stays where it is). */
  stop() { this.stopAll() }

  /**
   * Auditions a sample. While the song plays and a lane is given, it is heard in place of that lane's
   * sample inside the loop (see setTrial); otherwise it plays once. With `toggle`, playing the same
   * one-shot again stops it.
   */
  /** Each lane's sample box (start, end, gain), as the export bakes it. */
  private clips: Record<string, ClipTrim> = {}
  setClips(clips: Record<string, ClipTrim>) { this.clips = clips }
  /** The playable bounds of a buffer under a sample box: offset and duration in seconds, and linear gain. */
  private bounds(buffer: AudioBuffer, trim?: ClipTrim): { offset: number; duration?: number; gain: number } {
    if (!trim) return { offset: 0, gain: 1 }
    const offset = Math.min(buffer.duration, Math.max(0, trim.startMs / 1000))
    const end = trim.endMs > 0 ? Math.min(buffer.duration, trim.endMs / 1000) : buffer.duration
    return { offset, duration: Math.max(0.001, end - offset), gain: Math.pow(10, trim.gainDb / 20) }
  }

  /** Plays a sample once through a sample box (the clip view's Play). */
  async previewClip(path: string, trim: ClipTrim) {
    this.stopAll()
    const generation = this.generation
    if (this.native) {
      this.update({ now: { kind: 'sample', tag: path } })
      if (await this.nativeCall('POST', '/api/engine/preview', { path, startMs: trim.startMs, endMs: trim.endMs, gainDb: trim.gainDb })) this.followNative(generation)
      else this.update({ now: null })
      return
    }
    const buffer = await this.load(api.sampleUrl(path))
    await this.context.resume()
    if (generation !== this.generation) return
    const { offset, duration, gain } = this.bounds(buffer, trim)
    const node = this.context.createGain()
    node.gain.value = gain
    node.connect(this.masterGain)
    const source = this.start(buffer, node, this.context.currentTime, offset, duration)
    this.update({ now: { kind: 'sample', tag: path } })
    source.onended = () => { if (generation === this.generation) this.stopAll() }
  }

  async preview(path: string, toggle = true, lane?: string) {
    if (lane && this.playing) { this.setTrial(lane, path); return }
    if (toggle && this.now?.kind === 'sample' && this.now.tag === path) { this.stopAll(); return }
    this.stopAll()
    const generation = this.generation
    if (this.native) {
      this.update({ now: { kind: 'sample', tag: path } })
      if (await this.nativeCall('POST', '/api/engine/preview', { path })) this.followNative(generation)
      else this.update({ now: null })
      return
    }
    const buffer = await this.load(api.sampleUrl(path))
    await this.context.resume()
    if (generation !== this.generation) return
    const source = this.start(buffer, this.masterGain, this.context.currentTime)
    this.update({ now: { kind: 'sample', tag: path } })
    source.onended = () => { if (generation === this.generation) this.stopAll() }
  }

  /** Plays short cuts of the drum stem one after another (a sound group's audition). */
  async playClips(tag: string, times: number[], length = 0.3, gap = 0.15) {
    this.stopAll()
    const generation = this.generation
    this.update({ now: { kind: 'clips', tag } })
    if (this.native) {
      if (await this.nativeCall('POST', '/api/engine/clips', { times, length, gap, tag })) this.followNative(generation)
      else this.update({ now: null })
      return
    }
    const drums = await this.load('/api/audio/drums')
    await this.context.resume()
    if (generation !== this.generation) return
    let when = this.context.currentTime + 0.05
    let last: AudioBufferSourceNode | null = null
    for (const t of times) {
      const gain = this.context.createGain()
      gain.gain.setValueAtTime(1, when + length - 0.01)
      gain.gain.linearRampToValueAtTime(0, when + length)
      gain.connect(this.masterGain)
      last = this.start(drums, gain, when, Math.max(0, t - 0.005), length)
      when += length + gap
    }
    if (last) last.onended = () => { if (generation === this.generation) this.stopAll() }
    else this.stopAll()
  }

  async play(from: number) {
    this.stopAll()
    const generation = this.generation
    this.offset = from
    this.startedAt = this.context.currentTime
    this.update({ now: { kind: 'song' } })
    if (this.native) {
      this.nativePosition = from
      this.nativeStarting = true
      const state = await this.nativeCall('POST', '/api/engine/play', { from, mix: this.nativeMix() })
      this.nativeStarting = false
      if (generation !== this.generation) return
      if (!state) { this.update({ now: null }); return }
      this.nativePosition = state.position
      this.nativeAt = performance.now()
      this.followNative(generation)
      return
    }
    await this.context.resume()
    const songUrl = this.mode === 'replaced' ? '/api/audio/nodrums' : '/api/audio/song'
    const song = this.mode === 'pattern' ? null : await this.load(songUrl)
    if (generation !== this.generation) return
    this.startedAt = this.context.currentTime + 0.05
    this.scheduledUntil = from
    if (song) this.startSong(song, from, this.startedAt)
    // Stems that are not muted play along, on the same clock (they were loaded when unmuted).
    for (const stem of STEM_NAMES_PLAYING(this)) {
      const buffer = await this.load(`/api/audio/${stem}`)
      if (generation !== this.generation) return
      this.startLooping(buffer, this.stemGain(stem), from, this.startedAt)
    }
    this.timer = window.setInterval(() => this.schedule(generation), TICK_MS)
    this.schedule(generation)
  }

  /** Moves the playhead; keeps playing if it was playing. */
  async seek(time: number) {
    if (this.playing) await this.play(time)
    else this.offset = time
  }

  /** Re-applies mode, mutes or hits while playing (edits never stop playback). */
  async refresh() {
    if (this.playing) await this.play(this.position)
  }

  private start(buffer: AudioBuffer, destination: AudioNode, when: number, offset = 0, duration?: number) {
    const source = this.context.createBufferSource()
    source.buffer = buffer
    source.connect(destination)
    source.start(Math.max(when, this.context.currentTime), offset, duration)
    this.sources.push(source)
    source.addEventListener('ended', () => { this.sources = this.sources.filter(s => s !== source) })
    return source
  }

  private startSong(buffer: AudioBuffer, from: number, when: number) {
    this.startLooping(buffer, this.songGain, from, when)
  }

  /** A whole-song buffer from song position `from`, at context time `when`, looping with the loop. */
  private startLooping(buffer: AudioBuffer, destination: AudioNode, from: number, when: number) {
    const source = this.context.createBufferSource()
    source.buffer = buffer
    source.connect(destination)
    if (this.loop) {
      source.loop = true
      source.loopStart = this.loop.start
      source.loopEnd = this.loop.end
    }
    source.start(when, Math.max(0, from))
    this.sources.push(source)
  }

  /** Schedules the pattern hits that fall in the next LOOKAHEAD seconds (wrapping around the loop). */
  private schedule(generation: number) {
    const project = this.project
    if (!project || generation !== this.generation) return
    const now = this.offset + (this.context.currentTime - this.startedAt)
    if (!this.loop && now > project.song.duration + 2) { this.stopAll(); this.offset = project.song.duration; return }
    // The original song alone plays no pattern hits (the metronome still clicks).
    const hits = this.mode === 'original' ? [] : project.hits
    const horizon = now + LOOKAHEAD
    while (this.scheduledUntil < horizon) {
      const from = this.scheduledUntil
      const to = Math.min(horizon, this.loop ? this.wrapEnd(from) : horizon)
      for (const hit of hits) {
        const songTime = this.loopTime(hit.output, from)
        if (songTime === null || songTime < from || songTime >= to) continue
        void this.trigger(hit, this.startedAt + (songTime - this.offset), generation)
      }
      if (this.metronome)
        project.grid.beatTimes.forEach((beat, i) => {
          const songTime = this.loopTime(beat, from)
          if (songTime === null || songTime < from || songTime >= to) return
          this.click(this.startedAt + (songTime - this.offset), i % project.grid.beatsPerBar === 0)
        })
      this.scheduledUntil = to
    }
  }

  /** A short sine blip, higher on the bar line, after the limiter so it never ducks the mix. */
  private click(when: number, downbeat: boolean) {
    if (when < this.context.currentTime) return
    const osc = this.context.createOscillator()
    const gain = this.context.createGain()
    osc.frequency.value = downbeat ? 1760 : 1320
    gain.gain.setValueAtTime(0.35, when)
    gain.gain.exponentialRampToValueAtTime(0.001, when + 0.05)
    osc.connect(gain)
    gain.connect(this.masterGain)
    osc.start(when)
    osc.stop(when + 0.06)
    this.sources.push(osc)
    osc.addEventListener('ended', () => { this.sources = this.sources.filter(s => s !== osc) })
  }

  /** In loop mode the timeline keeps running; maps a hit into the current loop pass. */
  private loopTime(time: number, from: number): number | null {
    if (!this.loop) return time
    const { start, end } = this.loop
    if (time < start || time >= end) return null
    const length = end - start
    const pass = Math.floor((from - start) / length)
    return time + Math.max(0, pass) * length
  }

  private wrapEnd(from: number): number {
    const { start, end } = this.loop!
    const length = end - start
    const pass = Math.floor((from - start) / length)
    return start + (Math.max(0, pass) + 1) * length
  }

  private async trigger(hit: Hit, when: number, generation: number) {
    if (this.muted.has(hit.sampleLane)) return
    for (const file of this.samplesFor(hit)) {
      const buffer = await this.load(api.sampleUrl(file))
      // A stop (or a restart) while the sample was loading: it must not sound.
      if (generation !== this.generation || when < this.context.currentTime - 0.01) return
      const gain = this.context.createGain()
      gain.gain.value = 0.25 + 0.75 * hit.velocity
      const values = this.automation?.(hit.sampleLane, hit.output)
      if (values && values.pan !== 0) {
        const panner = this.context.createStereoPanner()
        panner.pan.value = values.pan
        gain.connect(panner)
        panner.connect(this.laneGain(hit.sampleLane))
      } else {
        gain.connect(this.laneGain(hit.sampleLane))
      }
      // osu!'s volume curve (amplitude grows with volume^1.5), as Mapping Tools mixes it.
      if (values) gain.gain.value *= 0.995 * Math.pow(values.volume / 100, 1.5) + 0.005
      // The lane's sample box (not for a sample being auditioned in its place).
      const box = this.trial?.lane === hit.sampleLane ? undefined : this.clips[hit.sampleLane]
      const { offset, duration, gain: boxGain } = this.bounds(buffer, box)
      gain.gain.value *= boxGain
      const source = this.start(buffer, gain, when, offset, duration)
      if (values && values.pitch !== 0) source.playbackRate.value = Math.pow(2, values.pitch / 12)
    }
  }

  /** What a hit plays (as the MP3 export does): nothing when silent, its sound group's sample, else its lane's samples. */
  private samplesFor(hit: Hit): string[] {
    if (hit.silent) return []
    if (this.trial && this.trial.lane === hit.sampleLane) return [this.trial.path]
    if (hit.sample) return [hit.sample]
    return this.project?.laneSamples[hit.sampleLane]?.files ?? []
  }

  private load(url: string): Promise<AudioBuffer> {
    let buffer = this.buffers.get(url)
    if (!buffer) {
      // Stems that peaked over full scale are stored turned down; X-Audio-Gain brings them back.
      // Song and stem URLs are the same for every project: never take them from the browser cache.
      buffer = fetch(url, { cache: url.startsWith('/api/audio/') ? 'no-store' : 'default' }).then(async r => {
        if (!r.ok) throw new Error(`${r.status} ${url}`)
        const gain = Number(r.headers.get('X-Audio-Gain') ?? '1')
        const audio = await this.context.decodeAudioData(await r.arrayBuffer())
        if (Number.isFinite(gain) && Math.abs(gain - 1) > 1e-9)
          for (let c = 0; c < audio.numberOfChannels; c++) {
            const data = audio.getChannelData(c)
            for (let i = 0; i < data.length; i++) data[i] *= gain
          }
        return audio
      })
      buffer.catch(() => this.buffers.delete(url))     // a failed load is retried next time
      this.buffers.set(url, buffer)
    }
    return buffer
  }

  /** Forgets cached song audio (after reopening a song). */
  clearSongCache() {
    for (const key of [...this.buffers.keys()]) if (key.startsWith('/api/audio/')) this.buffers.delete(key)
  }
}

/** What the engine is playing and its levels, kept current in a React component. */
export function useEngine(engine: AudioEngine) {
  return useSyncExternalStore(engine.subscribe, engine.getSnapshot)
}
