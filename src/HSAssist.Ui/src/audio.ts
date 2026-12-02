// Playback on one Web Audio clock: the song (or the song without drums) and the sample pattern are
// scheduled against the same AudioContext time, so they stay sample-accurate to each other.
import { api, type Hit, type Project } from './api'

export type SourceMode = 'original' | 'pattern' | 'layered' | 'replaced'

const LOOKAHEAD = 0.25     // seconds of pattern scheduled ahead of the playhead
const TICK_MS = 40

export class AudioEngine {
  private readonly context = new AudioContext({ latencyHint: 'interactive' })
  private readonly songGain = this.context.createGain()
  private readonly patternGain = this.context.createGain()
  private readonly buffers = new Map<string, Promise<AudioBuffer>>()
  private songSource: AudioBufferSourceNode | null = null
  private patternSources: AudioBufferSourceNode[] = []
  private timer: number | null = null
  private startedAt = 0          // context time when song position `offset` was playing
  private offset = 0
  private scheduledUntil = 0      // song time up to which pattern hits are scheduled
  private project: Project | null = null

  mode: SourceMode = 'layered'
  loop: { start: number; end: number } | null = null
  muted = new Set<string>()

  constructor() {
    this.songGain.connect(this.context.destination)
    this.patternGain.connect(this.context.destination)
    this.patternGain.gain.value = 0.9
  }

  get playing() { return this.songSource !== null || this.timer !== null }

  /** Current song position in seconds. */
  get position(): number {
    if (!this.playing) return this.offset
    const t = this.offset + (this.context.currentTime - this.startedAt)
    return this.loop && t >= this.loop.end ? this.loop.start + ((t - this.loop.start) % (this.loop.end - this.loop.start)) : t
  }

  setProject(project: Project) { this.project = project }

  setLevels(song: number, pattern: number) {
    this.songGain.gain.value = song
    this.patternGain.gain.value = pattern
  }

  /** Plays a sample once (auditioning in the picker). */
  async preview(path: string) {
    const buffer = await this.load(api.sampleUrl(path))
    await this.context.resume()
    const source = this.context.createBufferSource()
    source.buffer = buffer
    source.connect(this.context.destination)
    source.start()
  }

  /** Plays short cuts of the drum stem one after another (a sound group's audition); returns when queued. */
  async playClips(times: number[], length = 0.3, gap = 0.15) {
    this.stop()
    const drums = await this.load('/api/audio/drums')
    await this.context.resume()
    let when = this.context.currentTime + 0.05
    for (const t of times) {
      const source = this.context.createBufferSource()
      source.buffer = drums
      const gain = this.context.createGain()
      gain.gain.setValueAtTime(1, when + length - 0.01)
      gain.gain.linearRampToValueAtTime(0, when + length)
      source.connect(gain).connect(this.context.destination)
      source.start(when, Math.max(0, t - 0.005), length)
      this.patternSources.push(source)
      source.onended = () => { this.patternSources = this.patternSources.filter(s => s !== source) }
      when += length + gap
    }
  }

  /** Stops an audition started with playClips. */
  stopClips() {
    for (const s of this.patternSources) { try { s.stop() } catch { /* already ended */ } }
    this.patternSources = []
  }

  async play(from: number) {
    await this.context.resume()
    this.stopSources()
    const songUrl = this.mode === 'replaced' ? '/api/audio/nodrums' : '/api/audio/song'
    const song = this.mode === 'pattern' ? null : await this.load(songUrl)
    this.offset = from
    this.startedAt = this.context.currentTime + 0.05
    this.scheduledUntil = from
    if (song) this.startSong(song, from, this.startedAt)
    this.timer = window.setInterval(() => this.schedule(), TICK_MS)
    this.schedule()
  }

  stop() {
    this.offset = this.position
    this.stopSources()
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

  private startSong(buffer: AudioBuffer, from: number, when: number) {
    const source = this.context.createBufferSource()
    source.buffer = buffer
    source.connect(this.songGain)
    if (this.loop) {
      source.loop = true
      source.loopStart = this.loop.start
      source.loopEnd = this.loop.end
    }
    source.start(when, Math.max(0, from))
    this.songSource = source
  }

  private stopSources() {
    if (this.timer !== null) window.clearInterval(this.timer)
    this.timer = null
    this.songSource?.stop()
    this.songSource = null
    for (const s of this.patternSources) { try { s.stop() } catch { /* already ended */ } }
    this.patternSources = []
  }

  /** Schedules the pattern hits that fall in the next LOOKAHEAD seconds (wrapping around the loop). */
  private schedule() {
    const project = this.project
    if (!project || this.mode === 'original') return
    const now = this.offset + (this.context.currentTime - this.startedAt)
    const horizon = now + LOOKAHEAD
    while (this.scheduledUntil < horizon) {
      const from = this.scheduledUntil
      const to = Math.min(horizon, this.loop ? this.wrapEnd(from) : horizon)
      for (const hit of project.hits) {
        const songTime = this.loopTime(hit.output, from)
        if (songTime === null || songTime < from || songTime >= to) continue
        void this.trigger(hit, this.startedAt + (songTime - this.offset))
      }
      this.scheduledUntil = to
    }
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

  private async trigger(hit: Hit, when: number) {
    if (this.muted.has(hit.sampleLane) || when < this.context.currentTime - 0.01) return
    const files = this.samplesFor(hit)
    for (const file of files) {
      const buffer = await this.load(api.sampleUrl(file))
      const source = this.context.createBufferSource()
      source.buffer = buffer
      const gain = this.context.createGain()
      gain.gain.value = 0.25 + 0.75 * hit.velocity
      source.connect(gain).connect(this.patternGain)
      source.start(Math.max(when, this.context.currentTime))
      this.patternSources.push(source)
      source.onended = () => { this.patternSources = this.patternSources.filter(s => s !== source) }
    }
  }

  /** The samples of the hit's lane in the section that holds it (all layers play). */
  private samplesFor(hit: Hit): string[] {
    if (hit.sample) return [hit.sample]
    const project = this.project!
    const index = project.plan.findIndex(s => hit.time >= s.start && hit.time < s.end)
    const section = project.sections[index >= 0 ? index : project.sections.length - 1]
    const lanes = hit.sampleLane === 'openhat' ? ['openhat', 'hat'] : hit.sampleLane === 'snare' ? ['snare', 'clap'] : [hit.sampleLane]
    for (const lane of lanes) {
      const files = section?.samples[lane]
      if (files && files.length > 0) return files
    }
    return []
  }

  private load(url: string): Promise<AudioBuffer> {
    let buffer = this.buffers.get(url)
    if (!buffer) {
      buffer = fetch(url).then(r => r.arrayBuffer()).then(data => this.context.decodeAudioData(data))
      this.buffers.set(url, buffer)
    }
    return buffer
  }

  /** Forgets cached song audio (after reopening a song). */
  clearSongCache() {
    for (const key of [...this.buffers.keys()]) if (key.startsWith('/api/audio/')) this.buffers.delete(key)
  }
}
