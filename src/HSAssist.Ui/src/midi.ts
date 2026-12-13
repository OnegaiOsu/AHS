import { useSyncExternalStore } from 'react'

/**
 * MIDI tracks (midi.json in the project), made of clips as in Live: each clip sits on the song's
 * timeline and plays its notes from its own start, looping when it has a loop. They are played live
 * by the instrument on the track's chain (lane id "midi:<id>"). Edits show at once, are saved a
 * moment later, and undo with Ctrl+Z while a MIDI track is selected.
 */
/** A note in a clip: time from the clip's start (seconds; below 0 is hidden by a trimmed start). */
export type MidiNote = { time: number; length: number; pitch: number; velocity: number }
/** A clip: `loop` > 0 repeats the notes in [0, loop) until the clip ends. */
export type MidiClip = { id: string; start: number; length: number; loop: number; name?: string | null; notes: MidiNote[] }
export type MidiTrack = { id: string; name: string; clips: MidiClip[]; muted: boolean }
export const laneOf = (t: { id: string }) => `midi:${t.id}`
export const trackOfLane = (lane: string | null) => lane?.startsWith('midi:') ? lane.slice(5) : null

async function call<T = { tracks: MidiTrack[] }>(method: string, url: string, body?: unknown): Promise<T> {
  const response = await fetch(url, { method, headers: body === undefined ? undefined : { 'Content-Type': 'application/json' }, body: body === undefined ? undefined : JSON.stringify(body) })
  const result = await response.json().catch(() => ({}))
  if (!response.ok) throw new Error(result.error ?? `${response.status} ${response.statusText}`)
  return result as T
}

type Selection = { track: string; clip: string } | null
let tracks: MidiTrack[] = []
let selection: Selection = null
const listeners = new Set<() => void>()
const timers = new Map<string, number>()
let onError: (message: string) => void = () => {}
const normalise = (list: MidiTrack[]) => list.map(t => ({ ...t, clips: (t.clips ?? []).map(c => ({ ...c, loop: c.loop ?? 0 })) }))
const publish = (next: MidiTrack[]) => {
  tracks = next
  if (selection && !tracks.find(t => t.id === selection!.track)?.clips.some(c => c.id === selection!.clip)) selection = null
  for (const l of listeners) l()
}
const save = (id: string) => {
  const pending = timers.get(id)
  if (pending) window.clearTimeout(pending)
  timers.set(id, window.setTimeout(() => {
    timers.delete(id)
    const track = tracks.find(t => t.id === id)
    if (track) call('PUT', `/api/midi/${id}`, { clips: track.clips }).catch(e => onError((e as Error).message))
  }, 300))
}

// Undo history of clip edits (the tracks' clips before each edit).
const undoStack: MidiTrack[][] = [], redoStack: MidiTrack[][] = []
const restore = (to: MidiTrack[]) => {
  const before = tracks
  publish(tracks.map(t => ({ ...t, clips: to.find(x => x.id === t.id)?.clips ?? t.clips })))
  for (const t of tracks) if (before.find(x => x.id === t.id)?.clips !== t.clips) save(t.id)
}

let nextId = 1
/** A clip id not used on the track. */
export function newClipId(track: MidiTrack): string {
  let id: string
  do id = `c${Date.now().toString(36)}${nextId++}`; while (track.clips.some(c => c.id === id))
  return id
}

export const midi = {
  get: () => tracks,
  selected: () => selection,
  subscribe(listener: () => void) { listeners.add(listener); return () => { listeners.delete(listener) } },
  async load(report: (message: string) => void) {
    onError = report
    try { publish(normalise((await call('GET', '/api/midi')).tracks)); undoStack.length = 0; redoStack.length = 0 } catch (e) { report((e as Error).message) }
  },
  select(sel: Selection) { if (sel?.clip !== selection?.clip || sel?.track !== selection?.track) { selection = sel; for (const l of listeners) l() } },
  async add(name?: string): Promise<MidiTrack | undefined> {
    const before = new Set(tracks.map(t => t.id))
    publish(normalise((await call('POST', '/api/midi', { name })).tracks))
    return tracks.find(t => !before.has(t.id))
  },
  async remove(id: string) { publish(normalise((await call('DELETE', `/api/midi/${id}`)).tracks)) },
  async change(id: string, change: { name?: string; muted?: boolean }) { publish(normalise((await call('PUT', `/api/midi/${id}`, change)).tracks)) },
  /** Marks an undo step: call once before an edit (or at the start of a drag). */
  checkpoint() { undoStack.push(tracks); if (undoStack.length > 200) undoStack.shift(); redoStack.length = 0 },
  /** The track's clips; shown at once, saved 300 ms after the last change. */
  setClips(id: string, clips: MidiClip[]) {
    publish(tracks.map(t => t.id === id ? { ...t, clips: [...clips].sort((a, b) => a.start - b.start) } : t))
    save(id)
  },
  /** One clip's notes (or other fields). */
  setClip(id: string, clipId: string, change: Partial<MidiClip>) {
    const track = tracks.find(t => t.id === id)
    if (track) midi.setClips(id, track.clips.map(c => c.id === clipId ? { ...c, ...change } : c))
  },
  canUndo: () => undoStack.length > 0,
  canRedo: () => redoStack.length > 0,
  undo() { const to = undoStack.pop(); if (!to) return false; redoStack.push(tracks); restore(to); return true },
  redo() { const to = redoStack.pop(); if (!to) return false; undoStack.push(tracks); restore(to); return true },
  /** A .mid as a new clip at `at` (song seconds), whole bars long. */
  async importFile(id: string, path: string, at: number) {
    midi.checkpoint()
    publish(normalise((await call('POST', `/api/midi/${id}/import`, { path, at })).tracks))
    const clip = tracks.find(t => t.id === id)?.clips.find(c => Math.abs(c.start - at) < 0.001)
    if (clip) midi.select({ track: id, clip: clip.id })
  },
  async exportFile(id: string): Promise<string> { return (await call<{ file: string }>('POST', `/api/midi/${id}/export`)).file },
}

export function useMidi(): MidiTrack[] {
  return useSyncExternalStore(midi.subscribe, midi.get)
}
export function useMidiSelection(): Selection {
  return useSyncExternalStore(midi.subscribe, midi.selected)
}

// ---- Clip arithmetic (as the server's MidiTracks.Played, Carve and Shift) ------------------

/** The clip's content moved earlier by `by` seconds: a later start with the notes sounding where they did. */
export function shift(c: MidiClip, by: number): MidiClip {
  if (c.loop <= 0) return { ...c, notes: c.notes.map(n => ({ ...n, time: n.time - by })) }
  const wrap = (t: number) => { const w = ((t % c.loop) + c.loop) % c.loop; return w > c.loop - 1e-6 ? 0 : w }    // no float drift onto the loop's end
  const phase = wrap(by)
  return { ...c, notes: c.notes.filter(n => n.time >= 0 && n.time < c.loop).map(n => ({ ...n, time: wrap(n.time - phase) })) }
}

/** What is left of a clip with [from, to) taken out: itself, a shorter one, two parts, or none. */
export function carve(c: MidiClip, from: number, to: number, idFor: () => string): MidiClip[] {
  const end = c.start + c.length
  if (to <= c.start + 1e-9 || from >= end - 1e-9) return [c]
  const parts: MidiClip[] = []
  if (from > c.start + 1e-9) parts.push({ ...c, length: from - c.start })
  if (to < end - 1e-9) parts.push({ ...shift(c, to - c.start), id: parts.length ? idFor() : c.id, start: to, length: end - to })
  return parts
}

/** Puts a clip on a track, cutting back the clips it lands on, as in Live. */
export function place(track: MidiTrack, clip: MidiClip, others = track.clips.filter(c => c.id !== clip.id)): MidiClip[] {
  return [...others.flatMap(c => carve(c, clip.start, clip.start + clip.length, () => newClipId(track))), clip]
}

/** Splits a clip at song time `at` into two that play as before. */
export function split(track: MidiTrack, clip: MidiClip, at: number): MidiClip[] {
  if (at <= clip.start + 0.005 || at >= clip.start + clip.length - 0.005) return track.clips
  const right = { ...shift(clip, at - clip.start), id: newClipId(track), start: at, length: clip.start + clip.length - at }
  return track.clips.flatMap(c => c.id === clip.id ? [{ ...clip, length: at - clip.start }, right] : [c])
}

/** The notes a clip plays, in song time (each loop pass; `pass` 0 is the first). */
export function playedNotes(c: MidiClip): (MidiNote & { pass: number })[] {
  const span = c.loop > 0 ? Math.min(c.loop, c.length) : c.length
  const notes = c.notes.filter(n => n.time >= 0 && n.time < span)
  const out: (MidiNote & { pass: number })[] = []
  for (let pass = 0, offset = 0; offset < c.length - 1e-9; pass++, offset += c.loop) {
    for (const n of notes) {
      const at = offset + n.time
      if (at < c.length) out.push({ ...n, time: c.start + at, length: Math.max(0.01, Math.min(n.length, c.length - at)), pass })
    }
    if (c.loop <= 0) break
  }
  return out
}
