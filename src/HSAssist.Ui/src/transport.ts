import { useSyncExternalStore } from 'react'

/**
 * Transport state shared by the control bar and the view that plays the song: loop, follow and
 * the metronome, plus the play/stop action of the view that is showing (it knows the loop span
 * and the listening mode). Without one, the control bar plays from the playhead itself.
 */
export type TransportState = {
  loop: boolean; follow: boolean; metronome: boolean
  /** The loop brace in song seconds (whole bars), or null to loop the selected section. */
  loopRange: { start: number; end: number } | null
}

let state: TransportState = { loop: false, follow: true, metronome: false, loopRange: null }
let playAction: (() => void) | null = null
const listeners = new Set<() => void>()

type Change = Partial<TransportState> | ((current: TransportState) => Partial<TransportState>)

export const transport = {
  get: () => state,
  set(change: Change) {
    state = { ...state, ...(typeof change === 'function' ? change(state) : change) }
    for (const listener of listeners) listener()
  },
  subscribe(listener: () => void) {
    listeners.add(listener)
    return () => { listeners.delete(listener) }
  },
  /** The showing view's play/stop; returns a function that unregisters it. */
  registerPlay(action: () => void) {
    playAction = action
    return () => { if (playAction === action) playAction = null }
  },
  play: () => playAction,
}

export function useTransport(): TransportState {
  return useSyncExternalStore(transport.subscribe, transport.get)
}
