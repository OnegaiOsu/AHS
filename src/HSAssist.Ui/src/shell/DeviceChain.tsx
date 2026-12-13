import { Fragment, useEffect, useState } from 'react'
import { chains, useChains } from '../chains'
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
          <button className={`device-name${d.open ? ' on' : ''}`} disabled={busy || d.missing}
                  onClick={() => run(() => chains.openEditor(lane, d.id))}
                  title={d.open ? 'Its window is open: click to bring it to the front' : 'Open the plug-in\'s window. Its settings are kept when you close it'}>{d.name}</button>
          <span className="device-tools">
            <button disabled={busy} className={d.bypass ? '' : 'on'} onClick={() => run(() => chains.bypass(lane, d.id, !d.bypass))}
                    title={d.bypass ? 'Off: the export skips it. Click to turn it on' : 'On. Click to switch it off'}>{d.bypass ? '○' : '●'}</button>
            <button disabled={busy || i === 0} onClick={() => run(() => chains.move(lane, d.id, i - 1))} title="Move earlier in the chain">◀</button>
            <button disabled={busy || i === devices.length - 1} onClick={() => run(() => chains.move(lane, d.id, i + 1))} title="Move later in the chain">▶</button>
            <button disabled={busy || d.missing} title="Save its settings as a .vstpreset (in the project's presets folder)"
                    onClick={() => run(async () => { const file = await chains.savePreset(lane, d.id); onError(`Saved ${file.replace(/^.*[\\/]/, '')}.`, { kind: 'done', reveal: file }) })}>Save</button>
            <button disabled={busy || d.missing || d.open} title={d.open ? 'Close its window first' : 'Load a .vstpreset into it'}
                    onClick={() => run(async () => { const file = await browseForPreset(); if (file) await chains.loadPreset(lane, d.id, file) })}>Load</button>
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
