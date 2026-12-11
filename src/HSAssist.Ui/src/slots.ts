import { useSyncExternalStore } from 'react'

/**
 * Elements a region offers for a view to render into (with a React portal): the detail region's
 * clip view is drawn by the arrangement, which holds the lane, section, grid and window state.
 */
let clipSlot: HTMLElement | null = null
const listeners = new Set<() => void>()

export const slots = {
  setClip(element: HTMLElement | null) {
    if (clipSlot === element) return
    clipSlot = element
    for (const listener of listeners) listener()
  },
}

export function useClipSlot(): HTMLElement | null {
  return useSyncExternalStore(
    listener => { listeners.add(listener); return () => { listeners.delete(listener) } },
    () => clipSlot)
}
