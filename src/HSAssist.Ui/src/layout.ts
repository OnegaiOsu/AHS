import { useSyncExternalStore } from 'react'

/**
 * The window's layout in one store: which view is shown, which regions are open and how big they
 * are, and what is selected. Kept in localStorage so the window opens as it was left.
 */
export type View = 'editor' | 'sounds' | 'timing' | 'automation' | 'osu'

export type Layout = {
  view: View
  /** Regions of the arrangement window (U1): shown or hidden, and their sizes in CSS pixels. */
  regions: { browser: boolean; detail: boolean }
  /** What the detail region shows: the selected clip, or the selected lane's device chain. */
  detailView: 'clip' | 'device'
  sizes: { browser: number; detail: number }
  /** Height of a lane track in the arrangement (Alt+wheel), CSS pixels. */
  trackHeight: number
  /** The selected lane (instrument id), shared by the views that work on one lane. */
  selectedLane: string | null
}

const KEY = 'hsassist.layout'
const DEFAULT: Layout = {
  view: 'editor',
  regions: { browser: true, detail: true },
  detailView: 'clip',
  sizes: { browser: 220, detail: 180 },
  trackHeight: 76,
  selectedLane: null,
}

function load(): Layout {
  try {
    const saved = JSON.parse(localStorage.getItem(KEY) ?? 'null') as Partial<Layout> | null
    return saved ? { ...DEFAULT, ...saved, regions: { ...DEFAULT.regions, ...saved.regions }, sizes: { ...DEFAULT.sizes, ...saved.sizes } } : DEFAULT
  } catch {
    return DEFAULT
  }
}

let state: Layout = load()
const listeners = new Set<() => void>()

export const layout = {
  get: () => state,
  set(change: Partial<Layout> | ((current: Layout) => Partial<Layout>)) {
    const next = typeof change === 'function' ? change(state) : change
    state = { ...state, ...next }
    try { localStorage.setItem(KEY, JSON.stringify(state)) } catch { /* private mode: not kept */ }
    for (const listener of listeners) listener()
  },
  subscribe(listener: () => void) {
    listeners.add(listener)
    return () => { listeners.delete(listener) }
  },
}

/** The current layout; re-renders the caller when it changes. */
export function useLayout(): Layout {
  return useSyncExternalStore(layout.subscribe, layout.get)
}

/** Ctrl+Alt+B, 3 and 4: show or hide the browser, the clip view and the device view. */
export const regionShortcuts = {
  toggleBrowser: () => layout.set(l => ({ regions: { ...l.regions, browser: !l.regions.browser } })),
  showClipView: () => layout.set(l => l.regions.detail && l.detailView === 'clip'
    ? { regions: { ...l.regions, detail: false } }
    : { regions: { ...l.regions, detail: true }, detailView: 'clip' }),
  showDeviceView: () => layout.set(l => l.regions.detail && l.detailView === 'device'
    ? { regions: { ...l.regions, detail: false } }
    : { regions: { ...l.regions, detail: true }, detailView: 'device' }),
}
