import { Fragment, useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { AutomationLane } from './AutomationLane'
import { api, barAt, barStart, beatAtTime, fileName, timeAtBeat, type ClipTrim, type Hit, type Project, type SectionEntry } from './api'
import { gainOf, useEngine, type AudioEngine, type SourceMode } from './audio'
import { Fader } from './Fader'
import { SamplePicker } from './SamplePicker'
import type { Notify } from './toast'
import { gridStep, layout, useLayout } from './layout'
import { useClipSlot } from './slots'
import { ClipView } from './Clip'
import { createPortal } from 'react-dom'
import { SAMPLE_DRAG } from './shell/Browser'
import { TimingTrack } from './shell/TimingTrack'
import { MidiTrackRows, PianoRoll } from './MidiTracks'
import { NewLaneDialog, type LaneChoice } from './shell/NewLaneDialog'
import { laneOf, midi, trackOfLane, useMidi } from './midi'
import { Playhead } from './Playhead'
import { focus, useShortcuts, withKeys } from './shortcuts'
import { transport, useTransport } from './transport'

/** Lanes in rack order, with the server's sample-lane names. */
export const LANES: { id: string; label: string; colour: string; note: number }[] = [
  { id: 'kick', label: 'Kick', colour: 'var(--lane-kick)', note: 36 },
  { id: 'snare', label: 'Snare', colour: 'var(--lane-snare)', note: 38 },
  { id: 'clap', label: 'Clap', colour: 'var(--lane-clap)', note: 39 },
  { id: 'hat', label: 'Closed hat', colour: 'var(--lane-hat)', note: 42 },
  { id: 'openhat', label: 'Open hat', colour: 'var(--lane-openhat)', note: 46 },
  { id: 'tom', label: 'Toms', colour: 'var(--lane-tom)', note: 47 },
  { id: 'crash', label: 'Crash', colour: 'var(--lane-crash)', note: 49 },
  { id: 'ride', label: 'Ride', colour: 'var(--lane-ride)', note: 51 },
]

/** The type for any other sound; its lanes get their own names and notes. */
export const PERC = { id: 'perc', label: 'Perc', colour: 'var(--lane-perc)', note: 54 }

/** A project lane as drawn: its type's colour, its own name (or "Kick 2" for a second kick) and its note. */
export type LaneView = { id: string; type: string; label: string; colour: string; note: number; ownNote: boolean; named: boolean }

export function laneViews(project: Project): LaneView[] {
  return project.instruments.map(inst => {
    const base = LANES.find(l => l.id === inst.type) ?? PERC
    const n = project.instruments.filter(i => i.type === inst.type).findIndex(i => i.id === inst.id) + 1
    return {
      id: inst.id, type: inst.type, colour: base.colour,
      label: inst.name ?? (n > 1 ? `${base.label} ${n}` : base.label),
      note: inst.note ?? base.note, ownNote: inst.note !== null, named: inst.name !== null,
    }
  })
}

export type View = { start: number; pxPerSec: number }
type Span = { start: number; end: number }

/** Snap settings: grid cells per beat (0 = off). Triplets divide the beat in 3 (1/8T) or 6 (1/16T). */
const SNAPS = [
  { label: 'Off', div: 0 }, { label: '1/4', div: 1 }, { label: '1/8', div: 2 }, { label: '1/16', div: 4 },
  { label: '1/32', div: 8 }, { label: '1/8T', div: 3 }, { label: '1/16T', div: 6 },
]
const MIN_WINDOW = 20, MAX_WINDOW = 60


const MIN_PX_PER_SEC = 2, MAX_PX_PER_SEC = 800
/** A wheel handler for a canvas: `horizontal` means a plain wheel scrolls the song (the timeline). */
type WheelHandler = (e: WheelEvent, canvas: HTMLCanvasElement, horizontal: boolean) => void
/**
 * Starts a time selection from where the pointer went down (seconds), following it until release.
 * From a lane it covers that lane, and the lanes the pointer is dragged across; from the ruler, every lane.
 */
type WindowDrag = (anchor: number, canvas: HTMLCanvasElement, lane?: string) => void

/** What Ctrl+C or Ctrl+X took: each lane's hits as offsets from the selection start, and the selection's length. */
let clipboard: { length: number; lanes: Record<string, number[]> } | null = null

type Props = {
  project: Project
  setProject: (p: Project) => void
  engine: AudioEngine
  onError: Notify
}

export function Editor({ project, setProject, engine, onError }: Props) {
  const [rawView, setViewRaw] = useState<View>({ start: 0, pxPerSec: 40 })
  const [trackWidth, setTrackWidth] = useState(800)     // px of song visible right of the lane heads
  const { follow, loop, loopRange } = useTransport()      // shared with the control bar
  const { trackHeight } = useLayout()
  const setFollow = (f: boolean | ((f: boolean) => boolean)) => transport.set(t => ({ follow: typeof f === 'function' ? f(t.follow) : f }))
  const [position, setPosition] = useState(0)
  const [playing, setPlaying] = useState(false)
  const [mode, setMode] = useState<SourceMode>('layered')
  const setLoop = (l: boolean | ((l: boolean) => boolean)) => transport.set(t => ({ loop: typeof l === 'function' ? l(t.loop) : l }))
  const { snapDiv: chosenDiv, adaptiveGrid, showAutomation } = useLayout()
  const lastDiv = useRef(chosenDiv || 4)
  const [clips, setClips] = useState<Record<string, ClipTrim>>({})
  const [drawMode, setDrawMode] = useState(false)
  const clipSlot = useClipSlot()
  // The time selection (Live's): drag over lanes, or the ruler for every lane. Autofill uses it as its window.
  const [window_, setWindow] = useState<Span | null>(null)
  const [selLanes, setSelLanes] = useState<string[] | null>(null)   // the lanes it covers; null: every lane
  const [selDrag, setSelDrag] = useState<number | null>(null)       // seconds the selection is being dragged by
  const [selectedSection, setSelectedSection] = useState(0)
  const [pickerLane, setPickerLane] = useState<string | null>(null)
  const [busy, setBusy] = useState<string | null>(null)
  const [muted, setMuted] = useState<Set<string>>(new Set())
  const [soloed, setSoloed] = useState<Set<string>>(new Set())
  const [stemsOpen, setStemsOpen] = useState(false)
  const { selectedLane } = useLayout()
  // What the engine mutes: muted lanes, and with any lane soloed every lane that is not.
  const silenced = useMemo(() => soloed.size === 0 ? muted
    : new Set([...project.instruments.map(i => i.id).filter(id => !soloed.has(id)), ...muted]), [muted, soloed, project])
  const { levels } = useEngine(engine)

  useEffect(() => { engine.setProject(project); engine.setStems(project.stems ?? []) }, [engine, project])

  // Playhead: follows the engine while playing.
  useEffect(() => {
    let frame = 0
    const tick = () => {
      setPosition(engine.position)
      setPlaying(engine.playing)
      frame = requestAnimationFrame(tick)
    }
    frame = requestAnimationFrame(tick)
    return () => cancelAnimationFrame(frame)
  }, [engine])

  // ---- Scrolling and zoom ----------------------------------------------------------------
  // Every change of view goes through here: zoom stays in range, and the view never scrolls past
  // the song (its end can come up to the right edge; a song shorter than the view starts at 0).
  const duration = project.song.duration
  const clampView = useCallback((v: View): View => {
    // Zooming out stops where the whole song fits.
    const fit = Math.max(MIN_PX_PER_SEC, Math.min(MAX_PX_PER_SEC, trackWidth / Math.max(1, duration)))
    const pxPerSec = Math.max(fit, Math.min(MAX_PX_PER_SEC, v.pxPerSec))
    const visible = trackWidth / pxPerSec
    return { pxPerSec, start: Math.max(0, Math.min(Math.max(0, duration - visible * 0.9), v.start)) }
  }, [duration, trackWidth])
  const view = useMemo(() => clampView(rawView), [clampView, rawView])     // also follows window resizes
  const setView = useCallback((change: View | ((v: View) => View)) =>
    setViewRaw(v => clampView(typeof change === 'function' ? change(clampView(v)) : change)), [clampView])

  /** Zooms keeping the song time under `anchorX` (px from the left of the lanes) in place. */
  const zoomBy = useCallback((factor: number, anchorX?: number) => setView(v => {
    const x = anchorX ?? Math.min(trackWidth, Math.max(0, (engine.position - v.start) * v.pxPerSec))
    const t = v.start + x / v.pxPerSec
    const pxPerSec = clampView({ start: 0, pxPerSec: v.pxPerSec * factor }).pxPerSec
    return { pxPerSec, start: t - x / pxPerSec }
  }), [clampView, engine, setView, trackWidth])
  const zoomToFit = useCallback(() => setView({ start: 0, pxPerSec: trackWidth / Math.max(1, duration) }), [duration, setView, trackWidth])
  // Z zooms to the selection (the autofill window, the loop brace, else the section); X goes back.
  const viewBeforeZoom = useRef<View | null>(null)
  const zoomTo = useCallback((s: Span) => {
    viewBeforeZoom.current = view
    const length = Math.max(0.5, s.end - s.start)
    setView({ start: s.start - length * 0.03, pxPerSec: trackWidth / (length * 1.06) })
  }, [setView, trackWidth, view])
  const zoomBack = useCallback(() => { if (viewBeforeZoom.current) { setView(viewBeforeZoom.current); viewBeforeZoom.current = null } }, [setView])

  // Wheel, the same on the timeline and the lanes: Ctrl (or Alt) zooms around the pointer; Shift or
  // a sideways trackpad swipe scrolls the song; a plain wheel scrolls the song on the timeline and
  // the lane list up and down on the lanes.
  const onWheel = useCallback<WheelHandler>((e, canvas, horizontal) => {
    const scale = e.deltaMode === 1 ? 16 : e.deltaMode === 2 ? trackWidth : 1
    const x = e.clientX - canvas.getBoundingClientRect().left
    if (e.altKey) {
      // Alt+wheel: taller or shorter lane tracks.
      e.preventDefault()
      layout.set(l => ({ trackHeight: Math.round(Math.max(40, Math.min(220, l.trackHeight * Math.pow(1.0015, -e.deltaY * scale)))) }))
      return
    }
    if (e.ctrlKey) {
      e.preventDefault()
      zoomBy(Math.pow(1.0015, -e.deltaY * scale), x)
      return
    }
    const sideways = Math.abs(e.deltaX) > Math.abs(e.deltaY)
    if (!horizontal && !e.shiftKey && !sideways) return       // native vertical scroll of the lanes
    e.preventDefault()
    const delta = (sideways ? e.deltaX : e.deltaY) * scale
    setView(v => ({ ...v, start: v.start + delta / v.pxPerSec }))
  }, [setView, trackWidth, zoomBy])

  // While playing, the view turns the page when the playhead reaches its right edge (or is out of view).
  useEffect(() => {
    if (!playing || !follow) return
    const visible = trackWidth / view.pxPerSec
    if (position < view.start || position > view.start + visible * 0.97)
      setView(v => ({ ...v, start: position - visible * 0.03 }))
  }, [follow, playing, position, setView, trackWidth, view])

  const section = project.sections[Math.min(selectedSection, project.sections.length - 1)]
  const span = project.plan[Math.min(selectedSection, project.plan.length - 1)]
  // What loops: the loop brace when there is one, else the selected section.
  const loopSpan = loopRange ?? span

  const run = useCallback(async (label: string, action: () => Promise<Project>) => {
    setBusy(label)
    onError(null)
    try {
      const next = await action()
      setProject(next)
      engine.setProject(next)
      await engine.refresh()
    } catch (e) {
      onError((e as Error).message)
    } finally {
      setBusy(null)
    }
  }, [engine, onError, setProject])

  const togglePlay = useCallback(async () => {
    if (engine.playing) { engine.stop(); return }
    engine.mode = mode
    engine.muted = silenced
    engine.loop = loop ? { start: loopSpan.start, end: loopSpan.end } : null
    const from = engine.loop && (position < loopSpan.start || position >= loopSpan.end) ? loopSpan.start : position
    await engine.play(from)
  }, [engine, loop, mode, silenced, position, loopSpan])

  // The control bar's Play button plays as Space does here.
  useEffect(() => transport.registerPlay(() => void togglePlay()), [togglePlay])

  // Changes of mode, loop or mutes apply at once while playing.
  useEffect(() => {
    engine.mode = mode
    engine.muted = silenced
    engine.loop = loop ? { start: loopSpan.start, end: loopSpan.end } : null
    void engine.refresh()
  }, [engine, mode, loop, silenced, loopSpan])

  const [newLane, setNewLane] = useState(false)
  const closeNewLane = useCallback(() => setNewLane(false), [])
  const addMidiTrack = async () => {
    try {
      const track = await midi.add()
      if (track) layout.set(l => ({ selectedLane: laneOf(track), regions: { ...l.regions, detail: true }, detailView: 'clip' }))
    } catch (e) { onError((e as Error).message) }
  }
  const pickLane = (choice: LaneChoice) => {
    setNewLane(false)
    if (choice.kind === 'midi') void addMidiTrack()
    else if (choice.kind === 'other') void run(`Adding ${choice.name}`, () => api.addCustomInstrument(choice.name, choice.note))
    else void run(`Adding ${LANES.find(l => l.id === choice.type)?.label ?? choice.type}`, () => api.addInstrument(choice.type))
  }
  // The File menu asks for these too.
  useEffect(() => {
    const open = (e: Event) => { if ((e as CustomEvent).detail === 'midi') void addMidiTrack(); else setNewLane(true) }
    window.addEventListener('hsassist:new-lane', open)
    return () => window.removeEventListener('hsassist:new-lane', open)
  })

  // The editing keys act on the lanes when they were clicked last (else the clip view handles them).
  // A MIDI track selected: its clips take the keys (MidiTrackRows).
  const onLanes = (action: () => void) => () => { if (focus.area === 'lanes' && !trackOfLane(layout.get().selectedLane)) action() }
  useShortcuts({
    copy: onLanes(() => { copySelection() }),
    cut: onLanes(() => { if (copySelection()) deleteSelection('Cutting') }),
    paste: onLanes(() => paste()),
    duplicate: onLanes(() => duplicate()),
    deleteSelection: onLanes(() => { if (window_) deleteSelection() }),
    selectAll: onLanes(() => { setWindow({ start: 0, end: duration }); setSelLanes(null) }),
    stopAll: () => { setWindow(null); setSelLanes(null) },
    newLane: () => setNewLane(true),
    newMidiTrack: () => void addMidiTrack(),
    playStop: () => void togglePlay(),
    loop: () => loopSelection(),
    selectLoop: () => { if (loopRange) { setWindow(loopRange); setSelLanes(null) } },
    follow: () => setFollow(f => !f),
    zoomIn: () => zoomBy(1.5),
    zoomOut: () => zoomBy(1 / 1.5),
    zoomFit: () => zoomToFit(),
    zoomToSelection: () => zoomTo(window_ ?? loopRange ?? span),
    zoomBack: () => zoomBack(),
    splitClip: () => { if (!trackOfLane(layout.get().selectedLane)) splitAtPlayhead() },
    gridNarrower: () => changeSnap(gridStep(chosenDiv, 'narrower', lastDiv.current)),
    gridWider: () => changeSnap(gridStep(chosenDiv, 'wider', lastDiv.current)),
    gridTriplet: () => changeSnap(gridStep(chosenDiv, 'triplet', lastDiv.current)),
    gridSnap: () => changeSnap(gridStep(chosenDiv, 'snap', lastDiv.current)),
    gridAdaptive: () => layout.set(l => ({ adaptiveGrid: !l.adaptiveGrid })),
    drawMode: () => setDrawMode(d => !d),
    automationMode: () => layout.set(l => ({ showAutomation: !l.showAutomation })),
    modeOriginal: () => setMode('original'),
    modePattern: () => setMode('pattern'),
    modeLayered: () => setMode('layered'),
    modeReplaced: () => setMode('replaced'),
    renameLane: () => { const lane = laneViews(project).find(l => l.id === selectedLane); if (lane) renameLane(lane) },
  })

  const seek = useCallback((time: number) => {
    const clamped = Math.max(0, Math.min(project.song.duration, time))
    void engine.seek(clamped)
    setPosition(clamped)
    // "To start" (or any seek off screen) brings the playhead into view.
    setView(v => {
      const visible = trackWidth / v.pxPerSec
      return clamped < v.start || clamped > v.start + visible ? { ...v, start: clamped - visible * 0.1 } : v
    })
    const index = project.plan.findIndex(s => clamped >= s.start && clamped < s.end)
    if (index >= 0) setSelectedSection(index)
  }, [engine, project, setView, trackWidth])

  // Ctrl+5: an adaptive grid picks the finest straight (or triplet) cell at least 12 px wide.
  const snapDiv = useMemo(() => {
    if (!adaptiveGrid || chosenDiv === 0) return chosenDiv
    const family = chosenDiv === 3 || chosenDiv === 6 ? [6, 3] : [8, 4, 2, 1]
    return family.find(d => cellPx(project, view, d) >= 12) ?? family[family.length - 1]
  }, [adaptiveGrid, chosenDiv, project, view])
  const snapTime = useCallback((time: number) => {
    if (snapDiv === 0) return time
    const beats = project.grid.beatTimes
    return timeAtBeat(beats, Math.round(beatAtTime(beats, time) * snapDiv) / snapDiv)
  }, [project, snapDiv])
  // The project's sample boxes, for playback and the clip view.
  useEffect(() => { api.clips().then(c => { setClips(c); engine.setClips(c) }).catch(() => { /* none yet */ }) }, [engine, project.song.path])
  const saveClip = useRef<number | null>(null)
  const changeClip = (lane: string, trim: ClipTrim) => {
    const next = { ...clips, [lane]: trim }
    setClips(next)
    engine.setClips(next)
    if (saveClip.current) window.clearTimeout(saveClip.current)
    saveClip.current = window.setTimeout(() => void api.setClip(lane, trim).catch(e => onError((e as Error).message)), 350)
  }
  const changeSnap = (div: number) => {
    if (div > 0) lastDiv.current = div
    layout.set({ snapDiv: div })
    try { localStorage.setItem('hsassist.snap', String(div)) } catch { /* not remembered */ }
  }


  // ---- Autofill window: Shift+drag on the timeline or a lane, or 30 s from the playhead ----------
  // Dragging across the timeline or an empty part of a lane picks the window; it never grows past
  // 60 s, and shows its length (amber while under 20 s) as it is dragged.
  const beginWindow = useCallback<WindowDrag>((anchorTime, canvas, lane) => {
    const rect = canvas.getBoundingClientRect()
    const timeAt = (x: number) => Math.max(0, Math.min(duration, view.start + (x - rect.left) / view.pxPerSec))
    const anchor = snapTime(anchorTime)
    const order = laneViews(project).map(l => l.id)
    setSelLanes(lane ? [lane] : null)
    midi.select(null)
    if (lane) layout.set({ selectedLane: lane })
    const follow = (m: MouseEvent) => {
      const t = snapTime(timeAt(m.clientX))
      setWindow(t >= anchor ? { start: anchor, end: t } : { start: t, end: anchor })
      if (!lane) return
      // Dragged up or down across other lanes: the selection covers every lane in between.
      const over = (document.elementFromPoint(m.clientX, m.clientY) as HTMLElement | null)?.closest<HTMLElement>('[data-lane]')?.dataset.lane
      const a = order.indexOf(lane), b = over ? order.indexOf(over) : -1
      if (a >= 0 && b >= 0) setSelLanes(order.slice(Math.min(a, b), Math.max(a, b) + 1))
    }
    const move = (m: MouseEvent) => follow(m)
    const up = () => { window.removeEventListener('mousemove', move); window.removeEventListener('mouseup', up) }
    window.addEventListener('mousemove', move)
    window.addEventListener('mouseup', up)
  }, [duration, project, snapTime, view])
  const windowLength = window_ ? window_.end - window_.start : 0
  const windowOk = windowLength >= MIN_WINDOW - 0.01 && windowLength <= MAX_WINDOW + 0.01
  const autofill = async (lane: string) => {
    if (!window_ || !windowOk) return
    setBusy(`Autofilling ${lane}`)
    onError(null)
    try {
      const { project: next, report } = await api.autofill(window_.start, window_.end, lane)
      setProject(next)
      engine.setProject(next)
      await engine.refresh()
      onError(`Autofilled ${report.lanes.join(', ')} from ${report.examples} examples: ` +
        Object.entries(report.perLane).map(([l, n]) => `${n} ${l}`).join(', ') +
        `; ${report.unknown} attacks unlike the window kept their old hits. Undo with Ctrl+Z.`, { kind: 'done' })
    } catch (e) {
      onError((e as Error).message)
    } finally {
      setBusy(null)
    }
  }

  // ---- Loop, as in Live ---------------------------------------------------------------
  // Ctrl+L loops the time selection (the brace moves onto it and the loop switch goes on); with no
  // selection, or the brace already on it, it switches looping. With no brace yet it takes the section.
  const loopSelection = () => {
    const same = (a: Span | null, b: Span | null) => !!a && !!b && Math.abs(a.start - b.start) < 0.002 && Math.abs(a.end - b.end) < 0.002
    if (window_ && window_.end - window_.start > 0.01 && !same(window_, loopRange)) { transport.set({ loopRange: window_, loop: true }); return }
    if (!loopRange) { transport.set({ loopRange: { start: span.start, end: span.end }, loop: true }); return }
    setLoop(l => !l)
  }
  // After clicking the brace, the arrows move it: Left/Right by a grid cell, Up/Down by its own length;
  // Ctrl+Up/Down doubles or halves it.
  useEffect(() => {
    const key = (e: KeyboardEvent) => {
      if (focus.area !== 'brace' || !loopRange || (e.target as HTMLElement).tagName === 'INPUT' || document.querySelector('.dialog-backdrop, .picker')) return
      const r = loopRange, length = r.end - r.start
      let next: Span | null = null
      const beats = project.grid.beatTimes, div = snapDiv || 4
      const cell = (t: number, d: number) => timeAtBeat(beats, Math.round(beatAtTime(beats, t) * div + d) / div)
      if (e.key === 'ArrowLeft' || e.key === 'ArrowRight') { const d = e.key === 'ArrowLeft' ? -1 : 1; next = { start: cell(r.start, d), end: cell(r.end, d) } }
      else if ((e.key === 'ArrowUp' || e.key === 'ArrowDown') && e.ctrlKey) next = { start: r.start, end: r.start + (e.key === 'ArrowUp' ? length * 2 : Math.max(0.05, length / 2)) }
      else if (e.key === 'ArrowUp' || e.key === 'ArrowDown') { const d = e.key === 'ArrowUp' ? length : -length; next = { start: r.start + d, end: r.end + d } }
      if (!next || next.start < 0 || next.end > duration + 0.01) return
      e.preventDefault()
      transport.set({ loopRange: next })
    }
    window.addEventListener('keydown', key)
    return () => window.removeEventListener('keydown', key)
  })

  // ---- Copy and paste, as in Live --------------------------------------------------------
  // The keys act on the time selection on its lanes; Ctrl+V pastes at the selection's start, else at
  // the playhead, replacing what is there for the copied length. One lane copied goes into the
  // selected lane; several go back into the same lanes. Each is one undo step.
  const laneIds = laneViews(project).map(l => l.id)
  const inSelection = (id: string) => selLanes === null || selLanes.includes(id)
  const hitsIn = (lanes: string[], s: Span, at = s.start) => Object.fromEntries(lanes.map(id => [id,
    project.hits.filter(h => h.sampleLane === id && !h.silent && h.output >= s.start - 0.0005 && h.output < s.end - 0.0005).map(h => h.output - s.start + at)]))
  const count = (lanes: Record<string, number[]>) => Object.values(lanes).reduce((n, t) => n + t.length, 0)
  const needSelection = () => onError('Select a time range first: drag over a lane (or the ruler for every lane).', { kind: 'info' })
  const copySelection = () => {
    if (!window_) { needSelection(); return false }
    clipboard = { length: window_.end - window_.start, lanes: hitsIn(selLanes ?? laneIds, window_, 0) }
    onError(`Copied ${count(clipboard.lanes)} hits from ${Object.keys(clipboard.lanes).length} lane${Object.keys(clipboard.lanes).length === 1 ? '' : 's'}.`, { kind: 'info' })
    return true
  }
  const deleteSelection = (label = 'Deleting') => {
    if (!window_) { needSelection(); return }
    const lanes = selLanes ?? laneIds, s = window_
    void run(`${label} hits`, () => api.deleteHits(lanes, s.start, s.end))
  }
  const paste = () => {
    if (!clipboard) { onError('Nothing copied yet: select a time range and press Ctrl+C.', { kind: 'info' }); return }
    const at = window_?.start ?? snapTime(position)
    const copied = Object.entries(clipboard.lanes)
    const target = copied.length === 1 && selectedLane && laneIds.includes(selectedLane) ? [[selectedLane, copied[0][1]] as const] : copied.filter(([id]) => laneIds.includes(id))
    if (target.length === 0) { onError('The copied lanes are gone: select a lane to paste into.', { kind: 'info' }); return }
    const lanes = Object.fromEntries(target.map(([id, times]) => [id, times.map(t => t + at)]))
    const length = clipboard.length
    void run(`Pasting ${count(lanes)} hits`, () => api.pasteHits(lanes, at, at + length))
    setWindow({ start: at, end: at + length })
    setSelLanes(target.map(([id]) => id))
  }
  const duplicate = () => {
    if (!window_) {
      const lane = laneViews(project).find(l => l.id === selectedLane)
      if (lane) void run(`Duplicating ${lane.label}`, () => api.duplicateInstrument(lane.id))
      return
    }
    // After itself, and the selection moves onto the copy, so Ctrl+D again repeats it.
    const s = window_, length = s.end - s.start, lanes = selLanes ?? laneIds
    const copy = hitsIn(lanes, s, s.end)
    void run(`Duplicating ${count(copy)} hits`, () => api.pasteHits(copy, s.end, s.end + length))
    setWindow({ start: s.end, end: s.end + length })
  }
  /** Drops a dragged selection `offset` seconds away: moves its hits, or copies them with Ctrl. */
  const dropSelection = (offset: number, copy: boolean) => {
    if (!window_ || Math.abs(offset) < 0.002) return
    const s = window_, lanes = selLanes ?? laneIds
    const moved = hitsIn(lanes, s, s.start + offset)
    void run(`${copy ? 'Copying' : 'Moving'} ${count(moved)} hits`, () => api.pasteHits(moved, s.start + offset, s.end + offset, copy ? undefined : s))
    setWindow({ start: s.start + offset, end: s.end + offset })
  }

  // ---- Section edits ----------------------------------------------------------------------
  const saveSections = (sections: SectionEntry[]) => run('Refitting all sections', () => api.setSections(sections))
  const moveCut = (index: number, bar: number) => {
    const next = project.sections.map(s => ({ ...s }))
    next[index - 1].lastBar = bar - 1
    next[index].firstBar = bar
    void saveSections(next)
  }
  const splitAtPlayhead = () => {
    const bar = barAt(project, position)
    const index = project.sections.findIndex(s => bar >= s.firstBar && bar <= s.lastBar)
    const s = project.sections[index]
    if (!s || bar === s.firstBar) return
    const next = [...project.sections]
    next.splice(index, 1, { ...s, lastBar: bar - 1 },
      { ...s, name: `${s.name} b`, firstBar: bar })
    void saveSections(next)
  }
  const mergeWithNext = () => {
    const i = selectedSection
    if (i + 1 >= project.sections.length) return
    const next = [...project.sections]
    next.splice(i, 2, { ...next[i], lastBar: next[i + 1].lastBar })
    void saveSections(next)
  }
  const exportMp3 = async () => {
    setBusy('Rendering MP3')
    onError(null)
    try {
      const lanes = Object.fromEntries(project.instruments.map(l => [l.id, gainOf(engine.laneLevel(l.id))]))
      const r = await api.exportMp3({ mode, song: gainOf(levels.song), drums: gainOf(levels.drums), lanes, muted: [...muted] })
      onError(`MP3 written: ${fileName(r.path)}${r.limitedDb > 0 ? ` (loudest peaks limited by up to ${r.limitedDb} dB so it does not clip)` : ''}`,
              { kind: 'done', reveal: r.path })
    } catch (e) {
      onError((e as Error).message)
    } finally {
      setBusy(null)
    }
  }
  const renameLane = (lane: LaneView) => {
    const name = window.prompt(`Name for this ${lane.label} lane (empty: the type's name)`, lane.named ? lane.label : '')
    if (name !== null) void run(`Renaming ${lane.label}`, () => api.setInstrument(lane.id, name || null, lane.ownNote ? lane.note : null))
  }
  const rename = () => {
    const name = window.prompt('Section name', section.name)
    if (!name) return
    void saveSections(project.sections.map((s, i) => i === selectedSection ? { ...s, name } : s))
  }

  // The clip view shows the selected lane (else the first) in the selected section.
  const clipLane = laneViews(project).find(l => l.id === selectedLane) ?? laneViews(project)[0]
  const midiTracks = useMidi()
  const midiTrack = midiTracks.find(t => laneOf(t) === selectedLane)
  const clipSamples = (() => {
    if (!clipLane) return { files: [] as string[], auto: true }
    const groups = project.soundLanes[clipLane.id] ?? []
    if (groups.length > 0) return { files: [...new Set(groups.map(g => g.sample).filter((x): x is string => !!x))], auto: groups.every(g => g.sampleAuto) }
    return project.laneSamples[clipLane.id] ?? { files: [], auto: true }
  })()

  return (
    <div className="main">
      <div className="editor">
        <div className="topbar">
          <button className="primary" onClick={() => void togglePlay()}>{playing ? 'Pause' : 'Play'}</button>
          <button onClick={() => seek(0)}>To start</button>
          <button className={loop ? 'on' : ''} onClick={() => setLoop(!loop)}
                  title={withKeys('Loop switch: loops the brace (drag it in the strip under the sections; Ctrl+L loops the time selection)', 'loop')}>Loop</button>
          <span className="mono">{formatTime(position)} · bar {barAt(project, position)}</span>
          <select value={mode} onChange={e => setMode(e.target.value as SourceMode)} title="1 to 4">
            <option value="original">Original</option>
            <option value="pattern">Pattern only</option>
            <option value="layered">Layered</option>
            <option value="replaced">Drums replaced</option>
          </select>
          <label title="Grid: where added and moved hits land, and the grid lines">
            Grid <select value={chosenDiv} onChange={e => changeSnap(Number(e.target.value))}>
              {SNAPS.map(s => <option key={s.div} value={s.div}>{s.label}</option>)}
            </select>
          </label>
          <button className={follow ? 'on' : ''} onClick={() => setFollow(!follow)} title="Scroll with the playhead while playing (F)">Follow</button>
          <span style={{ flex: 1 }} />
          <span className="dim">Section: <b>{section.name}</b> (bars {section.firstBar}–{section.lastBar})</span>
          <button onClick={splitAtPlayhead} title={withKeys('Split the section (every lane\'s clip) at the playhead', 'splitClip')}>Split at playhead</button>
          <button onClick={mergeWithNext} disabled={selectedSection + 1 >= project.sections.length}>Merge with next</button>
          <button onClick={rename}>Rename</button>
          <span className={`autofill-bar ${window_ && !windowOk ? 'bad' : ''}`}
                title="Drag across the timeline or an empty part of a lane to pick a 20-60 s window. Then, per lane: check its hits there, Confirm, and Autofill fills the rest of the song for that lane. Each step is undoable.">
            {window_
              ? <>Window <span className="mono">{clock(window_.start)}–{clock(window_.end)}</span> · <b>{windowLength.toFixed(0)} s</b>
                  {!windowOk && <span className="warn-text"> needs 20–60 s</span>}</>
              : <span className="dim">Drag across the song to pick a 20–60 s window</span>}
            <button onClick={() => setWindow({ start: snapTime(position), end: Math.min(duration, snapTime(position + 30)) })}>30 s here</button>
            {window_ && <button onClick={() => setWindow(null)} title="Clear the window">×</button>}
          </span>
          <button onClick={() => api.exportMidi().then(r => onError(`MIDI written: ${fileName(r.path)}`, { kind: 'done', reveal: r.path })).catch(e => onError(e.message))}>Export MIDI</button>
          <button onClick={() => void exportMp3()} disabled={busy !== null}
                  title="Renders what you hear in the current mode (Original, Pattern only, Layered or Drums replaced) with the song, drums and lane volumes and mutes, as a 320 kbps MP3">
            Export MP3
          </button>
          {busy && <span className="dim">{busy}…</span>}
        </div>

        <div className="timeline-row overview-row">
          <div className="lane-head mix-head dim" title="The whole song: drag the box to scroll, click to jump">Overview</div>
          <Overview project={project} view={view} visible={trackWidth / view.pxPerSec} position={position} loopRange={loop ? loopSpan : null}
                    onScroll={start => setView(v => ({ ...v, start }))} />
        </div>
        <div className="timeline-row ruler-row">
          <div className="lane-head mix-head">
            <Fader label="Pattern" value={levels.drums} reset={0.95} onChange={v => engine.setLevel('drums', v)}
                   title="Volume of every lane's samples together" />
          </div>
          <Timeline project={project} view={view} position={position} onWheel={onWheel} onWidth={setTrackWidth}
                    loopRange={loopRange} loopOn={loop}
                    onLoopRange={(r, on) => transport.set({ loopRange: r, ...(on !== undefined ? { loop: on } : {}) })}
                    onSelectLoop={() => { if (loopRange) { setWindow(loopRange); setSelLanes(null) } }} snapTime={snapTime}
                    snapDiv={snapDiv} window_={window_} onBeginWindow={beginWindow}
                    selectedSection={selectedSection} onSeek={seek} onSelectSection={setSelectedSection}
                    onMoveCut={moveCut} />
        </div>

        <div className="pinned-tracks">
          <TimingTrack project={project} />
          <AudioTrack name="song" label="Song" project={project} view={view} onWheel={onWheel} engine={engine}
                      level={levels.song} onLevel={v => engine.setLevel('song', v)} tall />
          <div className="track-group" onClick={() => setStemsOpen(o => !o)} title="The drum stem and each kit stem, separated from the song">
            <span>{stemsOpen ? '▾' : '▸'} Stems</span>
            <span className="dim">{engine.stemChannels.length} tracks, muted until you unmute one</span>
          </div>
          {stemsOpen && engine.stemChannels.map(stem => (
            <AudioTrack key={stem} name={stem} label={STEM_LABELS[stem] ?? stem.replace('kit_', '') + ' stem'} project={project} view={view}
                        onWheel={onWheel} engine={engine}
                        level={engine.stemLevel(stem)} onLevel={v => engine.setStemLevel(stem, v)} />
          ))}
        </div>

        <div className="lanes">
          {project.instruments.length === 0 && (
            <div className="empty-lanes">
              <p>An empty grid. Add instruments one by one: each gets the closest drum one-shot from your library, and
                you choose per lane whether to use the hits detected in the song.</p>
              <div className="big-adds">
                {LANES.filter(l => ['kick', 'snare', 'hat'].includes(l.id)).map(l => (
                  <button key={l.id} className="big-add" onClick={() => void run(`Adding ${l.label}`, () => api.addInstrument(l.id))}>
                    <span className="swatch" style={{ background: l.colour }} />
                    <b>{l.label}</b>
                    <span className="dim">{project.detectedByType[l.id] ?? 0} detected</span>
                  </button>
                ))}
              </div>
            </div>
          )}
          {laneViews(project).map(lane => (<Fragment key={lane.id}>
            <LaneRow lane={lane} project={project} view={view} engine={engine} onWheel={onWheel}
                     snapDiv={snapDiv} window_={inSelection(lane.id) ? window_ : null} onBeginWindow={(t, c) => beginWindow(t, c, lane.id)} snapTime={snapTime}
                     selDrag={selDrag} onSelDrag={setSelDrag} onDropSelection={dropSelection}
                     onMove={(from, to) => run(`Moving a ${lane.label} hit`, () => api.moveHit(lane.id, from, to))}
                     onCopyHit={to => run(`Copying a ${lane.label} hit`, () => api.addHit(lane.id, to))}
                     sectionIndex={selectedSection}
                     muted={muted.has(lane.id)} soloed={soloed.has(lane.id)} selected={selectedLane === lane.id} height={trackHeight}
                     onSelectSection={setSelectedSection} onMoveCut={moveCut}
                     onDropSample={path => void run(`Setting ${lane.label}'s sample`, async () => {
                       const next = (project.soundLanes[lane.id]?.length ?? 0) > 0 ? (await api.setLaneGroupSample(lane.id, path)).project : await api.setLaneSamples(lane.id, [path])
                       void engine.preview(path, false)
                       return next
                     })}
                     onSelect={() => layout.set({ selectedLane: lane.id })}
                     onSolo={() => setSoloed(m => { const n = new Set(m); if (n.has(lane.id)) n.delete(lane.id); else n.add(lane.id); return n })}
                     level={levels.lanes[lane.id] ?? 1} onLevel={v => engine.setLaneLevel(lane.id, v)}
                     onMute={() => setMuted(m => { const n = new Set(m); if (n.has(lane.id)) n.delete(lane.id); else n.add(lane.id); return n })}
                     onPick={() => setPickerLane(lane.id)}
                     onPreview={path => void engine.preview(path)}
                     onUseClosest={() => run(`Using the closest ${lane.label}`, () => api.setLaneSamples(lane.id, []))}
                     onAdd={t => run(`Adding a ${lane.label} hit`, () => api.addHit(lane.id, snapTime(t)))}
                     onReject={t => run(`Removing a ${lane.label} hit`, () => api.rejectHit(lane.id, t))}
                     onRemoveLane={() => run(`Removing ${lane.label}`, () => api.removeInstrument(lane.id))}
                     onDuplicate={() => run(`Duplicating ${lane.label}`, () => api.duplicateInstrument(lane.id))}
                     onRename={() => renameLane(lane)}
                     onNote={() => {
                       const text = window.prompt(`MIDI note for ${lane.label} (0-127; empty: ${lane.type === 'perc' ? PERC.note : LANES.find(l => l.id === lane.type)?.note}, shared with lanes of its type)`, lane.ownNote ? String(lane.note) : '')
                       if (text === null) return
                       const note = text.trim() === '' ? null : Number(text)
                       if (note !== null && !(Number.isInteger(note) && note >= 0 && note <= 127)) { onError('A MIDI note is a whole number from 0 to 127.'); return }
                       void run(`Setting ${lane.label}'s note`, () => api.setInstrument(lane.id, lane.named ? lane.label : null, note))
                     }}
                     onConfirm={t => run(`Confirming a ${lane.label} hit`, () => api.confirmHit(lane.id, t))}
                     onDetect={on => run(on ? `Using detected ${lane.label} hits` : `Clearing detected ${lane.label} hits`, () => api.setLaneDetect(lane.id, on))}
                     windowOk={windowOk} busy={busy !== null}
                     onConfirmWindow={() => run(`Confirming ${lane.label} in the window`, () => api.confirmWindow(window_!.start, window_!.end, lane.id))}
                     onAutofill={() => void autofill(lane.id)} />
            {showAutomation && <AutomationLane project={project} lane={lane} view={view} engine={engine} snapTime={snapTime}
                                               height={Math.max(48, Math.round(trackHeight * 0.75))} />}
          </Fragment>
          ))}
          <MidiTrackRows project={project} view={view} engine={engine} snapTime={snapTime} />
          {project.instruments.length === 0 && midiTracks.length === 0 &&
            <div className="lanes-empty dim">No lanes yet. Press <kbd>Ctrl+T</kbd> for a new lane (pick its sound type) or <kbd>Ctrl+Shift+T</kbd> for a MIDI track.</div>}
        </div>

        <div className="hscroll-row">
          <div className="zoom-head">
            <button onClick={() => zoomBy(1 / 1.5)} title="Zoom out (-)">−</button>
            <button onClick={zoomToFit} title="Whole song (0)">Fit</button>
            <button onClick={() => zoomBy(1.5)} title="Zoom in (=)">+</button>
            <span className="dim mono">{trackWidth / view.pxPerSec >= 60 ? `${(trackWidth / view.pxPerSec / 60).toFixed(1)} min` : `${(trackWidth / view.pxPerSec).toFixed(1)} s`} shown</span>
          </div>
          <ScrollBar duration={duration} start={view.start} visible={trackWidth / view.pxPerSec} position={position}
                     onScroll={start => setView(v => ({ ...v, start }))} />
        </div>
      </div>

      {newLane && <NewLaneDialog onClose={closeNewLane} onPick={pickLane} other={{ colour: PERC.colour, note: PERC.note }}
        types={LANES.map(l => ({ ...l, count: project.instruments.filter(i => i.type === l.id).length }))} />}
      {clipSlot && midiTrack && createPortal(
        <PianoRoll project={project} track={midiTrack} engine={engine} snapDiv={snapDiv} onError={onError} drawMode={drawMode} />, clipSlot)}
      {clipSlot && clipLane && !midiTrack && createPortal(
        <ClipView project={project} lane={clipLane} sectionName={section.name} span={span} snapDiv={snapDiv} engine={engine}
                  samples={clipSamples.files} auto={clipSamples.auto}
                  trim={clips[clipLane.id] ?? { startMs: 0, endMs: 0, gainDb: 0 }} onTrim={t => changeClip(clipLane.id, t)}
                  onSwap={() => setPickerLane(clipLane.id)} drawMode={drawMode} onDrawMode={setDrawMode}
                  onAdd={t => run(`Adding a ${clipLane.label} hit`, () => api.addHit(clipLane.id, t))}
                  onAddMany={times => run(`Drawing ${times.length} ${clipLane.label} hits`, () => api.addHits(clipLane.id, times))}
                  onReject={t => run(`Removing a ${clipLane.label} hit`, () => api.rejectHit(clipLane.id, t))}
                  onConfirm={t => run(`Confirming a ${clipLane.label} hit`, () => api.confirmHit(clipLane.id, t))}
                  onMove={(from, to) => run(`Moving a ${clipLane.label} hit`, () => api.moveHit(clipLane.id, from, to))}
                  onQuantise={() => run(`Quantising ${clipLane.label}`, () => api.quantise(clipLane.id, span.start, span.end, snapDiv || 4))}
                  window_={window_} windowOk={windowOk} busy={busy !== null}
                  onConfirmWindow={() => run(`Confirming ${clipLane.label} in the window`, () => api.confirmWindow(window_!.start, window_!.end, clipLane.id))}
                  onAutofill={() => void autofill(clipLane.id)}
                  onDetect={on => run(on ? `Using detected ${clipLane.label} hits` : `Clearing detected ${clipLane.label} hits`, () => api.setLaneDetect(clipLane.id, on))} />,
        clipSlot)}
      {pickerLane && (
        <SamplePicker lane={pickerLane} type={project.instruments.find(i => i.id === pickerLane)?.type ?? pickerLane} project={project} engine={engine}
                      onAssign={files => (project.soundLanes[pickerLane]?.length ?? 0) > 0
                        ? run(`Setting ${pickerLane}`, async () => (await api.setLaneGroupSample(pickerLane, files[0])).project)
                        : run(`Setting ${pickerLane}`, () => api.setLaneSamples(pickerLane, files))}
                      onClose={() => setPickerLane(null)} />
      )}
    </div>
  )
}

function formatTime(t: number) {
  const m = Math.floor(t / 60)
  return `${m}:${(t - m * 60).toFixed(2).padStart(5, '0')}`
}

// ---- Shared canvas helpers ---------------------------------------------------------------

/**
 * A canvas that fills its parent (which layout sizes) at the screen's pixel density. It redraws when
 * the parent resizes or the density changes (UI zoom, Windows display scaling, or moving the window
 * to a monitor with other scaling).
 */
/**
 * A canvas sized to its parent at the device's pixel ratio. With `deps` it is drawn again only when
 * they (or the size) change; without, on every render.
 */
export function useCanvas(draw: (ctx: CanvasRenderingContext2D, width: number, height: number) => void, deps?: unknown[]) {
  const ref = useRef<HTMLCanvasElement>(null)
  const [size, setSize] = useState({ width: 800, height: 72 })
  const dpr = useDevicePixelRatio()
  useEffect(() => {
    const element = ref.current!.parentElement!
    const observer = new ResizeObserver(() => setSize({ width: element.clientWidth, height: element.clientHeight }))
    observer.observe(element)
    return () => observer.disconnect()
  }, [])
  const { width, height } = size
  const drawRef = useRef(draw)
  useEffect(() => { drawRef.current = draw })
  const key = deps ? [width, height, dpr, ...deps] : [{}]
  useEffect(() => {
    const canvas = ref.current!
    canvas.width = Math.round(width * dpr)
    canvas.height = Math.round(height * dpr)
    canvas.style.width = `${width}px`
    canvas.style.height = `${height}px`
    const ctx = canvas.getContext('2d')!
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0)
    drawRef.current(ctx, width, height)
  }, key)   // eslint-disable-line react-hooks/exhaustive-deps
  return { ref, width, height }
}

/**
 * Wheel events as a native listener: React's are passive, so they cannot stop the page from also
 * scrolling (or, with Ctrl, zooming the whole UI).
 */
function useNativeWheel(ref: React.RefObject<HTMLCanvasElement | null>, horizontal: boolean, handler: WheelHandler) {
  const latest = useRef(handler)
  useEffect(() => { latest.current = handler })
  useEffect(() => {
    const canvas = ref.current!
    const listener = (e: WheelEvent) => latest.current(e, canvas, horizontal)
    canvas.addEventListener('wheel', listener, { passive: false })
    return () => canvas.removeEventListener('wheel', listener)
  }, [ref, horizontal])
}

/** The song as a scroll bar: the thumb is the part in view; drag it, or click to jump there. */
function ScrollBar({ duration, start, visible, position, onScroll }: {
  duration: number; start: number; visible: number; position: number; onScroll: (start: number) => void
}) {
  const track = useRef<HTMLDivElement>(null)
  const drag = useRef<{ x: number; start: number } | null>(null)
  const shown = Math.min(1, visible / Math.max(duration, 0.001))
  const left = Math.min(1 - shown, start / Math.max(duration, 0.001))
  const secondsPerPx = () => duration / Math.max(1, track.current!.clientWidth)
  return (
    <div className="hscroll" ref={track}
         onPointerDown={e => {
           const rect = track.current!.getBoundingClientRect()
           const thumbLeft = rect.left + left * rect.width, thumbRight = thumbLeft + Math.max(16, shown * rect.width)
           if (e.clientX < thumbLeft || e.clientX > thumbRight)
             onScroll((e.clientX - rect.left) * secondsPerPx() - visible / 2)   // jump: centre the view there
           drag.current = { x: e.clientX, start: e.clientX < thumbLeft || e.clientX > thumbRight ? (e.clientX - rect.left) * secondsPerPx() - visible / 2 : start }
           track.current!.setPointerCapture(e.pointerId)
         }}
         onPointerMove={e => { if (drag.current) onScroll(drag.current.start + (e.clientX - drag.current.x) * secondsPerPx()) }}
         onPointerUp={() => { drag.current = null }}
         onPointerCancel={() => { drag.current = null }}>
      <div className="hscroll-thumb" style={{ left: `${left * 100}%`, width: `max(16px, ${shown * 100}%)` }} />
      <div className="hscroll-playhead" style={{ left: `${Math.min(1, position / Math.max(duration, 0.001)) * 100}%` }} />
    </div>
  )
}

function useDevicePixelRatio() {
  const [dpr, setDpr] = useState(window.devicePixelRatio || 1)
  useEffect(() => {
    const query = window.matchMedia(`(resolution: ${dpr}dppx)`)
    const changed = () => setDpr(window.devicePixelRatio || 1)
    query.addEventListener('change', changed)
    return () => query.removeEventListener('change', changed)
  }, [dpr])
  return dpr
}

export function cssVar(name: string) {
  return getComputedStyle(document.documentElement).getPropertyValue(name).trim()
}

/** Pixels per grid cell around the view (beats differ slightly in length; the first visible one is used). */
export function cellPx(project: Project, view: View, div: number) {
  const beats = project.grid.beatTimes
  const b = Math.max(0, Math.min(beats.length - 2, Math.floor(beatAtTime(beats, view.start))))
  return (beats[b + 1] - beats[b]) * view.pxPerSec / Math.max(1, div)
}

/** Bar lines, beat lines, and the snap grid's cell lines (each only when far enough apart to read). */
export function drawGrid(ctx: CanvasRenderingContext2D, project: Project, view: View, width: number, height: number, div = 4) {
  const beats = project.grid.beatTimes
  const perBar = project.grid.beatsPerBar
  const cells = Math.max(1, div)
  const first = Math.max(0, Math.floor(beatAtTime(beats, view.start)))
  const last = Math.ceil(beatAtTime(beats, view.start + width / view.pxPerSec))
  const beatPx = cellPx(project, view, 1)
  const showBeats = beatPx * perBar >= 60, showCells = div > 1 && beatPx / cells >= 8
  for (let b = first; b <= last; b++) {
    const isBar = b % perBar === 0
    if (isBar || showBeats) {
      ctx.fillStyle = isBar ? cssVar('--line') : 'rgba(255,255,255,0.07)'
      ctx.fillRect(Math.round((timeAtBeat(beats, b) - view.start) * view.pxPerSec), 0, 1, height)
    }
    if (showCells) {
      ctx.fillStyle = 'rgba(255,255,255,0.03)'
      for (let c = 1; c < cells; c++)
        ctx.fillRect(Math.round((timeAtBeat(beats, b + c / cells) - view.start) * view.pxPerSec), 0, 1, height)
    }
  }
}

/** The autofill window (shaded) and earlier autofill windows (outlined). */
function drawWindows(ctx: CanvasRenderingContext2D, project: Project, view: View, height: number, current: Span | null, label = false) {
  const x = (t: number) => (t - view.start) * view.pxPerSec
  ctx.strokeStyle = 'rgba(101,211,167,0.35)'
  for (const run of project.autofills ?? []) ctx.strokeRect(x(run.start) + 0.5, 0.5, x(run.end) - x(run.start), height - 1)
  if (current) {
    const length = current.end - current.start
    const colour = cssVar('--accent')
    const x0 = x(current.start), x1 = x(current.end)
    ctx.globalAlpha = 0.14
    ctx.fillStyle = colour
    ctx.fillRect(x0, 0, x1 - x0, height)
    ctx.globalAlpha = 1
    ctx.fillStyle = colour
    ctx.fillRect(Math.round(x0), 0, 2, height)
    ctx.fillRect(Math.round(x1) - 2, 0, 2, height)
    if (label) {
      const bars = barAt(project, current.end - 0.001) - barAt(project, current.start) + 1
      const text = `${clock(current.start)}–${clock(current.end)} · ${length < 10 ? length.toFixed(2) : length.toFixed(0)} s · ${bars} bar${bars === 1 ? '' : 's'}`
      ctx.font = '600 12px Segoe UI'
      const w = ctx.measureText(text).width + 10
      ctx.fillStyle = colour
      ctx.fillRect(x0 + 2, 24, w, 16)
      ctx.fillStyle = cssVar('--on-accent')
      ctx.fillText(text, x0 + 7, 36)
    }
  }
}

/** Height of a clip's title bar on a lane of this height (none on short lanes). */
function clipTitle(height: number) {
  return height >= 56 ? 15 : 0
}

/** Hit boxes fill most of a grid cell (at least 5 px, at most 28 px), so they are easy to see and grab. */
export function hitWidth(project: Project, view: View, div: number) {
  return Math.max(5, Math.min(28, cellPx(project, view, div || 4) * 0.85))
}

// ---- Timeline: waveform, bar ruler, sections ----------------------------------------------

function Timeline({ project, view, position, onWheel, onWidth, snapDiv, window_, onBeginWindow, selectedSection, onSeek, onSelectSection, onMoveCut, loopRange, loopOn, onLoopRange, onSelectLoop, snapTime }: {
  project: Project; view: View; position: number; onWheel: WheelHandler; onWidth: (width: number) => void; selectedSection: number
  loopRange: Span | null; loopOn: boolean; onLoopRange: (range: Span | null, on?: boolean) => void; onSelectLoop: () => void
  snapTime: (t: number) => number
  snapDiv: number; window_: Span | null; onBeginWindow: WindowDrag
  onSeek: (t: number) => void; onSelectSection: (i: number) => void; onMoveCut: (index: number, bar: number) => void
}) {
  const drag = useRef<{ index: number; bar: number } | null>(null)
  const [dragBar, setDragBar] = useState<{ index: number; bar: number } | null>(null)
  // The loop brace (y 22-31), as in Live: drag its middle to move it, an end to resize it, an empty
  // stretch to draw a new one (on the grid); click it to select what it holds; right-click removes it.
  const brace = useRef<{ mode: 'move' | 'start' | 'end' | 'draw'; at: number; original: Span | null; moved: boolean } | null>(null)
  const [braceDraft, setBraceDraft] = useState<Span | null>(null)

  const { ref, width } = useCanvas((ctx, w, h) => {
    ctx.fillStyle = cssVar('--panel')
    ctx.fillRect(0, 0, w, h)
    const toX = (t: number) => (t - view.start) * view.pxPerSec

    // Sections strip (top 22 px).
    project.plan.forEach((s, i) => {
      const x0 = toX(Math.max(0, s.start)), x1 = toX(Math.min(project.song.duration, s.end))
      ctx.fillStyle = cssVar(i % 2 === 0 ? '--section-a' : '--section-b')
      ctx.globalAlpha = i === selectedSection ? 1 : 0.55
      ctx.fillRect(x0, 0, x1 - x0, 22)
      ctx.globalAlpha = 1
      ctx.fillStyle = cssVar('--text')
      ctx.font = '12px Segoe UI'
      const sec = project.sections[i]
      ctx.fillText(`${sec?.name ?? s.name}  ${sec ? `${sec.firstBar}–${sec.lastBar}` : ''}`, Math.max(4, x0 + 4), 15)
      ctx.fillStyle = cssVar('--text')
      ctx.fillRect(Math.round(x0), 0, 2, 22)
    })
    if (dragBar) {
      ctx.fillStyle = cssVar('--accent')
      ctx.fillRect(toX(barStart(project, dragBar.bar)) - 1, 0, 3, h)
    }

    // Loop brace (22..31).
    const shownBrace = braceDraft ?? loopRange
    ctx.fillStyle = cssVar('--sunken')
    ctx.fillRect(0, 22, w, 9)
    if (shownBrace) {
      const bx0 = toX(shownBrace.start), bx1 = toX(shownBrace.end)
      ctx.fillStyle = cssVar(loopOn || braceDraft ? '--accent' : '--line-strong')
      ctx.fillRect(bx0, 23, bx1 - bx0, 7)
      ctx.fillRect(bx0, 22, 2, 9)
      ctx.fillRect(bx1 - 2, 22, 2, 9)
    }

    // Bar ruler (31..h).
    drawGrid(ctx, project, view, w, h, snapDiv)
    drawWindows(ctx, project, view, h, window_, true)
    const beats = project.grid.beatTimes
    ctx.fillStyle = cssVar('--text-dim')
    ctx.font = '11px Segoe UI'
    const firstBar = Math.max(1, barAt(project, view.start))
    const lastBar = barAt(project, view.start + w / view.pxPerSec) + 1
    const barWide = (beats[Math.min(beats.length - 1, project.grid.beatsPerBar)] - beats[0]) * view.pxPerSec
    const every = barWide > 40 ? 1 : barWide > 12 ? 4 : 16
    for (let bar = firstBar; bar <= lastBar; bar++)
      if ((bar - 1) % every === 0) ctx.fillText(String(bar), toX(barStart(project, bar)) + 3, 42)

    // Playhead.
    ctx.fillStyle = cssVar('--accent')
    ctx.fillRect(Math.round(toX(position)), 0, 2, h)
  })

  const timeAt = (clientX: number) => {
    const rect = ref.current!.getBoundingClientRect()
    return view.start + (clientX - rect.left) / view.pxPerSec
  }
  const cutNear = (clientX: number) => {
    const rect = ref.current!.getBoundingClientRect()
    return project.plan.findIndex((s, i) => i > 0 && Math.abs((s.start - view.start) * view.pxPerSec - (clientX - rect.left)) < 6)
  }

  useNativeWheel(ref, true, onWheel)
  useEffect(() => { onWidth(width) }, [onWidth, width])

  return (
    <div className="canvas-wrap timeline">
      <canvas ref={ref}
        onContextMenu={e => { if (e.nativeEvent.offsetY >= 22 && e.nativeEvent.offsetY < 31) { e.preventDefault(); onLoopRange(null) } }}
        onMouseDown={e => {
          if (e.button !== 0) return
          if (e.nativeEvent.offsetY >= 22 && e.nativeEvent.offsetY < 31) {
            const t = timeAt(e.clientX)
            const px = (x: number) => (x - view.start) * view.pxPerSec
            const x = e.clientX - ref.current!.getBoundingClientRect().left
            focus.area = 'brace'
            const r = loopRange
            const mode = r && Math.abs(px(r.start) - x) < 6 ? 'start' : r && Math.abs(px(r.end) - x) < 6 ? 'end'
              : r && t > r.start && t < r.end ? 'move' : 'draw'
            brace.current = { mode, at: t, original: r, moved: false }
            return
          }
          const index = e.nativeEvent.offsetY < 22 ? cutNear(e.clientX) : -1
          if (index > 0) { drag.current = { index, bar: project.sections[index].firstBar }; setDragBar(drag.current); return }
          const t = timeAt(e.clientX)
          if (e.nativeEvent.offsetY < 22) {
            const i = project.plan.findIndex(s => t >= s.start && t < s.end)
            if (i >= 0) onSelectSection(i)
            return
          }
          // A click seeks; a drag picks the autofill window.
          const startX = e.clientX, canvas = ref.current!
          const move = (m: MouseEvent) => {
            if (Math.abs(m.clientX - startX) < 5) return
            window.removeEventListener('mousemove', move)
            window.removeEventListener('mouseup', up)
            onBeginWindow(t, canvas)
          }
          const up = () => { window.removeEventListener('mousemove', move); window.removeEventListener('mouseup', up); onSeek(t) }
          window.addEventListener('mousemove', move)
          window.addEventListener('mouseup', up)
        }}
        onMouseMove={e => {
          if (brace.current && e.buttons === 1) {
            const b = brace.current, t = timeAt(e.clientX), o = b.original
            if (!b.moved && Math.abs(t - b.at) * view.pxPerSec < 3) return
            b.moved = true
            const snapped = snapTime(t)
            if (b.mode === 'move' && o) { const d = snapTime(o.start + t - b.at) - o.start; setBraceDraft({ start: Math.max(0, o.start + d), end: o.end + d }) }
            else if (b.mode === 'start' && o) setBraceDraft({ start: Math.min(snapped, o.end - 0.05), end: o.end })
            else if (b.mode === 'end' && o) setBraceDraft({ start: o.start, end: Math.max(snapped, o.start + 0.05) })
            else { const a = snapTime(b.at); setBraceDraft({ start: Math.min(a, snapped), end: Math.max(a, snapped) }) }
            return
          }
          if (!drag.current) return
          const { index } = drag.current
          const bar = Math.max(project.sections[index - 1].firstBar + 1, Math.min(project.sections[index].lastBar, barAt(project, timeAt(e.clientX) + 0.05)))
          drag.current = { index, bar }
          setDragBar(drag.current)
        }}
        onMouseUp={() => {
          if (brace.current) {
            const b = brace.current
            brace.current = null
            // A new brace turns looping on; moving or resizing one leaves the loop switch as it is.
            if (b.moved && braceDraft && braceDraft.end - braceDraft.start > 0.02) onLoopRange(braceDraft, b.mode === 'draw' ? true : undefined)
            else if (!b.moved && b.mode !== 'draw') onSelectLoop()
            setBraceDraft(null)
            return
          }
          const d = drag.current
          drag.current = null
          setDragBar(null)
          if (d && d.bar !== project.sections[d.index].firstBar) onMoveCut(d.index, d.bar)
        }} />
    </div>
  )
}

// ---- Overview strip ---------------------------------------------------------------------

/** The whole song in one strip: sections, waveform, the part in view (drag it), the loop and the playhead. */
function Overview({ project, view, visible, position, loopRange, onScroll }: {
  project: Project; view: View; visible: number; position: number; loopRange: Span | null; onScroll: (start: number) => void
}) {
  const [peaks, setPeaks] = useState<{ min: number[]; max: number[]; duration: number } | null>(null)
  useEffect(() => { api.waveform(1500).then(setPeaks).catch(() => setPeaks(null)) }, [project.song.path])
  const duration = project.song.duration
  const drag = useRef<{ x: number; start: number } | null>(null)
  const { ref, width } = useCanvas((ctx, w, h) => {
    const toX = (t: number) => t / Math.max(duration, 0.001) * w
    ctx.fillStyle = cssVar('--sunken')
    ctx.fillRect(0, 0, w, h)
    project.plan.forEach((s, i) => {
      ctx.fillStyle = cssVar(i % 2 === 0 ? '--section-a' : '--section-b')
      ctx.globalAlpha = 0.45
      ctx.fillRect(toX(Math.max(0, s.start)), 0, toX(Math.min(duration, s.end)) - toX(Math.max(0, s.start)), h)
      ctx.globalAlpha = 1
    })
    if (peaks) {
      ctx.fillStyle = cssVar('--text-faint')
      for (let x = 0; x < w; x++) {
        const i = Math.floor(x / w * peaks.min.length)
        const top = h / 2 - peaks.max[i] * (h / 2 - 2), bottom = h / 2 - peaks.min[i] * (h / 2 - 2)
        ctx.fillRect(x, top, 1, Math.max(1, bottom - top))
      }
    }
    if (loopRange) {
      ctx.fillStyle = cssVar('--accent')
      ctx.fillRect(toX(loopRange.start), 0, toX(loopRange.end) - toX(loopRange.start), 3)
    }
    ctx.strokeStyle = cssVar('--accent')
    ctx.lineWidth = 1.5
    ctx.strokeRect(toX(view.start) + 0.75, 0.75, Math.max(4, toX(view.start + visible) - toX(view.start)) - 1.5, h - 1.5)
    ctx.fillStyle = cssVar('--text')
    ctx.fillRect(Math.round(toX(position)), 0, 1, h)
  })
  const secondsAt = (clientX: number) => (clientX - ref.current!.getBoundingClientRect().left) / Math.max(1, width) * duration
  return (
    <div className="canvas-wrap overview">
      <canvas ref={ref} style={{ cursor: 'grab' }}
        onPointerDown={e => {
          const t = secondsAt(e.clientX)
          const inside = t >= view.start && t <= view.start + visible
          const start = inside ? view.start : t - visible / 2
          if (!inside) onScroll(start)
          drag.current = { x: e.clientX, start }
          ref.current!.setPointerCapture(e.pointerId)
        }}
        onPointerMove={e => { if (drag.current) onScroll(drag.current.start + (e.clientX - drag.current.x) / Math.max(1, width) * duration) }}
        onPointerUp={() => { drag.current = null }} />
    </div>
  )
}

// ---- Audio tracks: the song and its stems -------------------------------------------------

const STEM_LABELS: Record<string, string> = {
  drums: 'Drum stem', kit_kick: 'Kick stem', kit_snare: 'Snare stem', kit_hh: 'Hi-hat stem', kit_toms: 'Toms stem',
  kit_crash: 'Crash stem', kit_ride: 'Ride stem',
}

/**
 * A pinned audio track (the song, or a separated stem): its waveform on the timeline, with volume,
 * mute and solo in its header, on the same channels the mixer used. Stems start muted.
 */
function AudioTrack({ name, label, project, view, onWheel, engine, level, onLevel, tall }: {
  name: string; label: string; project: Project; view: View; onWheel: WheelHandler
  engine: AudioEngine; level: number; onLevel: (v: number) => void; tall?: boolean
}) {
  useEngine(engine)
  const [peaks, setPeaks] = useState<{ min: number[]; max: number[]; duration: number } | null>(null)
  useEffect(() => { api.waveform(8000, name === 'song' ? undefined : name).then(setPeaks).catch(() => setPeaks(null)) }, [name, project.song.path])
  const channel = engine.channel(name)
  const heard = engine.audible(name)
  const { ref } = useCanvas((ctx, w, h) => {
    ctx.fillStyle = cssVar('--bg')
    ctx.fillRect(0, 0, w, h)
    drawGrid(ctx, project, view, w, h, 1)
    if (peaks) {
      const mid = h / 2, amp = h / 2 - 3
      ctx.fillStyle = cssVar(heard ? '--text-dim' : '--line-strong')
      for (let x = 0; x < w; x++) {
        const t = view.start + x / view.pxPerSec
        const i = Math.floor((t / peaks.duration) * peaks.min.length)
        if (i < 0 || i >= peaks.min.length) continue
        const top = mid - peaks.max[i] * amp, bottom = mid - peaks.min[i] * amp
        ctx.fillRect(x, top, 1, Math.max(1, bottom - top))
      }
    }
  }, [project, view, peaks, heard])
  useNativeWheel(ref, true, onWheel)
  return (
    <div className={`lane audio-track ${tall ? 'tall' : ''}`}>
      <div className="lane-head track-head">
        <span className="track-colour" style={{ background: 'var(--line-strong)' }} />
        <div className="name">
          <span className="lane-name">{label}</span>
          <span style={{ flex: 1 }} />
          <button className={`activator ${channel.mute ? '' : 'on'}`} onClick={() => void engine.setChannel(name, { mute: !channel.mute })}
                  title={channel.mute ? 'Muted: click to hear it' : 'Click to mute'}>{channel.mute ? '○' : '●'}</button>
          <button className={channel.solo ? 'on' : ''} onClick={() => void engine.setChannel(name, { solo: !channel.solo, mute: false })}
                  title="Solo: hear only soloed tracks">S</button>
        </div>
        <div className="controls"><Fader compact value={level} onChange={onLevel} title={`${label} volume`} /></div>
      </div>
      <div className="canvas-wrap"><canvas ref={ref} /><Playhead engine={engine} view={view} /></div>
    </div>
  )
}

// ---- One lane: header and hits ------------------------------------------------------------

function LaneRow({ lane, project, view, engine, onWheel, snapDiv, window_, onBeginWindow, snapTime, onMove, onCopyHit, selDrag, onSelDrag, onDropSelection, sectionIndex, muted, soloed, selected, onSelect, onSolo, height, onSelectSection, onMoveCut, onDropSample, level, onLevel, onMute, onPick, onPreview, onUseClosest, onAdd, onReject, onRemoveLane, onConfirm, onDuplicate, onRename, onNote }: {
  soloed: boolean; selected: boolean; onSelect: () => void; onSolo: () => void; height: number
  onSelectSection: (index: number) => void; onMoveCut: (index: number, bar: number) => void
  onDropSample: (path: string) => void
  lane: LaneView; project: Project; view: View; engine: AudioEngine; onWheel: WheelHandler
  snapDiv: number; window_: Span | null; onBeginWindow: WindowDrag
  snapTime: (t: number) => number; onMove: (from: number, to: number) => void; onCopyHit: (to: number) => void
  selDrag: number | null; onSelDrag: (offset: number | null) => void; onDropSelection: (offset: number, copy: boolean) => void
  windowOk: boolean; busy: boolean; onConfirmWindow: () => void; onAutofill: () => void
  onDuplicate: () => void; onRename: () => void; onNote: () => void
  sectionIndex: number; muted: boolean; level: number; onLevel: (level: number) => void
  onMute: () => void; onPick: () => void; onPreview: (path: string) => void; onUseClosest: () => void
  onAdd: (t: number) => void; onReject: (t: number) => void; onRemoveLane: () => void
  onConfirm: (t: number) => void; onDetect: (on: boolean) => void
}) {
  const hits = useMemo(() => project.hits.filter(h => h.sampleLane === lane.id), [project, lane.id])
  const span = project.plan[sectionIndex]
  const inSection = hits.filter(h => h.time >= span.start && h.time < span.end).length
  // Dragging a hit moves it (snapped to the grid); a click without moving removes it.
  const [dragging, setDragging] = useState<{ hit: Hit; to: number } | null>(null)
  const [menu, setMenu] = useState<{ x: number; y: number } | null>(null)     // the header menu, where it opens
  const [cutDraft, setCutDraft] = useState<{ index: number; bar: number } | null>(null)
  const [dropping, setDropping] = useState(false)       // a sample from the browser is over this lane
  const groups = project.soundLanes[lane.id] ?? []
  const own = project.laneSamples[lane.id] ?? { files: [], auto: true }
  // A lane named by sound groups plays the groups' samples; otherwise its own pick or the closest one-shot.
  const shown = groups.length > 0
    ? [...new Set(groups.map(g => g.sample).filter((x): x is string => !!x))]
    : own.files
  const auto = groups.length > 0 ? groups.every(g => g.sampleAuto) : own.auto

  const { ref } = useCanvas((ctx, w, h) => {
    ctx.fillStyle = cssVar('--bg')
    ctx.fillRect(0, 0, w, h)
    const colour = cssVar(lane.colour.slice(4, -1))
    const title = clipTitle(h)
    // Each section is a clip on the lane: a box over its bars with a title bar (section and sample).
    project.plan.forEach((s, i) => {
      const cx0 = (s.start - view.start) * view.pxPerSec, cx1 = (s.end - view.start) * view.pxPerSec
      if (cx1 < 0 || cx0 > w) return
      const selected = i === sectionIndex
      ctx.globalAlpha = selected ? 0.13 : 0.07
      ctx.fillStyle = colour
      ctx.fillRect(cx0 + 1, 1, cx1 - cx0 - 2, h - 2)
      ctx.globalAlpha = 1
      if (title > 0) {
        ctx.globalAlpha = selected ? 0.55 : 0.3
        ctx.fillRect(cx0 + 1, 1, cx1 - cx0 - 2, title)
        ctx.globalAlpha = 1
        ctx.fillStyle = cssVar('--text')
        ctx.font = '11px Segoe UI'
        ctx.save()
        ctx.beginPath(); ctx.rect(cx0 + 1, 0, Math.max(0, cx1 - cx0 - 6), title); ctx.clip()
        ctx.fillText(`${project.sections[i]?.name ?? s.name}${shown[0] ? ' · ' + fileName(shown[0]) : ''}`, Math.max(cx0, 0) + 5, title - 3)
        ctx.restore()
      }
      ctx.strokeStyle = selected ? colour : cssVar('--line-strong')
      ctx.strokeRect(cx0 + 0.5, 0.5, cx1 - cx0 - 1, h - 1)
    })
    ctx.save()
    ctx.translate(0, title)
    const body = h - title
    drawGrid(ctx, project, view, w, body, snapDiv)
    drawWindows(ctx, project, view, body, window_ && selDrag !== null ? { start: window_.start + selDrag, end: window_.end + selDrag } : window_)
    const width = hitWidth(project, view, snapDiv)
    for (const hit of hits) {
      if (dragging && hit === dragging.hit) continue
      const x = (hit.output - view.start) * view.pxPerSec
      if (x < -width || x > w + 2) continue
      drawHit(ctx, hit, x, body, colour, width)
    }
    // The selection being dragged: its hits where they would land.
    if (window_ && selDrag !== null) {
      ctx.globalAlpha = 0.55
      for (const hit of hits)
        if (hit.output >= window_.start - 0.0005 && hit.output < window_.end - 0.0005)
          drawHit(ctx, hit, (hit.output + selDrag - view.start) * view.pxPerSec, body, colour, width)
      ctx.globalAlpha = 1
    }
    if (dragging) {
      const x = (dragging.to - view.start) * view.pxPerSec
      ctx.globalAlpha = 0.6
      drawHit(ctx, dragging.hit, x, body, colour, width)
      ctx.globalAlpha = 1
    }
    ctx.restore()
    if (cutDraft) {
      ctx.fillStyle = cssVar('--accent')
      ctx.fillRect((barStart(project, cutDraft.bar) - view.start) * view.pxPerSec - 1, 0, 3, h)
    }
  }, [project, view, lane.colour, sectionIndex, shown.join('|'), snapDiv, window_, hits, dragging, cutDraft, selDrag])
  useNativeWheel(ref, false, onWheel)

  return (
    <div data-lane={lane.id} className={`lane ${selected ? 'selected' : ''} ${dropping ? 'dropping' : ''}`} style={{ flex: `0 0 ${height}px`, maxHeight: 'none' }}
         onDragOver={e => { if (e.dataTransfer.types.includes(SAMPLE_DRAG)) { e.preventDefault(); setDropping(true) } }}
         onDragLeave={() => setDropping(false)}
         onDrop={e => { const path = e.dataTransfer.getData(SAMPLE_DRAG); setDropping(false); if (path) { e.preventDefault(); onSelect(); onDropSample(path) } }}>
      <div className="lane-head track-head" onMouseDown={onSelect}
           onContextMenu={e => { e.preventDefault(); onSelect(); setMenu({ x: e.clientX, y: e.clientY }) }}>
        <span className="track-colour" style={{ background: lane.colour }} />
        <div className="name">
          <span className="lane-name" onDoubleClick={onRename} title={withKeys('Double-click to rename', 'renameLane')}>{lane.label}</span>
          <span className={`mono lane-note ${lane.ownNote ? '' : 'dim'}`} onClick={onNote}
                title={lane.ownNote ? `MIDI note ${lane.note} (this lane's own)` : `MIDI note ${lane.note}, shared with lanes of its type: click to give it its own`}>{lane.note}</span>
          <span style={{ flex: 1 }} />
          <span className="dim mono" title="Hits in the selected section">{inSection}</span>
          <button className={`activator ${muted ? '' : 'on'}`} onClick={onMute} title={muted ? 'Muted: click to hear this lane' : 'Click to mute this lane'}>{muted ? '○' : '●'}</button>
          <button className={soloed ? 'on' : ''} onClick={onSolo} title="Solo: hear only soloed lanes">S</button>
          <button onClick={e => { const r = e.currentTarget.getBoundingClientRect(); setMenu(m => m ? null : { x: r.right - 210, y: r.bottom + 2 }) }}
                  title="More (or right-click the header)">⋮</button>
        </div>
        <div className="slot" title={shown.join('\n')} onDoubleClick={onPick}>
          {groups.length > 0 && <span className="dim">Groups: </span>}
          {shown.length > 0 ? shown.map(fileName).join(' + ') : 'No drum one-shot found'}
          {shown.length > 0 && auto && <span className="dim"> (closest)</span>}
        </div>
        <div className="controls">
          <Fader compact value={level} onChange={onLevel} title={`${lane.label} volume`} />
        </div>
        {menu && (
          <div className="lane-menu" style={{ left: menu.x, top: menu.y }} onMouseLeave={() => setMenu(null)} onClick={() => setMenu(null)}>
            <button onClick={onPick}>Change sample…</button>
            {shown.length > 0 && <button onClick={() => onPreview(shown[0])}>Play the sample</button>}
            {!auto && groups.length === 0 && <button onClick={onUseClosest}>Back to the closest one-shot</button>}
            {auto && groups.length === 0 && shown.length > 0 && <button onClick={onUseClosest}>Re-pick the closest one-shot</button>}
            <button onClick={onRename}>{withKeys('Rename…', 'renameLane')}</button>
            <button onClick={onNote}>MIDI note…</button>
            <button onClick={onDuplicate}>Duplicate the lane</button>
            <button onClick={onRemoveLane}>Remove the lane</button>
          </div>
        )}
      </div>
      <div className="canvas-wrap">
        <canvas ref={ref} style={{ cursor: dragging ? 'grabbing' : 'pointer' }} onContextMenu={e => {
          // Right-click removes the hit under the pointer (never adds one).
          e.preventDefault()
          const rect = ref.current!.getBoundingClientRect()
          const t = view.start + (e.clientX - rect.left) / view.pxPerSec
          const width = hitWidth(project, view, snapDiv)
          const near = hits.filter(h => { const dx = (t - h.output) * view.pxPerSec; return dx >= -3 && dx <= width + 3 })
            .sort((a, b) => Math.abs(a.output - t) - Math.abs(b.output - t))[0]
          if (near) onReject(near.time)
        }} onMouseDown={e => {
          if (e.button !== 0) return
          const rect = ref.current!.getBoundingClientRect()
          const timeAt = (x: number) => view.start + (x - rect.left) / view.pxPerSec
          const t = timeAt(e.clientX)
          // A clip edge (a section cut): drag it to move the cut, on whole bars, for every lane.
          const cut = project.plan.findIndex((s, i) => i > 0 && Math.abs((s.start - view.start) * view.pxPerSec - (e.clientX - rect.left)) < 5)
          if (cut > 0) {
            const limit = (bar: number) => Math.max(project.sections[cut - 1].firstBar + 1, Math.min(project.sections[cut].lastBar, bar))
            const move = (m: MouseEvent) => setCutDraft({ index: cut, bar: limit(barAt(project, timeAt(m.clientX) + 0.05)) })
            const up = (m: MouseEvent) => {
              window.removeEventListener('mousemove', move)
              window.removeEventListener('mouseup', up)
              setCutDraft(null)
              const bar = limit(barAt(project, timeAt(m.clientX) + 0.05))
              if (bar !== project.sections[cut].firstBar) onMoveCut(cut, bar)
            }
            window.addEventListener('mousemove', move)
            window.addEventListener('mouseup', up)
            return
          }
          // The clip's title bar selects that section (and this lane).
          if (e.nativeEvent.offsetY < clipTitle(rect.height)) {
            const i = project.plan.findIndex(s => t >= s.start && t < s.end)
            if (i >= 0) onSelectSection(i)
            onSelect()
            return
          }
          const width = hitWidth(project, view, snapDiv)
          // The box spans [x, x + width]; a few pixels of slack either side make small boxes easy to hit.
          const near = hits.filter(h => {
            const dx = (t - h.output) * view.pxPerSec
            return dx >= -3 && dx <= width + 3
          }).sort((a, b) => Math.abs(a.output - t) - Math.abs(b.output - t))[0]
          if (!near && window_ && t >= window_.start && t < window_.end) {
            // Inside the time selection: a drag moves its hits (Ctrl: copies them), a click adds a hit.
            const downX = e.clientX
            let offset: number | null = null
            const move = (m: MouseEvent) => {
              if (offset === null && Math.abs(m.clientX - downX) < 5) return
              offset = snapTime(window_.start + (m.clientX - downX) / view.pxPerSec) - window_.start
              onSelDrag(offset)
            }
            const up = (m: MouseEvent) => {
              window.removeEventListener('mousemove', move); window.removeEventListener('mouseup', up)
              onSelDrag(null)
              if (offset === null) onAdd(t)
              else onDropSelection(offset, m.ctrlKey)
            }
            window.addEventListener('mousemove', move)
            window.addEventListener('mouseup', up)
            return
          }
          if (!near) {
            // Empty space: a click adds a hit, a drag makes a time selection.
            const downX = e.clientX, canvas = ref.current!
            const move = (m: MouseEvent) => {
              if (Math.abs(m.clientX - downX) < 5) return
              window.removeEventListener('mousemove', move)
              window.removeEventListener('mouseup', up)
              onBeginWindow(t, canvas)
            }
            const up = () => { window.removeEventListener('mousemove', move); window.removeEventListener('mouseup', up); onAdd(t) }
            window.addEventListener('mousemove', move)
            window.addEventListener('mouseup', up)
            return
          }
          const startX = e.clientX
          let moved = false
          const move = (m: MouseEvent) => {
            if (Math.abs(m.clientX - startX) > 3) moved = true
            if (moved) setDragging({ hit: near, to: snapTime(near.output + (m.clientX - startX) / view.pxPerSec) })
          }
          const up = (m: MouseEvent) => {
            window.removeEventListener('mousemove', move)
            window.removeEventListener('mouseup', up)
            setDragging(null)
            // A click checks a detected hit (it becomes confirmed); a click on a confirmed one removes it.
            if (!moved) { if (near.confirmed) onReject(near.time); else onConfirm(near.time); return }
            const to = snapTime(near.output + (m.clientX - startX) / view.pxPerSec)
            // Ctrl+drag copies the hit, as in Live.
            if (Math.abs(to - near.output) > 0.002) { if (m.ctrlKey) onCopyHit(to); else onMove(near.time, to) }
          }
          window.addEventListener('mousemove', move)
          window.addEventListener('mouseup', up)
        }} />
        <Playhead engine={engine} view={view} />
      </div>
    </div>
  )
}

/**
 * A hit, in the design system's vocabulary: lane by colour, velocity by fill height (40 % to full).
 * Confirmed hits (placed, checked, or from a named sound group) are solid, with a dot when placed and a
 * tick when checked; detected suggestions are a hollow outline with a faint fill, so what still needs a
 * listen stands out. Flagged hits get a flag cap and a dashed outline.
 */
export function drawHit(ctx: CanvasRenderingContext2D, hit: Hit, x: number, h: number, colour: string, width = 5) {
  const alpha = ctx.globalAlpha
  const full = h - 8, height = Math.max(4, full * (0.4 + 0.6 * hit.velocity)), top = 4 + full - height
  if (hit.confirmed) {
    ctx.fillStyle = colour
    ctx.fillRect(x, top, width, height)
    ctx.fillStyle = cssVar('--on-lane')
    if (hit.flag === 'user-added') {
      if (width >= 6) ctx.fillRect(x + width / 2 - 1.5, top + 3, 3, 3)       // dot: placed by you
    } else if (hit.flag !== 'sound-group' && width >= 8) {
      ctx.strokeStyle = cssVar('--on-lane')                                   // tick: checked by you
      ctx.lineWidth = 1.5
      ctx.beginPath()
      ctx.moveTo(x + width / 2 - 3, top + 5)
      ctx.lineTo(x + width / 2 - 1, top + 7)
      ctx.lineTo(x + width / 2 + 3, top + 3)
      ctx.stroke()
      ctx.lineWidth = 1
    }
  } else {
    ctx.globalAlpha = alpha * 0.28
    ctx.fillStyle = colour
    ctx.fillRect(x, top, width, height)
    ctx.globalAlpha = alpha
    ctx.strokeStyle = colour
    ctx.strokeRect(x + 0.5, top + 0.5, Math.max(1, width - 1), height - 1)
  }
  if (hit.flag && !['user-added', 'sound-group', 'autofill'].includes(hit.flag)) {
    ctx.fillStyle = cssVar('--warn')
    ctx.fillRect(x, top, width, 3)
    ctx.strokeStyle = cssVar('--warn')
    ctx.setLineDash([2, 2])
    ctx.strokeRect(x - 0.5, top - 0.5, width + 1, height + 1)
    ctx.setLineDash([])
  }
  if (hit.silent) {
    ctx.strokeStyle = cssVar('--text-dim')
    ctx.setLineDash([2, 2])
    ctx.strokeRect(x + 0.5, top + 0.5, width - 1, height - 1)
    ctx.setLineDash([])
  }
}

function clock(seconds: number) {
  const m = Math.floor(seconds / 60)
  return `${m}:${String(Math.floor(seconds - m * 60)).padStart(2, '0')}`
}
