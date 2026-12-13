import { useEffect, useRef } from 'react'

/**
 * Every key binding in the app, in one place. A view says which ones it handles with
 * useShortcuts({ id: handler }); one window listener dispatches them. Each binding's own match
 * decides when it applies (for example, not while typing in a field), so the behaviour is the same
 * as when each view had its own listener.
 */
export type ShortcutId =
  | 'undo' | 'redo' | 'stopAll' | 'uiZoomIn' | 'uiZoomOut' | 'uiZoomReset'
  | 'playStop' | 'loop' | 'follow' | 'zoomIn' | 'zoomOut' | 'zoomFit'
  | 'modeOriginal' | 'modePattern' | 'modeLayered' | 'modeReplaced'
  | 'tap'
  | 'renameLane' | 'automationMode' | 'hotSwap' | 'gridNarrower' | 'gridWider' | 'gridTriplet' | 'gridSnap' | 'gridAdaptive' | 'drawMode' | 'splitClip' | 'zoomToSelection' | 'zoomBack' | 'toggleBrowser' | 'showClipView' | 'showDeviceView' | 'goToStart' | 'metronome'
  | 'selectLoop' | 'copy' | 'cut' | 'paste' | 'duplicate' | 'deleteSelection' | 'selectAll'
  | 'save' | 'saveAs' | 'exportOsu' | 'openSettings' | 'cheatSheet' | 'newLane' | 'newMidiTrack'
  | 'pickerNext' | 'pickerPrevious' | 'pickerUse' | 'pickerBack'

export type Shortcut = {
  id: ShortcutId
  /** As shown to the user (tooltips, cheat sheet). */
  keys: string
  description: string
  /** Where it applies: everywhere, the editor, the timing view or the sample picker. */
  scope: 'app' | 'editor' | 'timing' | 'picker'
  match: (e: KeyboardEvent) => boolean
  /** Keep the browser from acting on the key as well. */
  prevent?: boolean
}

const target = (e: KeyboardEvent) => e.target as HTMLElement
const typing = (e: KeyboardEvent) => target(e).tagName === 'INPUT'
const key = (e: KeyboardEvent) => e.key.toLowerCase()
// The picker's keys work wherever the focus is, except in a text field outside the picker.
const pickerKey = (e: KeyboardEvent, name: string) =>
  e.key === name && !(typing(e) && !target(e).closest('.picker'))

export const SHORTCUTS: Shortcut[] = [
  { id: 'undo', keys: 'Ctrl+Z', description: 'Undo', scope: 'app', prevent: true,
    match: e => e.ctrlKey && !typing(e) && key(e) === 'z' && !e.shiftKey },
  { id: 'redo', keys: 'Ctrl+Y', description: 'Redo (also Ctrl+Shift+Z)', scope: 'app', prevent: true,
    match: e => e.ctrlKey && !typing(e) && (key(e) === 'y' || (key(e) === 'z' && e.shiftKey)) },
  { id: 'stopAll', keys: 'Esc', description: 'Stop every sound', scope: 'app',
    match: e => e.key === 'Escape' && !document.querySelector('.picker') },
  { id: 'uiZoomIn', keys: 'Ctrl+=', description: 'Larger UI (desktop app)', scope: 'app', prevent: true,
    match: e => e.ctrlKey && (e.key === '=' || e.key === '+') },
  { id: 'uiZoomOut', keys: 'Ctrl+-', description: 'Smaller UI (desktop app)', scope: 'app', prevent: true,
    match: e => e.ctrlKey && e.key === '-' },
  { id: 'uiZoomReset', keys: 'Ctrl+0', description: 'UI size 100 % (desktop app)', scope: 'app', prevent: true,
    match: e => e.ctrlKey && e.key === '0' },

  { id: 'toggleBrowser', keys: 'Ctrl+Alt+B', description: 'Show or hide the browser', scope: 'app', prevent: true,
    match: e => e.ctrlKey && e.altKey && key(e) === 'b' },
  { id: 'showClipView', keys: 'Ctrl+Alt+3', description: 'Show or hide the clip view', scope: 'app', prevent: true,
    match: e => e.ctrlKey && e.altKey && e.key === '3' },
  { id: 'showDeviceView', keys: 'Ctrl+Alt+4', description: 'Show or hide the device view', scope: 'app', prevent: true,
    match: e => e.ctrlKey && e.altKey && e.key === '4' },
  { id: 'save', keys: 'Ctrl+S', description: 'Save the project', scope: 'app', prevent: true,
    match: e => e.ctrlKey && !e.shiftKey && !e.altKey && key(e) === 's' },
  { id: 'saveAs', keys: 'Ctrl+Shift+S', description: 'Save the project as a copy under a new name', scope: 'app', prevent: true,
    match: e => e.ctrlKey && e.shiftKey && !e.altKey && key(e) === 's' },
  { id: 'exportOsu', keys: 'Ctrl+Shift+R', description: 'Export the hitsounds to an osu! mapset', scope: 'app', prevent: true,
    match: e => e.ctrlKey && e.shiftKey && key(e) === 'r' },
  { id: 'openSettings', keys: 'Ctrl+,', description: 'Settings', scope: 'app', prevent: true,
    match: e => e.ctrlKey && e.key === ',' },
  { id: 'cheatSheet', keys: '?', description: 'All the keys (this list)', scope: 'app',
    match: e => !typing(e) && e.key === '?' },
  { id: 'goToStart', keys: 'Home', description: 'Go to the start of the song', scope: 'app', prevent: true,
    match: e => !typing(e) && e.key === 'Home' },
  { id: 'metronome', keys: 'O', description: 'Metronome on or off', scope: 'app',
    match: e => !typing(e) && !e.ctrlKey && key(e) === 'o' },

  { id: 'newLane', keys: 'Ctrl+T', description: 'New lane: pick its sound type (or a MIDI track)', scope: 'editor', prevent: true,
    match: e => e.ctrlKey && !e.shiftKey && !e.altKey && key(e) === 't' },
  { id: 'newMidiTrack', keys: 'Ctrl+Shift+T', description: 'New MIDI track (notes for an instrument such as Serum)', scope: 'editor', prevent: true,
    match: e => e.ctrlKey && e.shiftKey && !e.altKey && key(e) === 't' },
  // Editing, as in Live: they act on the area last clicked (the lanes, or the clip view below).
  { id: 'copy', keys: 'Ctrl+C', description: 'Copy the hits in the time selection (or the selected notes)', scope: 'editor', prevent: true,
    match: e => e.ctrlKey && !e.shiftKey && !e.altKey && !typing(e) && key(e) === 'c' },
  { id: 'cut', keys: 'Ctrl+X', description: 'Cut the hits in the time selection (or the selected notes)', scope: 'editor', prevent: true,
    match: e => e.ctrlKey && !e.shiftKey && !e.altKey && !typing(e) && key(e) === 'x' },
  { id: 'paste', keys: 'Ctrl+V', description: 'Paste at the selection, else at the playhead, into the selected lane', scope: 'editor', prevent: true,
    match: e => e.ctrlKey && !e.shiftKey && !e.altKey && !typing(e) && key(e) === 'v' },
  { id: 'duplicate', keys: 'Ctrl+D', description: 'Duplicate the time selection after itself (no selection: the selected lane)', scope: 'editor', prevent: true,
    match: e => e.ctrlKey && !e.shiftKey && !e.altKey && !typing(e) && key(e) === 'd' },
  { id: 'deleteSelection', keys: 'Delete', description: 'Delete the hits in the time selection (or the selected notes)', scope: 'editor', prevent: true,
    match: e => !typing(e) && (e.key === 'Delete' || e.key === 'Backspace') },
  { id: 'selectAll', keys: 'Ctrl+A', description: 'Select the whole song on every lane (or every note)', scope: 'editor', prevent: true,
    match: e => e.ctrlKey && !e.shiftKey && !e.altKey && !typing(e) && key(e) === 'a' },
  { id: 'renameLane', keys: 'Ctrl+R', description: 'Rename the selected lane', scope: 'editor', prevent: true,
    match: e => e.ctrlKey && !e.shiftKey && !typing(e) && key(e) === 'r' },
  { id: 'splitClip', keys: 'Ctrl+E', description: 'Split the section at the playhead', scope: 'editor', prevent: true,
    match: e => e.ctrlKey && !typing(e) && key(e) === 'e' },
  { id: 'gridNarrower', keys: 'Ctrl+1', description: 'Narrower grid', scope: 'editor', prevent: true, match: e => e.ctrlKey && !e.altKey && e.key === '1' },
  { id: 'gridWider', keys: 'Ctrl+2', description: 'Wider grid', scope: 'editor', prevent: true, match: e => e.ctrlKey && !e.altKey && e.key === '2' },
  { id: 'gridTriplet', keys: 'Ctrl+3', description: 'Triplet grid on or off', scope: 'editor', prevent: true, match: e => e.ctrlKey && !e.altKey && e.key === '3' },
  { id: 'gridSnap', keys: 'Ctrl+4', description: 'Snap to the grid on or off', scope: 'editor', prevent: true, match: e => e.ctrlKey && !e.altKey && e.key === '4' },
  { id: 'gridAdaptive', keys: 'Ctrl+5', description: 'Grid follows the zoom, or stays fixed', scope: 'editor', prevent: true, match: e => e.ctrlKey && !e.altKey && e.key === '5' },
  { id: 'drawMode', keys: 'B', description: 'Draw mode in the clip view: drag to place a hit on every grid cell', scope: 'editor',
    match: e => !typing(e) && !e.ctrlKey && key(e) === 'b' },
  { id: 'hotSwap', keys: 'Q', description: 'Use the sample picked in the browser on the selected lane', scope: 'app',
    match: e => !typing(e) && !e.ctrlKey && key(e) === 'q' },
  { id: 'automationMode', keys: 'A', description: 'Show or hide the automation lanes', scope: 'editor',
    match: e => !typing(e) && !e.ctrlKey && key(e) === 'a' },
  { id: 'playStop', keys: 'Space', description: 'Play or stop', scope: 'editor', prevent: true,
    match: e => !typing(e) && e.code === 'Space' },
  { id: 'loop', keys: 'Ctrl+L', description: 'Loop the time selection (the brace moves onto it); with no new selection, loop on or off', scope: 'editor', prevent: true,
    match: e => e.ctrlKey && !e.shiftKey && !typing(e) && key(e) === 'l' && !e.altKey },
  { id: 'selectLoop', keys: 'Ctrl+Shift+L', description: 'Select what is inside the loop brace', scope: 'editor', prevent: true,
    match: e => e.ctrlKey && e.shiftKey && !typing(e) && key(e) === 'l' && !e.altKey },
  { id: 'follow', keys: 'F', description: 'Follow the playhead', scope: 'editor', match: e => !typing(e) && e.key === 'f' },
  { id: 'zoomIn', keys: '+', description: 'Zoom in (= too)', scope: 'editor', match: e => !typing(e) && (e.key === '=' || e.key === '+') && !e.ctrlKey },
  { id: 'zoomOut', keys: '-', description: 'Zoom out', scope: 'editor', match: e => !typing(e) && e.key === '-' && !e.ctrlKey },
  { id: 'zoomFit', keys: '0', description: 'Zoom to fit', scope: 'editor', match: e => !typing(e) && e.key === '0' && !e.ctrlKey },
  { id: 'zoomToSelection', keys: 'Z', description: 'Zoom to the selection (window, loop brace, or section)', scope: 'editor',
    match: e => !typing(e) && !e.ctrlKey && key(e) === 'z' },
  { id: 'zoomBack', keys: 'X', description: 'Back to the view before Z', scope: 'editor', match: e => !typing(e) && !e.ctrlKey && key(e) === 'x' },
  { id: 'modeOriginal', keys: '1', description: 'Hear the original song', scope: 'editor', match: e => !typing(e) && !e.ctrlKey && e.key === '1' },
  { id: 'modePattern', keys: '2', description: 'Hear the pattern only', scope: 'editor', match: e => !typing(e) && !e.ctrlKey && e.key === '2' },
  { id: 'modeLayered', keys: '3', description: 'Hear the song and the pattern', scope: 'editor', match: e => !typing(e) && !e.ctrlKey && e.key === '3' },
  { id: 'modeReplaced', keys: '4', description: 'Hear the pattern in place of the drums', scope: 'editor', match: e => !typing(e) && !e.ctrlKey && e.key === '4' },

  { id: 'tap', keys: 'T', description: 'Tap along to sync the tempo', scope: 'timing', prevent: true,
    match: e => !typing(e) && key(e) === 't' },

  { id: 'pickerNext', keys: 'Down', description: 'Audition the next sample', scope: 'picker', prevent: true, match: e => pickerKey(e, 'ArrowDown') },
  { id: 'pickerPrevious', keys: 'Up', description: 'Audition the previous sample', scope: 'picker', prevent: true, match: e => pickerKey(e, 'ArrowUp') },
  { id: 'pickerUse', keys: 'Enter', description: 'Use the sample', scope: 'picker', prevent: true, match: e => pickerKey(e, 'Enter') },
  { id: 'pickerBack', keys: 'Esc', description: 'Back to the lane\'s sample, then close', scope: 'picker', prevent: true, match: e => pickerKey(e, 'Escape') },
]

/**
 * Which area the editing keys act on, as in Live: the one last clicked, the lanes (arrangement) or
 * the clip view under them (detail).
 */
export const focus = { area: 'lanes' as 'lanes' | 'detail' | 'brace' }
if (typeof window !== 'undefined')
  window.addEventListener('mousedown', e => {
    const t = e.target as HTMLElement | null
    if (t?.closest('.piano-roll, .clip-view')) focus.area = 'detail'
    else if (t?.closest('.editor')) focus.area = 'lanes'
  }, true)

const byId = new Map(SHORTCUTS.map(s => [s.id, s]))

/** "Undo (Ctrl+Z)" style text for a tooltip. */
export function withKeys(text: string, id: ShortcutId): string {
  const s = byId.get(id)
  return s ? `${text} (${s.keys})` : text
}

type Handlers = Partial<Record<ShortcutId, (e: KeyboardEvent) => void>>
const registered = new Set<{ current: Handlers }>()

// While a dialog is open only the UI size keys reach the app; the dialog handles its own (Esc closes it).
const IN_DIALOG = new Set<ShortcutId>(['uiZoomIn', 'uiZoomOut', 'uiZoomReset'])

function dispatch(e: KeyboardEvent) {
  const dialog = document.querySelector('.dialog-backdrop') !== null
  for (const handlers of [...registered])
    for (const s of SHORTCUTS) {
      const handler = handlers.current[s.id]
      if (!handler || (dialog && !IN_DIALOG.has(s.id)) || !s.match(e)) continue
      if (s.prevent) e.preventDefault()
      handler(e)
    }
}

/** Handles the given shortcuts while the calling component is mounted (and `enabled`). */
export function useShortcuts(handlers: Handlers, enabled = true) {
  const ref = useRef(handlers)
  useEffect(() => { ref.current = handlers })
  useEffect(() => {
    if (!enabled) return
    if (registered.size === 0) window.addEventListener('keydown', dispatch)
    registered.add(ref)
    return () => {
      registered.delete(ref)
      if (registered.size === 0) window.removeEventListener('keydown', dispatch)
    }
  }, [enabled])
}
