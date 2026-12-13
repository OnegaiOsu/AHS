import { useSyncExternalStore } from 'react'

/**
 * The live engine's state for the status bar and the device panels (polled once a second while the
 * arrangement plays on the app's own output): CPU of the audio callback, plug-in latency, and CPU
 * per device ("lane/device").
 */
export type LiveInfo = {
  playing: boolean; cpu: number; cpuPeak: number; pluginLatencyMs: number
  output: { name: string; rate: number; latencyMs: number }
  deviceCpu: Record<string, number>; error: string | null
}

let state: LiveInfo | null = null
let timer: number | null = null
const listeners = new Set<() => void>()
const publish = (next: LiveInfo | null) => { state = next; for (const l of listeners) l() }

export const live = {
  get: () => state,
  subscribe(listener: () => void) { listeners.add(listener); return () => { listeners.delete(listener) } },
  /** Polls while native playback is the backend; stops (and clears) otherwise. */
  follow(on: boolean) {
    if (timer !== null) { window.clearInterval(timer); timer = null }
    if (!on) { publish(null); return }
    const poll = () => fetch('/api/engine').then(r => r.ok ? r.json() : null).then(s => publish(s)).catch(() => { /* next tick */ })
    poll()
    timer = window.setInterval(poll, 1000)
  },
}

export function useLive(): LiveInfo | null {
  return useSyncExternalStore(live.subscribe, live.get)
}
