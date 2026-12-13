import type { AudioEngine } from './audio'
import { Playhead } from './Playhead'
import { useRef, useState } from 'react'
import type { Project } from './api'
import { automation, evaluate, PARAMETERS, quantise, UNIT, useAutomation, type Curve, type DeviceCurve, type Parameter, type Range } from './automation'
import { useChains } from './chains'
import { cssVar, drawGrid, useCanvas, type LaneView, type View } from './Editor'

const HINT: Record<Parameter, string> = {
  Volume: 'Rides on green lines: a hit on its own costs no extra file, at any level',
  Pan: 'Baked into the sample: every distinct position is another file (default step: five positions)',
  Pitch: 'Baked into the sample, played faster or slower (default step: whole semitones)',
}

/**
 * An automation lane under a track (Live's, toggled with A): a device and parameter chooser
 * pair in the header (the lane's mixer for now: volume, pan, pitch) and the curve on the same
 * timeline as the clips. Click adds a point, drag moves it, Shift-drag draws, right-click
 * deletes, double-click switches a point between a step and a slide. The dots are the value each
 * hit takes, rounded to the step.
 */
export function AutomationLane({ project, lane, view, engine, snapTime, height }: {
  project: Project; lane: LaneView; view: View; engine: AudioEngine; snapTime: (t: number) => number; height: number
}) {
  const state = useAutomation()
  const devices = (useChains().lanes?.[lane.id] ?? []).filter(d => !d.path.startsWith('native:'))
  const [parameter, setParameter] = useState<Parameter>('Volume')
  // "mixer", or a plug-in device's id: its automated parameters are chosen in the second list.
  const [device, setDevice] = useState('mixer')
  const [deviceKey, setDeviceKey] = useState<string | null>(null)
  const drag = useRef<{ index: number; drawing: boolean } | null>(null)
  const deviceCurves = Object.entries(state?.devices?.[lane.id] ?? {}).filter(([key]) => key.startsWith(`${device}:`))
  const key = device === 'mixer' ? null : (deviceCurves.find(([k]) => k === deviceKey) ?? deviceCurves[0])?.[0] ?? null
  const deviceCurve: DeviceCurve | undefined = key ? state?.devices?.[lane.id]?.[key] : undefined
  const range: Range | undefined = device === 'mixer' ? state?.ranges[parameter]
    : deviceCurve ? { min: 0, max: 1, default: deviceCurve.default, step: deviceCurve.step } : undefined
  const curve: Curve = device === 'mixer'
    ? state?.lanes[lane.id]?.[parameter] ?? { points: [], step: range?.step ?? 0 }
    : deviceCurve ?? { points: [], step: 0 }
  const hits = project.hits.filter(h => h.sampleLane === lane.id && !h.silent)
  const update = (next: Curve) => {
    if (device === 'mixer') automation.set(lane.id, parameter, next)
    else if (key && deviceCurve) automation.setDevice(lane.id, key, { ...deviceCurve, ...next })
  }

  const toY = (value: number, h: number) => range ? h - 6 - (value - range.min) / (range.max - range.min) * (h - 12) : 0
  const { ref, height: h } = useCanvas((ctx, w, ch) => {
    ctx.fillStyle = cssVar('--sunken')
    ctx.fillRect(0, 0, w, ch)
    if (!range) return
    const x = (t: number) => (t - view.start) * view.pxPerSec
    drawGrid(ctx, project, view, w, ch, 1)
    ctx.fillStyle = cssVar('--line-strong')
    ctx.fillRect(0, Math.round(toY(range.default, ch)), w, 1)
    const points = curve.points
    ctx.strokeStyle = cssVar('--accent')
    ctx.lineWidth = 1.5
    ctx.beginPath()
    if (points.length === 0) { ctx.moveTo(0, toY(range.default, ch)); ctx.lineTo(w, toY(range.default, ch)) }
    else {
      ctx.moveTo(0, toY(points[0].value, ch))
      points.forEach((p, i) => {
        ctx.lineTo(x(p.time), toY(i > 0 && points[i - 1].hold ? points[i - 1].value : p.value, ch))
        ctx.lineTo(x(p.time), toY(p.value, ch))
      })
      ctx.lineTo(w, toY(points[points.length - 1].value, ch))
    }
    ctx.stroke()
    ctx.lineWidth = 1
    ctx.fillStyle = cssVar('--accent')
    for (const p of points) {
      if (p.hold) ctx.fillRect(x(p.time) - 4, toY(p.value, ch) - 4, 8, 8)
      else { ctx.beginPath(); ctx.arc(x(p.time), toY(p.value, ch), 4, 0, Math.PI * 2); ctx.fill() }
    }
    ctx.fillStyle = cssVar('--warn')
    for (const hit of hits) {
      const hx = x(hit.output)
      if (hx < -2 || hx > w + 2) continue
      ctx.fillRect(Math.round(hx) - 1, Math.round(toY(quantise(evaluate(curve, hit.output, range.default), curve.step, range), ch)) - 1, 3, 3)
    }
  }, [project, view, state, parameter, lane.id, device, key])

  const at = (e: React.MouseEvent) => {
    const rect = ref.current!.getBoundingClientRect()
    return { x: e.clientX - rect.left, y: e.clientY - rect.top }
  }
  const timeAt = (px: number) => Math.max(0, view.start + px / view.pxPerSec)
  const valueAt = (py: number) => range ? quantise(range.min + (h - 6 - py) / (h - 12) * (range.max - range.min), 0, range) : 0
  const pointAt = (px: number, py: number) =>
    curve.points.findIndex(p => Math.abs((p.time - view.start) * view.pxPerSec - px) <= 6 && Math.abs(toY(p.value, h) - py) <= 6)

  return (
    <div className="lane automation-lane" style={{ flex: `0 0 ${height}px`, maxHeight: 'none' }}>
      <div className="lane-head track-head">
        <span className="track-colour" style={{ background: lane.colour, opacity: 0.5 }} />
        <div className="name">
          <select value={device} onChange={e => { setDevice(e.target.value); setDeviceKey(null) }}
                  title="Device: the lane's mixer, or one of its plug-ins (automate a parameter with A in its device panel)">
            <option value="mixer">Mixer</option>
            {devices.map(d => <option key={d.id} value={d.id}>{d.name}{Object.keys(state?.devices?.[lane.id] ?? {}).some(k => k.startsWith(`${d.id}:`)) ? ' •' : ''}</option>)}
          </select>
          {device === 'mixer'
            ? <select value={parameter} onChange={e => setParameter(e.target.value as Parameter)} title={HINT[parameter]}>
                {PARAMETERS.map(p => <option key={p} value={p}>{p}{state?.lanes[lane.id]?.[p] ? ' •' : ''}</option>)}
              </select>
            : <select value={key ?? ''} onChange={e => setDeviceKey(e.target.value)}
                      title="Baked into the rendered sample: every distinct value is another file (default step: nine values)">
                {deviceCurves.length === 0 && <option value="">No parameter automated: use A in its device panel</option>}
                {deviceCurves.map(([k, c]) => <option key={k} value={k}>{c.label.replace(/^[^:]*: /, '')}</option>)}
              </select>}
        </div>
        <div className="controls">
          <span className="dim">step</span>
          <input type="number" min={0} step={device !== 'mixer' ? 0.025 : parameter === 'Volume' ? 5 : parameter === 'Pan' ? 0.25 : 1} value={curve.step} style={{ width: 54 }}
                 disabled={device !== 'mixer' && !key}
                 title={curve.step > 0 ? `Values round to ${curve.step}${device === 'mixer' ? UNIT[parameter] : ' (of 0 to 1)'}` : 'Not rounded'}
                 onChange={e => update({ ...curve, step: Math.max(0, Number(e.target.value) || 0) })} />
          <button disabled={curve.points.length === 0} onClick={() => update({ ...curve, points: [] })}
                  title={device === 'mixer' ? 'Clear this curve' : 'Stop automating this parameter (its curve is removed)'}>Clear</button>
        </div>
      </div>
      <div className="canvas-wrap">
        <canvas ref={ref} style={{ cursor: 'crosshair' }}
          onMouseDown={e => {
            if (!range || e.button !== 0) return
            const { x, y } = at(e)
            const hit = pointAt(x, y)
            if (hit >= 0) { drag.current = { index: hit, drawing: false }; return }
            const point = { time: snapTime(timeAt(x)), value: valueAt(y), hold: false }
            const points = [...curve.points.filter(p => Math.abs(p.time - point.time) > 1e-6), point].sort((a, b) => a.time - b.time)
            update({ ...curve, points })
            drag.current = { index: points.indexOf(point), drawing: e.shiftKey }
          }}
          onMouseMove={e => {
            if (!drag.current || !range) return
            const { x, y } = at(e)
            const time = snapTime(timeAt(x)), value = valueAt(y)
            if (drag.current.drawing) {
              update({ ...curve, points: [...curve.points.filter(p => Math.abs(p.time - time) > 1e-6), { time, value, hold: false }] })
              return
            }
            const moved = { ...curve.points[drag.current.index], time, value }
            const points = curve.points.map((p, i) => i === drag.current!.index ? moved : p).sort((a, b) => a.time - b.time)
            drag.current.index = points.indexOf(moved)
            update({ ...curve, points })
          }}
          onMouseUp={() => { drag.current = null }}
          onMouseLeave={() => { drag.current = null }}
          onContextMenu={e => {
            e.preventDefault()
            const { x, y } = at(e)
            const hit = pointAt(x, y)
            if (hit >= 0) update({ ...curve, points: curve.points.filter((_, i) => i !== hit) })
          }}
          onDoubleClick={e => {
            const { x, y } = at(e)
            const hit = pointAt(x, y)
            if (hit >= 0) update({ ...curve, points: curve.points.map((p, i) => i === hit ? { ...p, hold: !p.hold } : p) })
          }} />
        <Playhead engine={engine} view={view} />
      </div>
    </div>
  )
}
