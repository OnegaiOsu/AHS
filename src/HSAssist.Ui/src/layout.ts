import { useSyncExternalStore } from 'react'

/**
 * The window's layout in one store: which view is shown, which regions are open and how big they
 * are, and what is selected. Kept in localStorage so the window opens as it was left.
 */
/** The arrangement, or the sound-sorting mode (reached from the browser's Project tab). Timing is a
 * detail view and the osu! export a dialog (U6). */
export type View = 'editor' | 'sounds'

export type Layout = {
  view: View
  /** Regions of the arrangement window (U1): shown or hidden, and their sizes in CSS pixels. */
  regions: { browser: boolean; detail: boolean }
  /** What the detail region shows: the selected clip, the selected lane's device chain, or the song's timing. */
  detailView: 'clip' | 'device' | 'timing'
  sizes: { browser: number; detail: number }
  /** Height of a lane track in the arrangement (Alt+wheel), CSS pixels. */
  trackHeight: number
  /** Grid cells per beat for placing and moving hits (0 = off); 3 and 6 are triplets. */
  snapDiv: number
  /** Ctrl+5: the grid follows the zoom (cells at least 12 px) instead of a fixed size. */
  adaptiveGrid: boolean
  /** A: automation lanes under the tracks. */
  showAutomation: boolean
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
  snapDiv: (() => { try { const v = localStorage.getItem('hsassist.snap'); return v === null ? 4 : Number(v) } catch { return 4 } })(),
  adaptiveGrid: false,
  showAutomation: false,
  selectedLane: null,
}

function load(): Layout {
  try {
    const saved = JSON.parse(localStorage.getItem(KEY) ?? 'null') as Partial<Layout> | null
    // A view that no longer exists opens the arrangement: the Automation tab became automation lanes,
    // Timing the timing detail view, and osu! export the export dialog.
    if (saved && (saved.view as string) === 'timing') { saved.view = 'editor'; saved.detailView = 'timing' }
    if (saved && !['editor', 'sounds'].includes(saved.view as string)) saved.view = 'editor'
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

/** Opens the timing in the detail view, tall enough to edit it (or hides it when it is open). */
export function toggleTiming() {
  layout.set(l => l.regions.detail && l.detailView === 'timing'
    ? { regions: { ...l.regions, detail: false } }
    : { regions: { ...l.regions, detail: true }, detailView: 'timing', sizes: { ...l.sizes, detail: Math.max(l.sizes.detail, 360) } })
}

/** Ctrl+1 to Ctrl+4 on the grid, as in Live: narrower, wider, triplet, snap off and on. */
const STRAIGHT = [1, 2, 4, 8]
export function gridStep(div: number, action: 'narrower' | 'wider' | 'triplet' | 'snap', last: number): number {
  const triplet = div === 3 || div === 6
  if (action === 'snap') return div === 0 ? (last || 4) : 0
  if (div === 0) return div
  if (action === 'triplet') return triplet ? (div === 3 ? 2 : 4) : div <= 2 ? 3 : 6
  if (triplet) return action === 'narrower' ? 6 : 3
  const i = STRAIGHT.indexOf(div)
  return STRAIGHT[Math.max(0, Math.min(STRAIGHT.length - 1, (i < 0 ? 2 : i) + (action === 'narrower' ? 1 : -1)))]
}
