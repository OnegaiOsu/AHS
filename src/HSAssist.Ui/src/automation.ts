import { useSyncExternalStore } from 'react'
import type { AudioEngine } from './audio'

/**
 * The project's automation (volume, pan and pitch per lane, as /api/automation keeps it) in one
 * store shared by the automation lanes, the playback and the status bar's budget meter. Edits
 * show at once and are saved a moment later; the budget comes back with each save.
 */
export type Parameter = 'Volume' | 'Pan' | 'Pitch'
export type Point = { time: number; value: number; hold: boolean }
export type Curve = { points: Point[]; step: number }
export type Range = { min: number; max: number; default: number; step: number }
export type Budget = {
  lanes: { lane: string; hits: number; sounds: number; volumes: number }[]
  moments: number; indices: number; sampleFiles: number; layers: number; warnings: string[]
}
/** A plug-in parameter's curve (normalised 0..1), keyed "deviceId:parameterId" on its lane. */
export type DeviceCurve = Curve & { label: string; default: number }
export type AutomationState = {
  lanes: Record<string, Partial<Record<Parameter, Curve>>>
  devices: Record<string, Record<string, DeviceCurve>>
  ranges: Record<Parameter, Range>
  budget: Budget
}
/** Nine values from 0 to 1: each distinct value of a plug-in parameter is another rendered file. */
export const DEVICE_STEP = 0.125

export const PARAMETERS: Parameter[] = ['Volume', 'Pan', 'Pitch']
export const UNIT: Record<Parameter, string> = { Volume: '%', Pan: '', Pitch: ' st' }

/** The curve's value at a time, held before the first and after the last point (as the server does). */
export function evaluate(curve: Curve | undefined, time: number, fallback: number): number {
  const points = curve?.points ?? []
  if (points.length === 0) return fallback
  if (time <= points[0].time) return points[0].value
  if (time >= points[points.length - 1].time) return points[points.length - 1].value
  let hi = 1
  while (points[hi].time < time) hi++
  const a = points[hi - 1], b = points[hi]
  if (a.hold || b.time <= a.time) return a.value
  return a.value + (b.value - a.value) * (time - a.time) / (b.time - a.time)
}

export function quantise(value: number, step: number, range: Range): number {
  const rounded = step > 0 ? Math.round(value / step) * step : value
  return Math.round(Math.min(range.max, Math.max(range.min, rounded)) * 1e6) / 1e6
}

async function call<T>(method: string, url: string, body?: unknown): Promise<T> {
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

let state: AutomationState | null = null
const listeners = new Set<() => void>()
const timers = new Map<string, number>()
let onError: (message: string) => void = () => {}

function publish(next: AutomationState | null) {
  state = next
  for (const listener of listeners) listener()
}

export const automation = {
  get: () => state,
  subscribe(listener: () => void) {
    listeners.add(listener)
    return () => { listeners.delete(listener) }
  },
  /** Loads the open project's automation (and budget); call after opening a project. */
  async load(report: (message: string) => void) {
    onError = report
    try { publish(await call<AutomationState>('GET', '/api/automation')) } catch (e) { publish(null); report((e as Error).message) }
  },
  /** The budget again (after the hits, samples or export settings changed). */
  async refreshBudget() {
    if (!state) return
    try { const budget = await call<Budget>('GET', '/api/automation/budget'); if (state) publish({ ...state, budget }) } catch { /* keep the last */ }
  },
  /** Sets one curve; shown at once, saved 400 ms after the last change to it. */
  set(lane: string, parameter: Parameter, curve: Curve) {
    if (!state) return
    const sorted = { ...curve, points: [...curve.points].sort((a, b) => a.time - b.time) }
    publish({ ...state, lanes: { ...state.lanes, [lane]: { ...state.lanes[lane], [parameter]: sorted } } })
    const key = `${lane}/${parameter}`
    const pending = timers.get(key)
    if (pending) window.clearTimeout(pending)
    timers.set(key, window.setTimeout(() => {
      timers.delete(key)
      call<AutomationState>('PUT', `/api/automation/${encodeURIComponent(lane)}/${parameter}`, sorted)
        .then(fresh => { if (state) publish({ ...state, budget: fresh.budget }) })
        .catch(e => onError((e as Error).message))
    }, 400))
  },
  /** Sets one plug-in parameter's curve (no points: removes it); saved like the others. */
  setDevice(lane: string, key: string, curve: DeviceCurve) {
    if (!state) return
    const sorted = { ...curve, points: [...curve.points].sort((a, b) => a.time - b.time) }
    const laneCurves = { ...(state.devices?.[lane] ?? {}) }
    if (sorted.points.length === 0) delete laneCurves[key]
    else laneCurves[key] = sorted
    publish({ ...state, devices: { ...(state.devices ?? {}), [lane]: laneCurves } })
    const timer = `${lane}/device/${key}`
    const pending = timers.get(timer)
    if (pending) window.clearTimeout(pending)
    timers.set(timer, window.setTimeout(() => {
      timers.delete(timer)
      call<AutomationState>('PUT', `/api/automation/${encodeURIComponent(lane)}/device/${encodeURIComponent(key)}`, sorted)
        .then(fresh => { if (state) publish({ ...state, budget: fresh.budget }) })
        .catch(e => onError((e as Error).message))
    }, 400))
  },
  /** The values a lane's hit at `time` takes (rounded as the export rounds them). */
  valuesAt(lane: string, time: number): { volume: number; pan: number; pitch: number } {
    const curves = state?.lanes[lane]
    if (!state || !curves) return { volume: 100, pan: 0, pitch: 0 }
    const ranges = state.ranges
    const at = (p: Parameter) => quantise(evaluate(curves[p], time, ranges[p].default), curves[p]?.step ?? ranges[p].step, ranges[p])
    return { volume: at('Volume'), pan: at('Pan'), pitch: at('Pitch') }
  },
  /** Playback takes each hit's values from this store. */
  bind(engine: AudioEngine) {
    engine.setAutomation((lane, time) => automation.valuesAt(lane, time))
  },
}

export function useAutomation(): AutomationState | null {
  return useSyncExternalStore(automation.subscribe, automation.get)
}
