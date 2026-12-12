import { useSyncExternalStore } from 'react'

/**
 * Each lane's plug-in chain (chains.json in the project), loaded once per project and replaced by
 * the server's answer after every change. The export renders the lane's sample through it.
 */
export type ChainDevice = { id: string; path: string; classId: string; name: string; vendor: string; bypass: boolean; stateBytes: number }
export type Chains = { lanes: Record<string, ChainDevice[]> }

async function call(method: string, url: string, body?: unknown): Promise<Chains> {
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
  return (await response.json()) as Chains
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
  add: async (laneId: string, path: string, classId: string) => set(await call('POST', `/api/chains/${lane(laneId)}/devices`, { path, classId })),
  bypass: async (laneId: string, id: string, bypass: boolean) => set(await call('PUT', `/api/chains/${lane(laneId)}/devices/${id}`, { bypass })),
  move: async (laneId: string, id: string, index: number) => set(await call('PUT', `/api/chains/${lane(laneId)}/devices/${id}`, { index })),
  remove: async (laneId: string, id: string) => set(await call('DELETE', `/api/chains/${lane(laneId)}/devices/${id}`)),
}

export function useChains(): Chains {
  return useSyncExternalStore(chains.subscribe, chains.get)
}
