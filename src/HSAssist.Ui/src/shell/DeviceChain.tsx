import { Fragment, useEffect, useState } from 'react'
import { chains, isNative, useChains, type ChainDevice } from '../chains'
import { browseForPreset } from '../host'
import { automation, DEVICE_STEP, useAutomation } from '../automation'
import { layout } from '../layout'
import type { Notify } from '../toast'

/** The drag type a plug-in or built-in device carries from the browser onto the device view. */
export const DEVICE_DRAG = 'application/x-hsassist-device'

type ParameterInfo = { id: number; title: string; units: string; stepCount: number; default: number; value: number; automatable: boolean; display: string }
type DeviceParameters = { parameters: ParameterInfo[]; latencySamples: number; tailSamples: number; inputs: number; outputs: number; live: boolean; stateBytes: number }

async function parameterCall(method: string, lane: string, id: string, values?: Record<number, number>): Promise<DeviceParameters> {
  const response = await fetch(`/api/chains/${encodeURIComponent(lane)}/devices/${id}/parameters`, {
    method, headers: values ? { 'Content-Type': 'application/json' } : undefined, body: values ? JSON.stringify(values) : undefined,
  })
  const result = await response.json()
  if (!response.ok) throw new Error(result.error ?? `${response.status} ${response.statusText}`)
  return result as DeviceParameters
}

/**
 * The device view (Live's, in the detail region): the selected lane's devices as panels in the
 * order the export renders them, between the sample (box and pitch) and pan. Drag a plug-in or
 * built-in device from the browser onto it to add one (where it is dropped), drag a panel's title
 * to move it. A plug-in panel opens its window, lists its parameters with a search (a change is
 * kept in the device, and shows in its open window at once), and saves or loads .vstpresets.
 */
export function DeviceChain({ lane, laneLabel, onError }: { lane: string; laneLabel: string; onError: Notify }) {
  const all = useChains()
  const devices = all.lanes?.[lane] ?? []
  const roll = all.rolls?.[lane] ?? 0
  const [busy, setBusy] = useState(false)
  const [dropAt, setDropAt] = useState<number | null>(null)
  const run = (work: () => Promise<void>) => { setBusy(true); work().catch(e => onError((e as Error).message)).finally(() => setBusy(false)) }
  // A plug-in window is closed in the window itself: follow it while one is open.
  const anyOpen = devices.some(d => d.open)
  useEffect(() => {
    if (!anyOpen) return
    const id = window.setInterval(() => void chains.load().catch(() => { /* next tick */ }), 1500)
    return () => window.clearInterval(id)
  }, [anyOpen])

  // Where a drop lands: before the panel under the pointer (by its middle), else at the end.
  const indexAt = (e: React.DragEvent) => {
    const panels = [...(e.currentTarget as HTMLElement).querySelectorAll<HTMLElement>('.device-panel')]
    const i = panels.findIndex(el => { const r = el.getBoundingClientRect(); return e.clientX < r.left + r.width / 2 })
    return i < 0 ? devices.length : i
  }
  const onDrop = (e: React.DragEvent) => {
    e.preventDefault()
    const at = indexAt(e)
    setDropAt(null)
    const moved = e.dataTransfer.getData(MOVE_DRAG)
    if (moved) {
      const from = devices.findIndex(d => d.id === moved)
      if (from >= 0 && at !== from && at !== from + 1) run(() => chains.move(lane, moved, at > from ? at - 1 : at))
      return
    }
    const data = e.dataTransfer.getData(DEVICE_DRAG)
    if (!data) return
    const { path, classId, name } = JSON.parse(data) as { path: string; classId: string; name: string }
    run(async () => { await chains.add(lane, path, classId, at); onError(`${name} added to ${laneLabel}.`, { kind: 'done' }) })
  }
  const accepts = (e: React.DragEvent) => e.dataTransfer.types.includes(DEVICE_DRAG) || e.dataTransfer.types.includes(MOVE_DRAG)

  return (
    <div className={`device-view${dropAt !== null ? ' dropping' : ''}`}
         onDragOver={e => { if (accepts(e)) { e.preventDefault(); setDropAt(indexAt(e)) } }}
         onDragLeave={e => { if (!(e.currentTarget as HTMLElement).contains(e.relatedTarget as Node)) setDropAt(null) }}
         onDrop={onDrop}>
      <div className="device-fixed" title="The sample box and pitch automation (clip view and automation lanes)">Sample<br /><span className="dim">box · pitch</span></div>
      {devices.map((d, i) => <Fragment key={d.id}>
        {dropAt === i && <div className="drop-marker" />}
        <DevicePanel lane={lane} device={d} busy={busy} run={run} onError={onError} />
      </Fragment>)}
      {dropAt === devices.length && <div className="drop-marker" />}
      {devices.length === 0 && <div className="device-empty">Drop a plug-in or a built-in device here, or use + in the browser's Plug-ins and Devices, to process {laneLabel}'s sample before it is exported.</div>}
      <div className="device-fixed" title="Pan automation, baked into the sample last">Pan</div>
      <div className="device-actions">
        {devices.some(d => !d.bypass) && <button disabled={busy} onClick={() => run(() => chains.audition(lane, devices[0].id))}
                title="Hear the lane's sample through its devices as they are set now (open windows included), on the audio output in Settings">▶ Hear</button>}
        {devices.length > 0 && <button disabled={busy} onClick={() => run(() => chains.reroll(lane))}
                title={`Render every sound of this lane anew on the next export, for plug-ins that sound a little different each time${roll ? ` (re-rolled ${roll}×)` : ''}`}>Re-roll</button>}
      </div>
    </div>
  )
}

const MOVE_DRAG = 'application/x-hsassist-device-move'

/** One device: title bar (on/off, name, remove; drag it to move), its settings, and its info. */
function DevicePanel({ lane, device: d, busy, run, onError }: {
  lane: string; device: ChainDevice; busy: boolean; run: (work: () => Promise<void>) => void; onError: Notify
}) {
  const [params, setParams] = useState<DeviceParameters | null>(null)
  const [showParams, setShowParams] = useState(false)
  const [query, setQuery] = useState('')
  const loadParams = () => run(async () => { setParams(await parameterCall('GET', lane, d.id)); setShowParams(true) })
  const setParam = (id: number, value: number) => run(async () => {
    setParams(await parameterCall('PUT', lane, d.id, { [id]: value }))
    await chains.load()
  })
  const automatedCurves = useAutomation()?.devices?.[lane] ?? {}
  const automated = new Set(Object.keys(automatedCurves))
  // A: an automation curve for this parameter on the lane, starting at its value; edited in the lane's automation (A).
  const automate = (p: ParameterInfo) => {
    const key = `${d.id}:${p.id}`
    if (automated.has(key)) { layout.set({ showAutomation: true }); return }
    automation.setDevice(lane, key, { points: [{ time: 0, value: p.value, hold: false }], step: DEVICE_STEP, label: `${d.name}: ${p.title}`, default: p.value })
    layout.set({ showAutomation: true })
    onError(`Automating ${d.name}: ${p.title}. Pick it under the lane (Device ${d.name}).`, { kind: 'info' })
  }
  const q = query.trim().toLowerCase()
  const shown = (params?.parameters ?? []).filter(p => !q || p.title.toLowerCase().includes(q)).slice(0, 60)
  return (
    <div className={`device-panel${d.bypass ? ' off' : ''}${d.missing ? ' missing' : ''}${isNative(d) ? ' native' : ''}`}>
      <div className="device-title" draggable onDragStart={e => { e.dataTransfer.setData(MOVE_DRAG, d.id); e.dataTransfer.effectAllowed = 'move' }}
           title={d.missing ? `${d.name} is not installed on this computer:\n${d.path}\nThe export leaves it out; its settings are kept.`
             : `${d.name}${d.vendor ? ` by ${d.vendor}` : ''}\n${d.path}\nDrag the title to move it in the chain`}>
        <button disabled={busy} className={`power${d.bypass ? '' : ' on'}`} onClick={() => run(() => chains.bypass(lane, d.id, !d.bypass))}
                title={d.bypass ? 'Off: the export skips it. Click to turn it on' : 'On. Click to switch it off'}>{d.bypass ? '○' : '●'}</button>
        <span className="device-name">{d.name}</span>
        {d.missing && <span className="missing-badge">missing</span>}
        <span style={{ flex: 1 }} />
        <button disabled={busy} onClick={() => run(() => chains.remove(lane, d.id))} title="Remove it from the chain">✕</button>
      </div>
      <div className="device-body">
        {isNative(d) ? <NativeControls device={d} disabled={busy} onChange={state => run(() => chains.setState(lane, d.id, state))} />
          : <>
            <div className="device-buttons">
              <button className={d.open ? 'on' : ''} disabled={busy || d.missing} onClick={() => run(() => chains.openEditor(lane, d.id))}
                      title={d.open ? 'Its window is open: click to bring it to the front' : 'Open the plug-in\'s window. Its settings are kept when you close it'}>
                {d.open ? 'Window open' : 'Open window'}</button>
              <button disabled={busy || d.missing} onClick={() => showParams ? setShowParams(false) : loadParams()}
                      title="Its parameters, to read or set without the window">{showParams ? 'Hide parameters' : 'Parameters'}</button>
            </div>
            {showParams && params && <div className="device-params">
              <input placeholder={`Search ${params.parameters.length} parameters`} value={query} onChange={e => setQuery(e.target.value)} />
              <div className="param-list">
                {shown.map(p => <ParameterRow key={`${p.id}:${p.value}`} parameter={p} disabled={busy} onCommit={v => setParam(p.id, v)}
                                              automated={automated.has(`${d.id}:${p.id}`)} onAutomate={() => automate(p)} />)}
              </div>
              <div className="dim device-info">
                {params.inputs} in · {params.outputs} out · latency {params.latencySamples} samples
                {params.tailSamples > 0 ? ` · tail ${(params.tailSamples / 44100).toFixed(2)} s` : ''}{params.live ? ' · from its open window' : ''}
              </div>
            </div>}
            <div className="device-buttons">
              <button disabled={busy || d.missing} title="Save its settings as a .vstpreset (in the project's presets folder)"
                      onClick={() => run(async () => { const file = await chains.savePreset(lane, d.id); onError(`Saved ${file.replace(/^.*[\\/]/, '')}.`, { kind: 'done', reveal: file }) })}>Save preset</button>
              <button disabled={busy || d.missing || d.open} title={d.open ? 'Close its window first' : 'Load a .vstpreset into it'}
                      onClick={() => run(async () => { const file = await browseForPreset(); if (file) { await chains.loadPreset(lane, d.id, file); setParams(null); setShowParams(false) } })}>Load preset</button>
            </div>
          </>}
      </div>
    </div>
  )
}

/** A parameter: a slider for continuous ones, a stepped slider for switches and lists; kept on release. */
function ParameterRow({ parameter: p, disabled, onCommit, automated, onAutomate }: {
  parameter: ParameterInfo; disabled: boolean; onCommit: (value: number) => void; automated: boolean; onAutomate: () => void
}) {
  const [value, setValue] = useState(p.value)        // the row is keyed by its value, so a new value starts fresh
  const step = p.stepCount > 0 ? 1 / p.stepCount : 0.001
  return (
    <label className="param-row" title={`${p.title}${p.units ? ` (${p.units})` : ''}: ${p.display}${p.automatable ? '' : '\nNot automatable'}\nDouble-click to reset`}>
      <span className="param-title">{p.title}</span>
      <input type="range" min={0} max={1} step={step} value={value} disabled={disabled}
             onChange={e => setValue(Number(e.target.value))}
             onPointerUp={() => { if (value !== p.value) onCommit(value) }}
             onKeyUp={() => { if (value !== p.value) onCommit(value) }}
             onDoubleClick={() => onCommit(p.default)} />
      <span className="param-value mono">{p.display}{p.units && !p.display.includes(p.units) ? ` ${p.units}` : ''}</span>
      <button className={`param-auto${automated ? ' on' : ''}`} disabled={!p.automatable} onClick={e => { e.preventDefault(); onAutomate() }}
              title={!p.automatable ? 'This parameter cannot be automated'
                : automated ? 'Automated: its curve is in the lane\'s automation' : 'Automate it: a curve under the lane sets it per hit in the export'}>A</button>
    </label>
  )
}

type UtilityState = { gainDb: number; width: number; mono: boolean; invertLeft: boolean; invertRight: boolean }
type LimiterState = { ceilingDb: number; releaseMs: number; lookaheadMs: number }

/** The built-in devices' settings, edited in place (each change is one save). */
function NativeControls({ device, disabled, onChange }: { device: ChainDevice; disabled: boolean; onChange: (state: string) => void }) {
  const parsed = (() => { try { return JSON.parse(device.state ?? '{}') } catch { return {} } })()
  const save = (change: object) => onChange(JSON.stringify({ ...parsed, ...change }))
  // `scale`: shown as value x scale (width is stored as a factor and shown in percent).
  const number = (label: string, key: string, value: number, min: number, max: number, step: number, unit: string, title: string, scale = 1) => (
    <label className="native-param" title={title}>
      <span className="dim">{label}</span>
      <input type="number" disabled={disabled} min={min} max={max} step={step} defaultValue={value} key={`${device.id}-${key}-${value}`}
             onBlur={e => { const v = Math.min(max, Math.max(min, Number(e.target.value))); if (v !== value) save({ [key]: v / scale }) }}
             onKeyDown={e => { if (e.key === 'Enter') (e.target as HTMLInputElement).blur() }} />
      <span className="dim">{unit}</span>
    </label>)
  if (device.path === 'native:utility') {
    const u: UtilityState = { gainDb: 0, width: 1, mono: false, invertLeft: false, invertRight: false, ...parsed }
    return <span className="native-controls">
      {number('Gain', 'gainDb', u.gainDb, -48, 24, 0.5, 'dB', 'Gain in dB')}
      {number('Width', 'width', Math.round(u.width * 100), 0, 200, 5, '%', 'Stereo width: 100 % as it is, 0 % mono, 200 % twice the side signal', 100)}
      <button className={u.mono ? 'on' : ''} disabled={disabled} onClick={() => save({ mono: !u.mono })} title="Mono">Mono</button>
      <button className={u.invertLeft ? 'on' : ''} disabled={disabled} onClick={() => save({ invertLeft: !u.invertLeft })} title="Invert the left channel's polarity">ØL</button>
      <button className={u.invertRight ? 'on' : ''} disabled={disabled} onClick={() => save({ invertRight: !u.invertRight })} title="Invert the right channel's polarity">ØR</button>
    </span>
  }
  const l: LimiterState = { ceilingDb: -0.3, releaseMs: 60, lookaheadMs: 1.5, ...parsed }
  return <span className="native-controls">
    {number('Ceiling', 'ceilingDb', l.ceilingDb, -24, 0, 0.1, 'dB', 'Nothing goes above this level')}
    {number('Release', 'releaseMs', l.releaseMs, 5, 1000, 5, 'ms', 'How fast the level comes back after a peak')}
  </span>
}
