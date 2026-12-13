import { useSyncExternalStore } from 'react'

/**
 * Each lane's plug-in chain (chains.json in the project), loaded once per project and replaced by
 * the server's answer after every change. The export renders the lane's sample through it.
 */
export type ChainDevice = { id: string; path: string; classId: string; name: string; vendor: string; bypass: boolean; stateBytes: number; open: boolean; missing: boolean; state?: string }
/** A lane's instrument: it plays the lane's note (one rendered one-shot) instead of the sample. */
export type LaneInstrument = { id: string; path: string; classId: string; name: string; vendor: string; bypass: boolean; missing: boolean; open: boolean
  note: number; velocity: number; lengthSeconds: number; warmupMs: number }
export type Chains = { lanes: Record<string, ChainDevice[]>; rolls?: Record<string, number>; instruments?: Record<string, LaneInstrument>; lostEditors?: string | null }

async function call<T = Chains>(method: string, url: string, body?: unknown): Promise<T> {
  const response = await fetch(url, {
    method,
    headers: body === undefined ? undefined : { 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body),
  })
  if (!response.ok) {
    const text = await response.text()
    let message = text
    try { message = JSON.parse(text).error ?? text } catch { /* plain text */ }
    throw new Error(message || `${response.status} ${response.statusText}`)
  }
  return (await response.json()) as T
}

let state: Chains = { lanes: {} }
const listeners = new Set<() => void>()
const set = (next: Chains) => { state = next; for (const l of listeners) l() }
const lane = (id: string) => encodeURIComponent(id)

export const chains = {
  get: () => state,
  subscribe(listener: () => void) { listeners.add(listener); return () => { listeners.delete(listener) } },
  load: async () => set(await call('GET', '/api/chains')),
  /** Adds a plug-in at the end of the lane's chain; it is loaded once to read its default state. */
  add: async (laneId: string, path: string, classId: string, index?: number) =>
    set(await call('POST', `/api/chains/${lane(laneId)}/devices`, { path, classId, index })),
  bypass: async (laneId: string, id: string, bypass: boolean) => set(await call('PUT', `/api/chains/${lane(laneId)}/devices/${id}`, { bypass })),
  /** Makes a plug-in instrument play the lane (its note instead of the sample). */
  setInstrument: async (laneId: string, path: string, classId: string) => set(await call('PUT', `/api/chains/${lane(laneId)}/instrument`, { path, classId })),
  instrumentSettings: async (laneId: string, change: Partial<Pick<LaneInstrument, 'note' | 'velocity' | 'lengthSeconds' | 'warmupMs' | 'bypass'>>) =>
    set(await call('PUT', `/api/chains/${lane(laneId)}/instrument/settings`, change)),
  removeInstrument: async (laneId: string) => set(await call('DELETE', `/api/chains/${lane(laneId)}/instrument`)),
  /** A built-in device's settings (JSON). */
  setState: async (laneId: string, id: string, state: string) => set(await call('PUT', `/api/chains/${lane(laneId)}/devices/${id}`, { state })),
  move: async (laneId: string, id: string, index: number) => set(await call('PUT', `/api/chains/${lane(laneId)}/devices/${id}`, { index })),
  remove: async (laneId: string, id: string) => set(await call('DELETE', `/api/chains/${lane(laneId)}/devices/${id}`)),
  /** Opens the plug-in's own window (its state becomes the device's when the window closes). */
  openEditor: async (laneId: string, id: string) =>
    set((await call<{ chains: Chains }>('POST', `/api/chains/${lane(laneId)}/devices/${id}/editor`)).chains),
  closeEditor: async (laneId: string, id: string) => set(await call('DELETE', `/api/chains/${lane(laneId)}/devices/${id}/editor`)),
  /** Every sound of the lane renders anew on the next export (plug-ins that vary from render to render). */
  reroll: async (laneId: string) => set(await call('POST', `/api/chains/${lane(laneId)}/reroll`)),
  /** Saves the device's settings as a .vstpreset (in the project's presets folder); returns the file. */
  savePreset: async (laneId: string, id: string) => (await call<{ file: string }>('POST', `/api/chains/${lane(laneId)}/devices/${id}/preset`, {})).file,
  loadPreset: async (laneId: string, id: string, file: string) => set(await call('PUT', `/api/chains/${lane(laneId)}/devices/${id}/preset`, { file })),
  /** Plays the lane's sample through its chain as set now (open windows included), on the output chosen in Settings. */
  audition: async (laneId: string, id: string) => { await call<unknown>('POST', `/api/chains/${lane(laneId)}/devices/${id}/audition`) },
}

export function useChains(): Chains {
  return useSyncExternalStore(chains.subscribe, chains.get)
}

/** The built-in devices (rendered by the app, no plug-in needed). */
export const NATIVE_DEVICES = [
  { path: 'native:utility', name: 'Utility', description: 'Gain, stereo width, mono and polarity' },
  { path: 'native:limiter', name: 'Limiter', description: 'A peak limiter with a ceiling, so a loud sound never clips in osu!' },
]
export const isNative = (d: { path: string }) => d.path.startsWith('native:')
