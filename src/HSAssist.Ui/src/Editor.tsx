import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { api, barAt, barStart, beatAtTime, fileName, timeAtBeat, type Hit, type Project, type SectionEntry } from './api'
import { gainOf, useEngine, type AudioEngine, type SourceMode } from './audio'
import { Fader } from './Fader'
import { SamplePicker } from './SamplePicker'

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

type View = { start: number; pxPerSec: number }

const MIN_PX_PER_SEC = 2, MAX_PX_PER_SEC = 800
/** A wheel handler for a canvas: `horizontal` means a plain wheel scrolls the song (the timeline). */
type WheelHandler = (e: WheelEvent, canvas: HTMLCanvasElement, horizontal: boolean) => void

type Props = {
  project: Project
  setProject: (p: Project) => void
  engine: AudioEngine
  onError: (message: string | null) => void
}

export function Editor({ project, setProject, engine, onError }: Props) {
  const [rawView, setViewRaw] = useState<View>({ start: 0, pxPerSec: 40 })
  const [trackWidth, setTrackWidth] = useState(800)     // px of song visible right of the lane heads
  const [follow, setFollow] = useState(true)
  const [position, setPosition] = useState(0)
  const [playing, setPlaying] = useState(false)
  const [mode, setMode] = useState<SourceMode>('layered')
  const [loop, setLoop] = useState(false)
  const [snap, setSnap] = useState(true)
  const [selectedSection, setSelectedSection] = useState(0)
  const [pickerLane, setPickerLane] = useState<string | null>(null)
  const [busy, setBusy] = useState<string | null>(null)
  const [muted, setMuted] = useState<Set<string>>(new Set())
  const { levels } = useEngine(engine)

  useEffect(() => { engine.setProject(project) }, [engine, project])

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

  // Wheel, the same on the timeline and the lanes: Ctrl (or Alt) zooms around the pointer; Shift or
  // a sideways trackpad swipe scrolls the song; a plain wheel scrolls the song on the timeline and
  // the lane list up and down on the lanes.
  const onWheel = useCallback<WheelHandler>((e, canvas, horizontal) => {
    const scale = e.deltaMode === 1 ? 16 : e.deltaMode === 2 ? trackWidth : 1
    const x = e.clientX - canvas.getBoundingClientRect().left
    if (e.ctrlKey || e.altKey) {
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
    engine.muted = muted
    engine.loop = loop ? { start: span.start, end: span.end } : null
    const from = engine.loop && (position < span.start || position >= span.end) ? span.start : position
    await engine.play(from)
  }, [engine, loop, mode, muted, position, span])

  // Changes of mode, loop or mutes apply at once while playing.
  useEffect(() => {
    engine.mode = mode
    engine.muted = muted
    engine.loop = loop ? { start: span.start, end: span.end } : null
    void engine.refresh()
  }, [engine, mode, loop, muted, span])

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if ((e.target as HTMLElement).tagName === 'INPUT') return
      if (e.code === 'Space') { e.preventDefault(); void togglePlay() }
      if (e.key === 'l') setLoop(l => !l)
      if (e.key === 'f') setFollow(f => !f)
      if (e.key === '=' && !e.ctrlKey) zoomBy(1.5)
      if (e.key === '-' && !e.ctrlKey) zoomBy(1 / 1.5)
      if (e.key === '0' && !e.ctrlKey) zoomToFit()
      if (e.key >= '1' && e.key <= '4') setMode((['original', 'pattern', 'layered', 'replaced'] as SourceMode[])[Number(e.key) - 1])
    }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [togglePlay, zoomBy, zoomToFit])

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

  const snapTime = useCallback((time: number) => {
    if (!snap) return time
    const beats = project.grid.beatTimes
    return timeAtBeat(beats, Math.round(beatAtTime(beats, time) * 4) / 4)
  }, [project, snap])

  // ---- Section edits ----------------------------------------------------------------------
  const saveSections = (sections: SectionEntry[]) => run('Refitting all sections', () => api.setSections(sections))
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
      const lanes = Object.fromEntries(LANES.map(l => [l.id, gainOf(engine.laneLevel(l.id))]))
      const r = await api.exportMp3({ mode, song: gainOf(levels.song), drums: gainOf(levels.drums), lanes, muted: [...muted] })
      onError(`MP3 written: ${r.path}${r.limitedDb > 0 ? ` (loudest peaks limited by up to ${r.limitedDb} dB so it does not clip)` : ''}`)
    } catch (e) {
      onError((e as Error).message)
    } finally {
      setBusy(null)
    }
  }
  const rename = () => {
    const name = window.prompt('Section name', section.name)
    if (!name) return
    void saveSections(project.sections.map((s, i) => i === selectedSection ? { ...s, name } : s))
  }

  return (
    <div className="main">
      <div className="editor">
        <div className="topbar">
          <button className="primary" onClick={() => void togglePlay()}>{playing ? 'Pause' : 'Play'}</button>
          <button onClick={() => seek(0)}>To start</button>
          <button className={loop ? 'on' : ''} onClick={() => setLoop(!loop)} title="L">Loop section</button>
          <span className="mono">{formatTime(position)} · bar {barAt(project, position)}</span>
          <select value={mode} onChange={e => setMode(e.target.value as SourceMode)} title="1 to 4">
            <option value="original">Original</option>
            <option value="pattern">Pattern only</option>
            <option value="layered">Layered</option>
            <option value="replaced">Drums replaced</option>
          </select>
          <button className={snap ? 'on' : ''} onClick={() => setSnap(!snap)}>Snap 1/16</button>
          <button className={follow ? 'on' : ''} onClick={() => setFollow(!follow)} title="Scroll with the playhead while playing (F)">Follow</button>
          <span style={{ flex: 1 }} />
          <span className="dim">Section: <b>{section.name}</b> (bars {section.firstBar}–{section.lastBar})</span>
          <button onClick={splitAtPlayhead}>Split at playhead</button>
          <button onClick={mergeWithNext} disabled={selectedSection + 1 >= project.sections.length}>Merge with next</button>
          <button onClick={rename}>Rename</button>
          <button onClick={() => api.exportMidi().then(r => onError(`MIDI written: ${r.path}`)).catch(e => onError(e.message))}>Export MIDI</button>
          <button onClick={() => void exportMp3()} disabled={busy !== null}
                  title="Renders what you hear in the current mode (Original, Pattern only, Layered or Drums replaced) with the song, drums and lane volumes and mutes, as a 320 kbps MP3">
            Export MP3
          </button>
          {busy && <span className="dim">{busy}…</span>}
        </div>

        <div className="timeline-row">
          <div className="lane-head mix-head">
            <Fader label="Song" value={levels.song} onChange={v => engine.setLevel('song', v)}
                   title="Song volume (the original, or the song without drums)" />
            <Fader label="Drums" value={levels.drums} reset={0.95} onChange={v => engine.setLevel('drums', v)}
                   title="Volume of the sample pattern" />
          </div>
          <Timeline project={project} view={view} position={position} onWheel={onWheel} onWidth={setTrackWidth}
                    selectedSection={selectedSection} onSeek={seek} onSelectSection={setSelectedSection}
                    onMoveCut={(index, bar) => {
                      const next = project.sections.map(s => ({ ...s }))
                      next[index - 1].lastBar = bar - 1
                      next[index].firstBar = bar
                      void saveSections(next)
                    }} />
        </div>

        <div className="lanes">
          {LANES.map(lane => (
            <LaneRow key={lane.id} lane={lane} project={project} view={view} position={position} onWheel={onWheel}
                     sectionIndex={selectedSection}
                     muted={muted.has(lane.id)}
                     level={levels.lanes[lane.id] ?? 1} onLevel={v => engine.setLaneLevel(lane.id, v)}
                     onMute={() => setMuted(m => { const n = new Set(m); if (n.has(lane.id)) n.delete(lane.id); else n.add(lane.id); return n })}
                     onPick={() => setPickerLane(lane.id)}
                     onPreview={path => void engine.preview(path)}
                     onUseClosest={() => run(`Using the closest ${lane.label}`, () => api.setLaneSamples(lane.id, []))}
                     onAdd={t => run(`Adding a ${lane.label} hit`, () => api.addHit(lane.id, snapTime(t)))}
                     onReject={t => run(`Removing a ${lane.label} hit`, () => api.rejectHit(lane.id, t))} />
          ))}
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

      {pickerLane && (
        <SamplePicker lane={pickerLane} project={project} engine={engine}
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
function useCanvas(draw: (ctx: CanvasRenderingContext2D, width: number, height: number) => void) {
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
  useEffect(() => {
    const canvas = ref.current!
    canvas.width = Math.round(width * dpr)
    canvas.height = Math.round(height * dpr)
    canvas.style.width = `${width}px`
    canvas.style.height = `${height}px`
    const ctx = canvas.getContext('2d')!
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0)
    draw(ctx, width, height)
  })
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

function cssVar(name: string) {
  return getComputedStyle(document.documentElement).getPropertyValue(name).trim()
}

function drawGrid(ctx: CanvasRenderingContext2D, project: Project, view: View, width: number, height: number) {
  const beats = project.grid.beatTimes
  const perBar = project.grid.beatsPerBar
  const first = Math.max(0, Math.floor(beatAtTime(beats, view.start)))
  const last = Math.ceil(beatAtTime(beats, view.start + width / view.pxPerSec))
  const barWide = (beats[Math.min(beats.length - 1, perBar)] - beats[0]) * view.pxPerSec
  for (let b = first; b <= last; b++) {
    const x = (timeAtBeat(beats, b) - view.start) * view.pxPerSec
    const isBar = b % perBar === 0
    if (!isBar && barWide < 60) continue
    ctx.fillStyle = isBar ? cssVar('--line') : 'rgba(255,255,255,0.04)'
    ctx.fillRect(Math.round(x), 0, 1, height)
  }
}

// ---- Timeline: waveform, bar ruler, sections ----------------------------------------------

function Timeline({ project, view, position, onWheel, onWidth, selectedSection, onSeek, onSelectSection, onMoveCut }: {
  project: Project; view: View; position: number; onWheel: WheelHandler; onWidth: (width: number) => void; selectedSection: number
  onSeek: (t: number) => void; onSelectSection: (i: number) => void; onMoveCut: (index: number, bar: number) => void
}) {
  const [peaks, setPeaks] = useState<{ min: number[]; max: number[]; duration: number } | null>(null)
  const drag = useRef<{ index: number; bar: number } | null>(null)
  const [dragBar, setDragBar] = useState<{ index: number; bar: number } | null>(null)
  useEffect(() => { api.waveform(8000).then(setPeaks).catch(() => setPeaks(null)) }, [project.song.path])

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

    // Bar ruler (22..40).
    drawGrid(ctx, project, view, w, h)
    const beats = project.grid.beatTimes
    ctx.fillStyle = cssVar('--text-dim')
    ctx.font = '11px Segoe UI'
    const firstBar = Math.max(1, barAt(project, view.start))
    const lastBar = barAt(project, view.start + w / view.pxPerSec) + 1
    const barWide = (beats[Math.min(beats.length - 1, project.grid.beatsPerBar)] - beats[0]) * view.pxPerSec
    const every = barWide > 40 ? 1 : barWide > 12 ? 4 : 16
    for (let bar = firstBar; bar <= lastBar; bar++)
      if ((bar - 1) % every === 0) ctx.fillText(String(bar), toX(barStart(project, bar)) + 3, 36)

    // Waveform (40..h).
    if (peaks) {
      const mid = (40 + h) / 2, amp = (h - 44) / 2
      ctx.fillStyle = cssVar('--text-dim')
      for (let x = 0; x < w; x++) {
        const t = view.start + x / view.pxPerSec
        const i = Math.floor((t / peaks.duration) * peaks.min.length)
        if (i < 0 || i >= peaks.min.length) continue
        const top = mid - peaks.max[i] * amp, bottom = mid - peaks.min[i] * amp
        ctx.fillRect(x, top, 1, Math.max(1, bottom - top))
      }
    }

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
        onMouseDown={e => {
          const index = e.nativeEvent.offsetY < 22 ? cutNear(e.clientX) : -1
          if (index > 0) { drag.current = { index, bar: project.sections[index].firstBar }; setDragBar(drag.current); return }
          const t = timeAt(e.clientX)
          if (e.nativeEvent.offsetY < 22) {
            const i = project.plan.findIndex(s => t >= s.start && t < s.end)
            if (i >= 0) onSelectSection(i)
          } else onSeek(t)
        }}
        onMouseMove={e => {
          if (!drag.current) return
          const { index } = drag.current
          const bar = Math.max(project.sections[index - 1].firstBar + 1, Math.min(project.sections[index].lastBar, barAt(project, timeAt(e.clientX) + 0.05)))
          drag.current = { index, bar }
          setDragBar(drag.current)
        }}
        onMouseUp={() => {
          const d = drag.current
          drag.current = null
          setDragBar(null)
          if (d && d.bar !== project.sections[d.index].firstBar) onMoveCut(d.index, d.bar)
        }} />
    </div>
  )
}

// ---- One lane: header and hits ------------------------------------------------------------

function LaneRow({ lane, project, view, position, onWheel, sectionIndex, muted, level, onLevel, onMute, onPick, onPreview, onUseClosest, onAdd, onReject }: {
  lane: typeof LANES[number]; project: Project; view: View; position: number; onWheel: WheelHandler
  sectionIndex: number; muted: boolean; level: number; onLevel: (level: number) => void
  onMute: () => void; onPick: () => void; onPreview: (path: string) => void; onUseClosest: () => void
  onAdd: (t: number) => void; onReject: (t: number) => void
}) {
  const hits = useMemo(() => project.hits.filter(h => h.sampleLane === lane.id), [project, lane.id])
  const span = project.plan[sectionIndex]
  const inSection = hits.filter(h => h.time >= span.start && h.time < span.end).length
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
    const x0 = (span.start - view.start) * view.pxPerSec, x1 = (span.end - view.start) * view.pxPerSec
    ctx.fillStyle = 'rgba(255,255,255,0.03)'
    ctx.fillRect(x0, 0, x1 - x0, h)
    drawGrid(ctx, project, view, w, h)
    const colour = cssVar(lane.colour.slice(4, -1))
    for (const hit of hits) {
      const x = (hit.output - view.start) * view.pxPerSec
      if (x < -6 || x > w + 6) continue
      drawHit(ctx, hit, x, h, colour)
    }
    ctx.fillStyle = cssVar('--accent')
    ctx.fillRect(Math.round((position - view.start) * view.pxPerSec), 0, 2, h)
  })
  useNativeWheel(ref, false, onWheel)

  return (
    <div className="lane">
      <div className="lane-head">
        <div className="name">
          <span className="swatch" style={{ background: lane.colour }} />
          {lane.label} <span className="dim mono">{lane.note}</span>
          <span style={{ flex: 1 }} />
          <span className="dim" title="Hits in the selected section">{inSection} hits</span>
          <Fader compact value={level} onChange={onLevel} title={`${lane.label} volume`} />
          <button className={muted ? 'on' : ''} onClick={onMute} title="Mute this lane's samples">M</button>
        </div>
        <div className="slot" title={shown.join('\n')}>
          {groups.length > 0 && <span className="dim">Sound groups: </span>}
          {shown.length > 0 ? shown.map(fileName).join(' + ') : 'No drum one-shot found'}
          {shown.length > 0 && auto && <span className="dim"> (closest)</span>}
        </div>
        <div className="controls">
          <button onClick={onPick} title="Choose this lane's sample for the whole song">Change</button>
          {shown.length > 0 && <button onClick={() => onPreview(shown[0])} title="Play the sample">▶</button>}
          {!auto && groups.length === 0 && <button onClick={onUseClosest} title="Go back to the closest one-shot">Closest</button>}
        </div>
      </div>
      <div className="canvas-wrap">
        <canvas ref={ref} style={{ cursor: 'pointer' }} onMouseDown={e => {
          const rect = ref.current!.getBoundingClientRect()
          const t = view.start + (e.clientX - rect.left) / view.pxPerSec
          const near = hits.find(h => Math.abs((h.output - t) * view.pxPerSec) <= 5)
          if (near) onReject(near.time)
          else onAdd(t)
        }} />
      </div>
    </div>
  )
}

/** A hit: lane colour, brightness from velocity; outline marks hits a person or one model alone added. */
function drawHit(ctx: CanvasRenderingContext2D, hit: Hit, x: number, h: number, colour: string) {
  const top = 4, height = h - 8
  ctx.globalAlpha = 0.35 + 0.65 * hit.velocity
  ctx.fillStyle = colour
  ctx.fillRect(x - 2, top, 5, height)
  ctx.globalAlpha = 1
  if (hit.flag === 'user-added') {
    ctx.fillStyle = cssVar('--text')
    ctx.fillRect(x - 1, top - 3, 3, 3)
  } else if (hit.flag) {
    ctx.strokeStyle = cssVar('--warn')
    ctx.setLineDash([2, 2])
    ctx.strokeRect(x - 3.5, top - 1.5, 8, height + 3)
    ctx.setLineDash([])
  }
}
