import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { beatAtTime, timeAtBeat, type Project } from './api'
import { useEngine, type AudioEngine } from './audio'
import type { Notify } from './toast'
import './hitsounds.css'

// Types and calls for /api/automation.
export type Parameter = 'Volume' | 'Pan' | 'Pitch'
export type Point = { time: number; value: number; hold: boolean }
export type Curve = { points: Point[]; step: number }
type Range = { min: number; max: number; default: number; step: number }
type Budget = {
  lanes: { lane: string; hits: number; sounds: number; volumes: number }[]
  moments: number; indices: number; sampleFiles: number; layers: number; warnings: string[]
}
type View = { lanes: Record<string, Partial<Record<Parameter, Curve>>>; ranges: Record<Parameter, Range>; budget: Budget }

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

const PARAMETERS: Parameter[] = ['Volume', 'Pan', 'Pitch']
const UNIT: Record<Parameter, string> = { Volume: '%', Pan: '', Pitch: ' st' }
const HINT: Record<Parameter, string> = {
  Volume: 'Rides on green lines: a hit on its own costs no extra file, at any level.',
  Pan: 'Baked into the sample: every distinct position is another file. Default step: five positions.',
  Pitch: 'Baked into the sample (played faster or slower, as a sampler does). Default step: whole semitones.',
}
const SNAPS = [{ label: 'Off', div: 0 }, { label: '1/1', div: 1 }, { label: '1/2', div: 2 }, { label: '1/4', div: 4 }, { label: '1/8', div: 8 }, { label: '1/16', div: 16 }]
const HEIGHT = 220

/** The curve's value at a time, held before the first and after the last point (as the server does). */
function evaluate(curve: Curve | undefined, time: number, fallback: number): number {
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

function quantise(value: number, step: number, range: Range): number {
  const rounded = step > 0 ? Math.round(value / step) * step : value
  return Math.round(Math.min(range.max, Math.max(range.min, rounded)) * 1e6) / 1e6
}

/**
 * Automation: volume, pan and pitch curves per lane, drawn over the lane's hits. osu! plays whole
 * files, so each hit takes the value at its start (the dots), rounded to the curve's step; pan and
 * pitch are baked into bounced samples, so the budget meter shows what the export will need.
 * Click to add a point, drag to move it, Shift-drag to draw, right-click to delete, double-click
 * to switch a point between a step and a slide. Playback here plays the automation.
 */
export function Automation({ project, engine, onError }: { project: Project; engine: AudioEngine; onError: Notify }) {
  useEngine(engine)
  const [view, setView] = useState<View | null>(null)
  const [lane, setLane] = useState(project.instruments[0]?.id ?? '')
  const [parameter, setParameter] = useState<Parameter>('Volume')
  const [snap, setSnap] = useState(4)
  const [pxPerSecond, setPxPerSecond] = useState(40)
  const canvas = useRef<HTMLCanvasElement>(null)
  const drag = useRef<{ index: number; drawing: boolean } | null>(null)
  const saveTimer = useRef<number | null>(null)

  useEffect(() => { call<View>('GET', '/api/automation').then(setView).catch(e => onError((e as Error).message)) }, [onError])

  // Playback follows the automation as it is edited.
  useEffect(() => {
    if (!view) return
    engine.setAutomation((laneId, time) => {
      const curves = view.lanes[laneId]
      if (!curves) return { volume: 100, pan: 0, pitch: 0 }
      const at = (p: Parameter) => quantise(evaluate(curves[p], time, view.ranges[p].default), curves[p]?.step ?? view.ranges[p].step, view.ranges[p])
      return { volume: at('Volume'), pan: at('Pan'), pitch: at('Pitch') }
    })
  }, [engine, view])

  const range = view?.ranges[parameter]
  const curve: Curve = useMemo(() => view?.lanes[lane]?.[parameter] ?? { points: [], step: range?.step ?? 0 },
    [view, lane, parameter, range])
  const hits = useMemo(() => project.hits.filter(h => h.sampleLane === lane && !h.silent), [project, lane])
  const width = Math.max(600, Math.ceil(project.song.duration * pxPerSecond))

  // Local edits show at once; the server copy (and the budget) follows a moment later.
  const update = useCallback((next: Curve) => {
    if (!view) return
    const sorted = { ...next, points: [...next.points].sort((a, b) => a.time - b.time) }
    setView({ ...view, lanes: { ...view.lanes, [lane]: { ...view.lanes[lane], [parameter]: sorted } } })
    if (saveTimer.current) window.clearTimeout(saveTimer.current)
    saveTimer.current = window.setTimeout(() => {
      call<View>('PUT', `/api/automation/${encodeURIComponent(lane)}/${parameter}`, sorted)
        .then(fresh => setView(v => v ? { ...v, budget: fresh.budget } : fresh))
        .catch(e => onError((e as Error).message))
    }, 400)
  }, [view, lane, parameter, onError])

  const toX = (time: number) => time * pxPerSecond
  const toTime = (x: number) => Math.max(0, x / pxPerSecond)
  const toY = (value: number) => range ? HEIGHT - 10 - (value - range.min) / (range.max - range.min) * (HEIGHT - 20) : 0
  const toValue = (y: number) => range ? range.min + (HEIGHT - 10 - y) / (HEIGHT - 20) * (range.max - range.min) : 0
  const snapTime = useCallback((time: number) => {
    if (snap === 0) return time
    const beats = project.grid.beatTimes
    return timeAtBeat(beats, Math.round(beatAtTime(beats, time) * snap) / snap)
  }, [project, snap])

  // Draw: bar lines, the lane's hits, the curve, its points, and each hit's rounded value.
  useEffect(() => {
    const c = canvas.current
    if (!c || !range) return
    const toX = (time: number) => time * pxPerSecond
    const toY = (value: number) => HEIGHT - 10 - (value - range.min) / (range.max - range.min) * (HEIGHT - 20)
    const ctx = c.getContext('2d')!
    const css = getComputedStyle(document.documentElement)
    const color = (name: string) => css.getPropertyValue(name).trim() || '#888'
    c.width = width
    c.height = HEIGHT
    ctx.clearRect(0, 0, width, HEIGHT)
    const beats = project.grid.beatTimes
    beats.forEach((t, i) => {
      if (t < 0 || t > project.song.duration) return
      ctx.fillStyle = color(i % project.grid.beatsPerBar === 0 ? '--line-strong' : '--line')
      ctx.fillRect(Math.round(toX(t)), 0, 1, HEIGHT)
    })
    ctx.fillStyle = color('--line-strong')
    ctx.fillRect(0, Math.round(toY(range.default)), width, 1)
    ctx.fillStyle = color(`--lane-${project.instruments.find(i => i.id === lane)?.type ?? 'perc'}`)
    for (const h of hits) ctx.fillRect(Math.round(toX(h.output)), HEIGHT - 8, 2, 8)

    const points = curve.points
    ctx.strokeStyle = color('--accent')
    ctx.lineWidth = 2
    ctx.beginPath()
    if (points.length === 0) { ctx.moveTo(0, toY(range.default)); ctx.lineTo(width, toY(range.default)) }
    else {
      ctx.moveTo(0, toY(points[0].value))
      points.forEach((p, i) => {
        ctx.lineTo(toX(p.time), toY(i > 0 && points[i - 1].hold ? points[i - 1].value : p.value))
        ctx.lineTo(toX(p.time), toY(p.value))
      })
      ctx.lineTo(width, toY(points[points.length - 1].value))
    }
    ctx.stroke()
    ctx.fillStyle = color('--accent')
    for (const p of points) {
      ctx.beginPath(); ctx.arc(toX(p.time), toY(p.value), 5, 0, Math.PI * 2)
      if (p.hold) ctx.fillRect(toX(p.time) - 5, toY(p.value) - 5, 10, 10); else ctx.fill()
    }
    ctx.fillStyle = color('--warn')
    for (const h of hits) {
      const v = quantise(evaluate(curve, h.output, range.default), curve.step, range)
      ctx.fillRect(Math.round(toX(h.output)) - 1, Math.round(toY(v)) - 1, 3, 3)
    }
  }, [curve, hits, width, range, project, lane, pxPerSecond])

  const pointAt = (x: number, y: number) =>
    curve.points.findIndex(p => Math.abs(toX(p.time) - x) <= 7 && Math.abs(toY(p.value) - y) <= 7)
  const position = (e: React.MouseEvent) => {
    const rect = canvas.current!.getBoundingClientRect()
    return { x: e.clientX - rect.left, y: e.clientY - rect.top }
  }

  const onDown = (e: React.MouseEvent) => {
    if (!range || e.button !== 0) return
    const { x, y } = position(e)
    const hit = pointAt(x, y)
    if (hit >= 0) { drag.current = { index: hit, drawing: false }; return }
    const point = { time: snapTime(toTime(x)), value: quantise(toValue(y), 0, range), hold: false }
    const points = [...curve.points.filter(p => Math.abs(p.time - point.time) > 1e-6), point].sort((a, b) => a.time - b.time)
    update({ ...curve, points })
    drag.current = { index: points.indexOf(point), drawing: e.shiftKey }
  }
  const onMove = (e: React.MouseEvent) => {
    if (!drag.current || !range) return
    const { x, y } = position(e)
    const time = snapTime(toTime(x)), value = quantise(toValue(y), 0, range)
    if (drag.current.drawing) {
      // Drawing: a point at every snap position the mouse crosses.
      const points = [...curve.points.filter(p => Math.abs(p.time - time) > 1e-6), { time, value, hold: false }]
      update({ ...curve, points })
      return
    }
    const moved = { ...curve.points[drag.current.index], time, value }
    const points = curve.points.map((p, i) => i === drag.current!.index ? moved : p).sort((a, b) => a.time - b.time)
    drag.current.index = points.indexOf(moved)
    update({ ...curve, points })
  }
  const onUp = () => { drag.current = null }
  const onContext = (e: React.MouseEvent) => {
    e.preventDefault()
    const { x, y } = position(e)
    const hit = pointAt(x, y)
    if (hit >= 0) update({ ...curve, points: curve.points.filter((_, i) => i !== hit) })
  }
  const onDouble = (e: React.MouseEvent) => {
    const { x, y } = position(e)
    const hit = pointAt(x, y)
    if (hit >= 0) update({ ...curve, points: curve.points.map((p, i) => i === hit ? { ...p, hold: !p.hold } : p) })
  }

  if (!view || !range) return <div className="hs"><p className="dim">Loading…</p></div>
  const budget = view.budget
  const laneBudget = budget.lanes.find(l => l.lane === lane)

  return (
    <div className="hs" style={{ maxWidth: 'none' }}>
      <section>
        <div className="hs-row">
          <select value={lane} onChange={e => setLane(e.target.value)}>
            {project.instruments.map(i => <option key={i.id} value={i.id}>{i.name ?? i.id}</option>)}
          </select>
          {PARAMETERS.map(p => <button key={p} className={p === parameter ? 'on' : ''} onClick={() => setParameter(p)}>
            {p}{view.lanes[lane]?.[p] ? ' •' : ''}</button>)}
          <span style={{ flex: 1 }} />
          Snap <select value={snap} onChange={e => setSnap(Number(e.target.value))}>
            {SNAPS.map(s => <option key={s.div} value={s.div}>{s.label}</option>)}</select>
          Zoom <input type="range" min={10} max={300} value={pxPerSecond} onChange={e => setPxPerSecond(Number(e.target.value))} />
          <button onClick={() => engine.playing ? engine.stop() : void engine.play(engine.position)}>{engine.playing ? 'Stop' : 'Play'}</button>
        </div>
        <p className="dim">{HINT[parameter]} Click adds a point, drag moves it, Shift-drag draws, right-click deletes,
          double-click switches between a step (square) and a slide (round). Dots are the value each hit takes.</p>
        <div style={{ overflowX: 'auto', border: '1px solid var(--line)', background: 'var(--sunken)' }}>
          <canvas ref={canvas} style={{ display: 'block', cursor: 'crosshair' }}
                  onMouseDown={onDown} onMouseMove={onMove} onMouseUp={onUp} onMouseLeave={onUp}
                  onContextMenu={onContext} onDoubleClick={onDouble} />
        </div>
        <div className="hs-row">
          <span className="dim">Range {range.min}{UNIT[parameter]} to {range.max}{UNIT[parameter]}.</span>
          Step <input type="number" min={0} step={parameter === 'Volume' ? 5 : parameter === 'Pan' ? 0.25 : 1} value={curve.step}
                      style={{ width: 70 }} onChange={e => update({ ...curve, step: Math.max(0, Number(e.target.value) || 0) })} />
          <span className="dim">{curve.step > 0 ? `values round to ${curve.step}${UNIT[parameter]}` : 'not rounded'}</span>
          <button disabled={curve.points.length === 0} onClick={() => update({ ...curve, points: [] })}>Clear this curve</button>
        </div>
      </section>

      <section>
        <h3>Budget</h3>
        <div className="hs-stats">
          <div><b className="mono">{laneBudget?.sounds ?? 0}</b><span className="dim">sounds on this lane</span></div>
          <div><b className="mono">{laneBudget?.volumes ?? 0}</b><span className="dim">volumes on this lane</span></div>
          <div><b className="mono">{budget.indices}</b><span className="dim">custom indices in all</span></div>
          <div><b className="mono">{budget.sampleFiles}</b><span className="dim">hitsound files in all</span></div>
          <div><b className="mono">{budget.moments}</b><span className="dim">moments</span></div>
        </div>
        {budget.warnings.length > 0 && <ul className="hs-warnings">{budget.warnings.map((w, i) => <li key={i}>{w}</li>)}</ul>}
        <p className="dim">Counted as the export counts them (with the osu! export tab's settings). The dry run shows the files it really writes.</p>
      </section>
    </div>
  )
}
