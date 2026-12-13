import { Fragment, useEffect, useState } from 'react'
import { chains, isNative, useChains, type ChainDevice } from '../chains'
import { browseForPreset } from '../host'
import type { Notify } from '../toast'

/**
 * The selected lane's devices (the device view's first form; V6 makes it the full device view):
 * pitch, the lane's plug-ins in order, then pan, as the export renders them. Each plug-in can be
 * switched off, moved or removed. Plug-ins are added from the browser's Plug-ins list.
 */
export function DeviceChain({ lane, laneLabel, onError }: { lane: string; laneLabel: string; onError: Notify }) {
  const all = useChains()
  const devices = all.lanes?.[lane] ?? []
  const roll = all.rolls?.[lane] ?? 0
  const [busy, setBusy] = useState(false)
  const run = (work: () => Promise<void>) => { setBusy(true); work().catch(e => onError((e as Error).message)).finally(() => setBusy(false)) }
  // A plug-in window is closed in the window itself: follow it while one is open.
  const anyOpen = devices.some(d => d.open)
  useEffect(() => {
    if (!anyOpen) return
    const id = window.setInterval(() => void chains.load().catch(() => { /* next tick */ }), 1500)
    return () => window.clearInterval(id)
  }, [anyOpen])
  return (
    <div className="detail-body chain">
      <span className="device fixed" title="The sample box and pitch (clip view and automation)">Sample · Pitch</span>
      {devices.map((d, i) => <Fragment key={d.id}>
        <span className="dim">→</span>
        <span className={`device plugin${d.bypass ? ' off' : ''}${d.missing ? ' missing' : ''}`}
              title={d.missing ? `${d.name} is not installed on this computer:\n${d.path}\nThe export leaves it out; its settings are kept.`
                : `${d.name}${d.vendor ? ` by ${d.vendor}` : ''}\n${d.path}\nState: ${d.stateBytes} bytes`}>
          {isNative(d) ? <span className="device-name native">{d.name}</span> : <button className={`device-name${d.open ? ' on' : ''}`} disabled={busy || d.missing}
                  onClick={() => run(() => chains.openEditor(lane, d.id))}
                  title={d.open ? 'Its window is open: click to bring it to the front' : 'Open the plug-in\'s window. Its settings are kept when you close it'}>{d.name}</button>}
          {isNative(d) && <NativeControls device={d} disabled={busy} onChange={state => run(() => chains.setState(lane, d.id, state))} />}
          <span className="device-tools">
            <button disabled={busy} className={d.bypass ? '' : 'on'} onClick={() => run(() => chains.bypass(lane, d.id, !d.bypass))}
                    title={d.bypass ? 'Off: the export skips it. Click to turn it on' : 'On. Click to switch it off'}>{d.bypass ? '○' : '●'}</button>
            <button disabled={busy || i === 0} onClick={() => run(() => chains.move(lane, d.id, i - 1))} title="Move earlier in the chain">◀</button>
            <button disabled={busy || i === devices.length - 1} onClick={() => run(() => chains.move(lane, d.id, i + 1))} title="Move later in the chain">▶</button>
            {!isNative(d) && <><button disabled={busy || d.missing} title="Save its settings as a .vstpreset (in the project's presets folder)"
                    onClick={() => run(async () => { const file = await chains.savePreset(lane, d.id); onError(`Saved ${file.replace(/^.*[\\/]/, '')}.`, { kind: 'done', reveal: file }) })}>Save</button>
            <button disabled={busy || d.missing || d.open} title={d.open ? 'Close its window first' : 'Load a .vstpreset into it'}
                    onClick={() => run(async () => { const file = await browseForPreset(); if (file) await chains.loadPreset(lane, d.id, file) })}>Load</button></>}
            <button disabled={busy} onClick={() => run(() => chains.remove(lane, d.id))} title="Remove it from the chain">✕</button>
          </span>
        </span>
      </Fragment>)}
      {devices.length === 0 && <><span className="dim">→</span>
        <span className="device empty" title="Add plug-ins from the browser's Plug-ins list">No plug-ins on {laneLabel}: add one from Plug-ins</span></>}
      <span className="dim">→</span>
      <span className="device fixed" title="Pan automation, baked into the sample last">Pan</span>
      {devices.some(d => !d.bypass) && <button disabled={busy} onClick={() => run(() => chains.audition(lane, devices[0].id))}
              title="Hear the lane's sample through its plug-ins as they are set now (open windows included), on the audio output in Settings">▶ Hear</button>}
      {devices.length > 0 && <button disabled={busy} onClick={() => run(() => chains.reroll(lane))}
              title={`Render every sound of this lane anew on the next export, for plug-ins that sound a little different each time${roll ? ` (re-rolled ${roll}×)` : ''}`}>Re-roll</button>}
    </div>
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
