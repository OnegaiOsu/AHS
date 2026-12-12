import { useEffect, useRef, useState } from 'react'
import { api, beatAtTime, fileName, timeAtBeat, type ClipTrim, type Hit, type Project } from './api'
import type { AudioEngine } from './audio'
import { cssVar, drawGrid, drawHit, hitWidth, useCanvas, type LaneView, type View } from './Editor'
import { withKeys } from './shortcuts'

type Span = { start: number; end: number }
type Peaks = { min: number[]; max: number[]; duration: number }

/** Decodes a sample file and reduces it to min/max peaks. */
async function samplePeaks(path: string, bins = 600): Promise<Peaks> {
  const bytes = await (await fetch(api.sampleUrl(path))).arrayBuffer()
  const audio = await new OfflineAudioContext(1, 1, 44100).decodeAudioData(bytes)
  const data = audio.getChannelData(0)
  const min = new Array<number>(bins).fill(0), max = new Array<number>(bins).fill(0)
  for (let b = 0; b < bins; b++) {
    const from = Math.floor(data.length * b / bins), to = Math.floor(data.length * (b + 1) / bins)
    for (let i = from; i < to; i++) { if (data[i] < min[b]) min[b] = data[i]; if (data[i] > max[b]) max[b] = data[i] }
  }
  return { min, max, duration: audio.duration }
}

/**
 * The sample box: the lane's sample as a waveform with its start and end (drag them), gain, and
 * Swap. What is outside start and end is greyed: osu! plays the box, as the export bakes it. The
 * peak position is shown against osu!'s 5 ms rule.
 */
function SampleBox({ path, auto, trim, onTrim, onSwap, onPlay }: {
  path: string | null; auto: boolean; trim: ClipTrim; onTrim: (trim: ClipTrim) => void; onSwap: () => void; onPlay: () => void
}) {
  const [peaks, setPeaks] = useState<Peaks | null>(null)
  useEffect(() => {
    let live = true
    if (path) samplePeaks(path).then(p => { if (live) setPeaks(p) }).catch(() => { if (live) setPeaks(null) })
    return () => { live = false }
  }, [path])
  const drag = useRef<'start' | 'end' | null>(null)
  const durationMs = (peaks?.duration ?? 0) * 1000
  const endMs = trim.endMs > 0 ? trim.endMs : durationMs
  // Where the loudest point of the box sits, from its start (osu! wants it within 5 ms).
  let peakMs = 0
  if (peaks) {
    let best = -1
    const from = Math.floor(trim.startMs / durationMs * peaks.max.length), to = Math.ceil(endMs / durationMs * peaks.max.length)
    for (let i = Math.max(0, from); i < Math.min(peaks.max.length, to); i++) {
      const v = Math.max(peaks.max[i], -peaks.min[i])
      if (v > best) { best = v; peakMs = (i + 0.5) / peaks.max.length * durationMs - trim.startMs }
    }
  }
  const { ref, width } = useCanvas((ctx, w, h) => {
    ctx.fillStyle = cssVar('--sunken')
    ctx.fillRect(0, 0, w, h)
    if (!peaks) return
    const gain = Math.pow(10, trim.gainDb / 20)
    const x = (ms: number) => ms / Math.max(1, durationMs) * w
    ctx.fillStyle = cssVar('--text-dim')
    for (let px = 0; px < w; px++) {
      const i = Math.floor(px / w * peaks.min.length)
      const top = h / 2 - Math.min(1, peaks.max[i] * gain) * (h / 2 - 2), bottom = h / 2 - Math.max(-1, peaks.min[i] * gain) * (h / 2 - 2)
      ctx.fillRect(px, top, 1, Math.max(1, bottom - top))
    }
    ctx.fillStyle = 'rgba(0,0,0,0.6)'
    ctx.fillRect(0, 0, x(trim.startMs), h)
    ctx.fillRect(x(endMs), 0, w - x(endMs), h)
    ctx.fillStyle = cssVar('--accent')
    ctx.fillRect(x(trim.startMs), 0, 2, h)
    ctx.fillRect(x(endMs) - 2, 0, 2, h)
  }, [peaks, trim.startMs, trim.endMs, trim.gainDb])
  const msAt = (clientX: number) => Math.max(0, Math.min(durationMs, (clientX - ref.current!.getBoundingClientRect().left) / Math.max(1, width) * durationMs))
  const round = (ms: number) => Math.round(ms * 10) / 10
  return (
    <div className="sample-box">
      <div className="clip-toolbar">
        <b title={path ?? ''}>{path ? fileName(path) : 'No sample'}</b>{auto && path && <span className="dim">(closest one-shot)</span>}
        <span style={{ flex: 1 }} />
        <button onClick={onPlay} disabled={!path} title="Play the sample box">▶</button>
        <button onClick={onSwap} title="Choose another sample for this lane (the whole song)">Swap</button>
      </div>
      <div className="canvas-wrap sample-wave">
        <canvas ref={ref} style={{ cursor: 'ew-resize' }}
          onPointerDown={e => {
            const ms = msAt(e.clientX)
            drag.current = Math.abs(ms - trim.startMs) <= Math.abs(ms - endMs) ? 'start' : 'end'
            ref.current!.setPointerCapture(e.pointerId)
          }}
          onPointerMove={e => {
            if (!drag.current) return
            const ms = round(msAt(e.clientX))
            if (drag.current === 'start') onTrim({ ...trim, startMs: Math.min(ms, endMs - 5) })
            else onTrim({ ...trim, endMs: ms >= durationMs - 0.5 ? 0 : Math.max(ms, trim.startMs + 5) })
          }}
          onPointerUp={() => { drag.current = null }} />
      </div>
      <div className="clip-toolbar">
        <span className="mono dim">{round(trim.startMs)}–{round(endMs)} ms</span>
        <span className={`mono ${peakMs > 5 ? 'warn-text' : 'dim'}`} title="osu! wants the loudest point within 5 ms of the start">peak +{round(peakMs)} ms</span>
        <span style={{ flex: 1 }} />
        <label className="dim">Gain
          <input type="range" min={-24} max={12} step={0.5} value={trim.gainDb} onChange={e => onTrim({ ...trim, gainDb: Number(e.target.value) })} />
          <span className="mono">{trim.gainDb > 0 ? '+' : ''}{trim.gainDb.toFixed(1)} dB</span>
        </label>
        <button disabled={trim.startMs === 0 && trim.endMs === 0 && trim.gainDb === 0} onClick={() => onTrim({ startMs: 0, endMs: 0, gainDb: 0 })}>Reset</button>
      </div>
    </div>
  )
}

export type ClipViewProps = {
  project: Project
  lane: LaneView
  sectionName: string
  span: Span
  snapDiv: number
  engine: AudioEngine
  samples: string[]
  auto: boolean
  trim: ClipTrim
  onTrim: (trim: ClipTrim) => void
  onSwap: () => void
  drawMode: boolean
  onDrawMode: (on: boolean) => void
  onAdd: (time: number) => void
  onAddMany: (times: number[]) => void
  onReject: (time: number) => void
  onConfirm: (time: number) => void
  onMove: (from: number, to: number) => void
  onQuantise: () => void
  window_: Span | null
  windowOk: boolean
  busy: boolean
  onConfirmWindow: () => void
  onAutofill: () => void
  onDetect: (on: boolean) => void
}

/**
 * The clip view (Live's Clip view): the selected lane's clip in the selected section, with the
 * lane's sample box on the left and a hit editor on the right. The hit editor works like the
 * lane (click adds, a click on a detected hit confirms it, on a confirmed one removes it, drag
 * moves), plus draw mode (B: drag to place a hit on every grid cell) and Quantise. The per-lane
 * window Confirm and Autofill, and the detected-hits choice, live here.
 */
export function ClipView(props: ClipViewProps) {
  const { project, lane, span, snapDiv, window_ } = props
  const hits = project.hits.filter(h => h.sampleLane === lane.id)
  const inSection = hits.filter(h => h.output >= span.start && h.output < span.end)
  const inWindow = window_ ? hits.filter(h => !h.silent && h.time >= window_.start && h.time <= window_.end) : []
  const confirmedInWindow = inWindow.filter(h => h.confirmed).length
  const detect = project.detect[lane.id] ?? null
  const detected = project.detectedCounts[lane.id] ?? 0
  const [dragging, setDragging] = useState<{ hit: Hit; to: number } | null>(null)
  const [drawn, setDrawn] = useState<number[]>([])
  const pad = (span.end - span.start) * 0.02
  const [width, setWidth] = useState(800)
  const view: View = { start: span.start - pad, pxPerSec: width / (span.end - span.start + 2 * pad) }
  const snap = (t: number) => snapDiv === 0 ? t
    : timeAtBeat(project.grid.beatTimes, Math.round(beatAtTime(project.grid.beatTimes, t) * snapDiv) / snapDiv)
  const colour = lane.colour.slice(4, -1)

  const { ref, width: w0 } = useCanvas((ctx, w, h) => {
    ctx.fillStyle = cssVar('--bg')
    ctx.fillRect(0, 0, w, h)
    const x = (t: number) => (t - view.start) * view.pxPerSec
    ctx.fillStyle = 'rgba(255,255,255,0.03)'
    ctx.fillRect(x(span.start), 0, x(span.end) - x(span.start), h)
    drawGrid(ctx, project, view, w, h, snapDiv)
    const c = cssVar(colour)
    const size = hitWidth(project, view, snapDiv)
    for (const hit of inSection) {
      if (dragging && hit === dragging.hit) continue
      drawHit(ctx, hit, x(hit.output), h, c, size)
    }
    ctx.globalAlpha = 0.6
    if (dragging) drawHit(ctx, dragging.hit, x(dragging.to), h, c, size)
    ctx.fillStyle = c
    for (const t of drawn) ctx.fillRect(x(t), 8, size, h - 16)
    ctx.globalAlpha = 1
  }, [project, lane.id, colour, span.start, span.end, snapDiv, width, dragging, drawn])
  useEffect(() => { setWidth(w0) }, [w0])

  const timeAt = (clientX: number) => view.start + (clientX - ref.current!.getBoundingClientRect().left) / view.pxPerSec
  const nearHit = (t: number) => {
    const size = hitWidth(project, view, snapDiv)
    return inSection.filter(h => { const dx = (t - h.output) * view.pxPerSec; return dx >= -3 && dx <= size + 3 })
      .sort((a, b) => Math.abs(a.output - t) - Math.abs(b.output - t))[0]
  }

  return (
    <div className="clip-view">
      <SampleBox path={props.samples[0] ?? null} auto={props.auto} trim={props.trim} onTrim={props.onTrim} onSwap={props.onSwap}
                 onPlay={() => { if (props.samples[0]) void props.engine.previewClip(props.samples[0], props.trim) }} />
      <div className="hit-editor">
        <div className="clip-toolbar">
          <span className="track-colour-inline" style={{ background: lane.colour }} />
          <b>{lane.label}</b><span className="dim">· {props.sectionName} · {inSection.length} hits</span>
          <button className={props.drawMode ? 'on' : ''} onClick={() => props.onDrawMode(!props.drawMode)}
                  title={withKeys('Draw mode: drag to place a hit on every grid cell', 'drawMode')}>Draw</button>
          <button disabled={props.busy || snapDiv === 0} onClick={props.onQuantise}
                  title="Move this clip's hits onto the grid (one undo step)">Quantise</button>
          <span style={{ flex: 1 }} />
          {window_ && <span className="lane-window" title="This lane in the window: Confirm marks its hits there as checked; Autofill learns from the confirmed ones and fills the rest of the song for this lane">
            <span className="dim mono">{confirmedInWindow}/{inWindow.length} ✓</span>
            <button disabled={!props.windowOk || props.busy || confirmedInWindow === inWindow.length} onClick={props.onConfirmWindow}>Confirm</button>
            <button className="primary" disabled={!props.windowOk || props.busy || inWindow.length < 2} onClick={props.onAutofill}>Autofill</button>
          </span>}
          {detected > 0 && (detect === null
            ? <span className="chip ask-chip">Detected {detected}:
                <button className="primary" onClick={() => props.onDetect(true)}>Use</button>
                <button onClick={() => props.onDetect(false)}>Clear</button>
              </span>
            : <span className="chip">{detect ? `${detected} detected in use` : `${detected} detected not used`}
                <button onClick={() => props.onDetect(!detect)}>{detect ? 'Clear' : 'Use'}</button>
              </span>)}
        </div>
        <div className="canvas-wrap hit-canvas">
          <canvas ref={ref} style={{ cursor: props.drawMode ? 'crosshair' : dragging ? 'grabbing' : 'pointer' }}
            onContextMenu={e => { e.preventDefault(); const near = nearHit(timeAt(e.clientX)); if (near) props.onReject(near.time) }}
            onMouseDown={e => {
              if (e.button !== 0) return
              const t = timeAt(e.clientX)
              const near = props.drawMode ? undefined : nearHit(t)
              if (!near) {
                if (!props.drawMode) {
                  const up = () => { window.removeEventListener('mouseup', up); props.onAdd(snap(t)) }
                  window.addEventListener('mouseup', up)
                  return
                }
                // Draw mode: every grid cell crossed gets a hit, unless one is already there.
                const taken = (u: number) => hits.some(h => Math.abs(h.output - u) < 0.02)
                const placed = new Set<number>()
                const add = (u: number) => { const s = Math.round(snap(u) * 1e4) / 1e4; if (s >= span.start && s < span.end && !taken(s)) placed.add(s); setDrawn([...placed]) }
                add(t)
                const move = (m: MouseEvent) => add(timeAt(m.clientX))
                const up = () => {
                  window.removeEventListener('mousemove', move)
                  window.removeEventListener('mouseup', up)
                  setDrawn([])
                  if (placed.size > 0) props.onAddMany([...placed].sort((a, b) => a - b))
                }
                window.addEventListener('mousemove', move)
                window.addEventListener('mouseup', up)
                return
              }
              const startX = e.clientX
              let moved = false
              const move = (m: MouseEvent) => {
                if (Math.abs(m.clientX - startX) > 3) moved = true
                if (moved) setDragging({ hit: near, to: snap(near.output + (m.clientX - startX) / view.pxPerSec) })
              }
              const up = (m: MouseEvent) => {
                window.removeEventListener('mousemove', move)
                window.removeEventListener('mouseup', up)
                setDragging(null)
                if (!moved) { if (near.confirmed) props.onReject(near.time); else props.onConfirm(near.time); return }
                const to = snap(near.output + (m.clientX - startX) / view.pxPerSec)
                if (Math.abs(to - near.output) > 0.002) props.onMove(near.time, to)
              }
              window.addEventListener('mousemove', move)
              window.addEventListener('mouseup', up)
            }} />
        </div>
      </div>
    </div>
  )
}
