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
  sizes: { browser: number; detail: number }
  /** The selected lane (instrument id), shared by the views that work on one lane. */
  selectedLane: string | null
}

const KEY = 'hsassist.layout'
const DEFAULT: Layout = {
  view: 'editor',
  regions: { browser: true, detail: true },
  sizes: { browser: 240, detail: 260 },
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
