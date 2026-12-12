import { Fragment, useState } from 'react'
import { chains, useChains } from '../chains'
import type { Notify } from '../toast'

/**
 * The selected lane's devices (the device view's first form; V6 makes it the full device view):
 * pitch, the lane's plug-ins in order, then pan, as the export renders them. Each plug-in can be
 * switched off, moved or removed. Plug-ins are added from the browser's Plug-ins list.
 */
export function DeviceChain({ lane, laneLabel, onError }: { lane: string; laneLabel: string; onError: Notify }) {
  const devices = useChains().lanes?.[lane] ?? []
  const [busy, setBusy] = useState(false)
  const run = (work: () => Promise<void>) => { setBusy(true); work().catch(e => onError((e as Error).message)).finally(() => setBusy(false)) }
  return (
    <div className="detail-body chain">
      <span className="device fixed" title="The sample box and pitch (clip view and automation)">Sample · Pitch</span>
      {devices.map((d, i) => <Fragment key={d.id}>
        <span className="dim">→</span>
        <span className={`device plugin${d.bypass ? ' off' : ''}`} title={`${d.name}${d.vendor ? ` by ${d.vendor}` : ''}\n${d.path}\nState: ${d.stateBytes} bytes`}>
          <span className="device-name">{d.name}</span>
          <span className="device-tools">
            <button disabled={busy} className={d.bypass ? '' : 'on'} onClick={() => run(() => chains.bypass(lane, d.id, !d.bypass))}
                    title={d.bypass ? 'Off: the export skips it. Click to turn it on' : 'On. Click to switch it off'}>{d.bypass ? '○' : '●'}</button>
            <button disabled={busy || i === 0} onClick={() => run(() => chains.move(lane, d.id, i - 1))} title="Move earlier in the chain">◀</button>
            <button disabled={busy || i === devices.length - 1} onClick={() => run(() => chains.move(lane, d.id, i + 1))} title="Move later in the chain">▶</button>
            <button disabled={busy} onClick={() => run(() => chains.remove(lane, d.id))} title="Remove it from the chain">✕</button>
          </span>
        </span>
      </Fragment>)}
      {devices.length === 0 && <><span className="dim">→</span>
        <span className="device empty" title="Add plug-ins from the browser's Plug-ins list">No plug-ins on {laneLabel}: add one from Plug-ins</span></>}
      <span className="dim">→</span>
      <span className="device fixed" title="Pan automation, baked into the sample last">Pan</span>
    </div>
  )
}
