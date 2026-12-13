import { useEffect, useState } from 'react'
import type { Status } from '../api'
import { useAutomation } from '../automation'
import { useLive } from '../live'
import { inDesktopApp, setUiZoom, stepZoom } from '../host'

/**
 * The info view (as in Live): the tooltip of whatever is under the pointer, shown at once in the
 * status bar, so a control's description can be read without waiting for the tooltip.
 */
function useHoverInfo(): string {
  const [info, setInfo] = useState('')
  useEffect(() => {
    const over = (e: MouseEvent) => {
      const el = (e.target as HTMLElement | null)?.closest?.('[title]') as HTMLElement | null
      setInfo(el && !el.closest('.statusbar') ? (el.getAttribute('title') ?? '').split('\n')[0] : '')
    }
    document.addEventListener('mouseover', over)
    return () => document.removeEventListener('mouseover', over)
  }, [])
  return info
}

/** The bottom edge: the info view, GPU use, sample library size, and the UI size in the desktop app. */
export function StatusBar({ status, zoom, onExport }: { status: Status | null; zoom: number; onExport: () => void }) {
  const budget = useAutomation()?.budget
  const info = useHoverInfo()
  const liveInfo = useLive()
  return (
    <div className="statusbar">
      <span className="info-view" title="What the control under the pointer does">{info}</span>
      {budget && <span className={`linkish${budget.warnings.length > 0 ? ' warn-text' : ''}`} onClick={onExport}
                       title={['What the osu! export needs, counted as it counts them. Click to open the export.', ...budget.warnings].join('\n')}>
        Export: {budget.indices} custom indices, {budget.sampleFiles} hitsound files, {budget.moments} moments
        {budget.warnings.length > 0 && ` · ${budget.warnings.length} warning${budget.warnings.length === 1 ? '' : 's'}`}</span>}
      {liveInfo && <span className={liveInfo.cpuPeak > 80 ? 'warn-text' : ''}
            title={`Live playback on ${liveInfo.output.name} at ${liveInfo.output.rate} Hz: the audio callback's share of its time (peak since start ${liveInfo.cpuPeak}%), output latency ${liveInfo.output.latencyMs.toFixed(1)} ms, plug-in latency ${liveInfo.pluginLatencyMs.toFixed(1)} ms (compensated)${liveInfo.error ? `\n${liveInfo.error}` : ''}`}>
        Live CPU {Math.round(liveInfo.cpu)}% · {liveInfo.output.name.split(':')[0]} {(liveInfo.output.latencyMs + liveInfo.pluginLatencyMs).toFixed(0)} ms{liveInfo.error ? ' · !' : ''}</span>}
      {status?.gpu
        ? <span>{status.gpu.name}, {(status.gpu.usedMiB / 1024).toFixed(1)} / {(status.gpu.totalMiB / 1024).toFixed(1)} GB</span>
        : <span>GPU not detected</span>}
      {status && <span>Samples: {status.library.samples.toLocaleString()} in {status.library.roots.join(', ') || 'no library folder'}</span>}
      {inDesktopApp && <span className="ui-size" title="UI size (Ctrl + and Ctrl −, Ctrl 0 resets)">
        UI size
        <button onClick={() => setUiZoom(stepZoom(zoom, -1))}>−</button>
        <button onClick={() => setUiZoom(1)} className="mono">{Math.round(zoom * 100)}%</button>
        <button onClick={() => setUiZoom(stepZoom(zoom, 1))}>+</button>
      </span>}
    </div>
  )
}
