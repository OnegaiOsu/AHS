import { useSyncExternalStore } from 'react'

/**
 * MIDI tracks (midi.json in the project): notes in song seconds, played live by the instrument on the
 * track's chain (lane id "midi:<id>"). Note edits show at once and are saved a moment later.
 */
export type MidiNote = { time: number; length: number; pitch: number; velocity: number }
export type MidiTrack = { id: string; name: string; notes: MidiNote[]; muted: boolean }
export const laneOf = (t: { id: string }) => `midi:${t.id}`
export const trackOfLane = (lane: string | null) => lane?.startsWith('midi:') ? lane.slice(5) : null

async function call<T = { tracks: MidiTrack[] }>(method: string, url: string, body?: unknown): Promise<T> {
  const response = await fetch(url, { method, headers: body === undefined ? undefined : { 'Content-Type': 'application/json' }, body: body === undefined ? undefined : JSON.stringify(body) })
  const result = await response.json().catch(() => ({}))
  if (!response.ok) throw new Error(result.error ?? `${response.status} ${response.statusText}`)
  return result as T
}

let tracks: MidiTrack[] = []
const listeners = new Set<() => void>()
const timers = new Map<string, number>()
let onError: (message: string) => void = () => {}
const publish = (next: MidiTrack[]) => { tracks = next; for (const l of listeners) l() }

export const midi = {
  get: () => tracks,
  subscribe(listener: () => void) { listeners.add(listener); return () => { listeners.delete(listener) } },
  async load(report: (message: string) => void) {
    onError = report
    try { publish((await call('GET', '/api/midi')).tracks) } catch (e) { report((e as Error).message) }
  },
  async add(name?: string): Promise<MidiTrack | undefined> {
    const before = new Set(tracks.map(t => t.id))
    publish((await call('POST', '/api/midi', { name })).tracks)
    return tracks.find(t => !before.has(t.id))
  },
  async remove(id: string) { publish((await call('DELETE', `/api/midi/${id}`)).tracks) },
  async change(id: string, change: { name?: string; muted?: boolean }) { publish((await call('PUT', `/api/midi/${id}`, change)).tracks) },
  /** The track's notes; shown at once, saved 300 ms after the last change. */
  setNotes(id: string, notes: MidiNote[]) {
    const sorted = [...notes].sort((a, b) => a.time - b.time || a.pitch - b.pitch)
    publish(tracks.map(t => t.id === id ? { ...t, notes: sorted } : t))
    const pending = timers.get(id)
    if (pending) window.clearTimeout(pending)
    timers.set(id, window.setTimeout(() => {
      timers.delete(id)
      call('PUT', `/api/midi/${id}`, { notes: sorted }).catch(e => onError((e as Error).message))
    }, 300))
  },
  async importFile(id: string, path: string) { publish((await call('POST', `/api/midi/${id}/import`, { path, replace: true })).tracks) },
  async exportFile(id: string): Promise<string> { return (await call<{ file: string }>('POST', `/api/midi/${id}/export`)).file },
}

export function useMidi(): MidiTrack[] {
  return useSyncExternalStore(midi.subscribe, midi.get)
}
