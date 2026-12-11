import { useRef, type ReactNode } from 'react'
import { fileName, type Project } from '../api'
import { layout, useLayout } from '../layout'
import { withKeys } from '../shortcuts'
import './shell.css'

/** A bar between two regions that resizes the one it belongs to. */
function Splitter({ axis, size, min, max, invert, onSize }: {
  axis: 'x' | 'y'; size: number; min: number; max: number; invert?: boolean; onSize: (size: number) => void
}) {
  const start = useRef<{ at: number; size: number } | null>(null)
  return (
    <div className={`splitter splitter-${axis}`}
         onPointerDown={e => { (e.target as HTMLElement).setPointerCapture(e.pointerId); start.current = { at: axis === 'x' ? e.clientX : e.clientY, size } }}
         onPointerMove={e => {
           if (!start.current) return
           const delta = (axis === 'x' ? e.clientX : e.clientY) - start.current.at
           onSize(Math.round(Math.min(max, Math.max(min, start.current.size + (invert ? -delta : delta)))))
         }}
         onPointerUp={() => { start.current = null }} />
  )
}

const CATEGORIES = [
  { name: 'Samples', text: 'Your sample folders: search, preview, drag onto a clip.' },
  { name: 'Plug-ins', text: 'Scanned VST3 plug-ins.' },
  { name: 'Devices', text: 'Built-in Utility and Limiter.' },
  { name: 'Project', text: 'The song, its stems and its sound groups.' },
  { name: 'Places', text: 'The osu! Songs folder and extra sample folders.' },
]

/** The browser region (left). Its categories fill in with the browser step; until then they are listed. */
function Browser() {
  return (
    <div className="region browser">
      <div className="region-title">Browser</div>
      {CATEGORIES.map(c => (
        <div key={c.name} className="browser-category">
          <b>{c.name}</b>
          <div className="dim">{c.text}</div>
        </div>
      ))}
    </div>
  )
}

/** The detail region (bottom): the selected lane's clip or its device chain. */
function Detail({ project }: { project: Project }) {
  const { detailView, selectedLane } = useLayout()
  const lane = project.instruments.find(i => i.id === selectedLane) ?? project.instruments[0]
  const samples = lane ? project.laneSamples[lane.id]?.files ?? [] : []
  return (
    <div className="region detail">
      <div className="region-title">
        <button className={detailView === 'clip' ? 'on' : ''} onClick={() => layout.set({ detailView: 'clip' })}
                title={withKeys('Clip view', 'showClipView')}>Clip</button>
        <button className={detailView === 'device' ? 'on' : ''} onClick={() => layout.set({ detailView: 'device' })}
                title={withKeys('Device view', 'showDeviceView')}>Device</button>
        <select value={lane?.id ?? ''} onChange={e => layout.set({ selectedLane: e.target.value })}>
          {project.instruments.map(i => <option key={i.id} value={i.id}>{i.name ?? i.id}</option>)}
        </select>
      </div>
      {!lane ? <p className="dim">No lanes yet.</p>
        : detailView === 'clip'
          ? <div className="detail-body">
              <div><span className="dim">Lane</span> {lane.name ?? lane.id} <span className="dim">({lane.type})</span></div>
              <div><span className="dim">Sample</span> {samples.map(fileName).join(', ') || 'none'}
                {project.laneSamples[lane.id]?.auto && <span className="dim"> (closest one-shot)</span>}</div>
              <div><span className="dim">Hits</span> {project.hits.filter(h => h.sampleLane === lane.id && !h.silent).length}</div>
            </div>
          : <div className="detail-body chain">
              <span className="device">Pitch</span><span className="dim">→</span>
              <span className="device empty">no devices</span><span className="dim">→</span>
              <span className="device">Pan</span>
            </div>}
    </div>
  )
}

/**
 * The arrangement window's regions: browser on the left, the arrangement in the middle, the
 * detail view along the bottom, each resizable by its splitter and shown or hidden from the keys.
 */
export function Regions({ project, children }: { project: Project; children: ReactNode }) {
  const { regions, sizes } = useLayout()
  return (
    <div className="regions" style={{ gridTemplateColumns: regions.browser ? `${sizes.browser}px 5px minmax(0, 1fr)` : 'minmax(0, 1fr)' }}>
      {regions.browser && <>
        <Browser />
        <Splitter axis="x" size={sizes.browser} min={160} max={520}
                  onSize={browser => layout.set(l => ({ sizes: { ...l.sizes, browser } }))} />
      </>}
      <div className="center"
           style={{ gridTemplateRows: regions.detail ? `minmax(0, 1fr) 5px ${sizes.detail}px` : 'minmax(0, 1fr)' }}>
        <div className="arrangement">{children}</div>
        {regions.detail && <>
          <Splitter axis="y" size={sizes.detail} min={100} max={Math.max(160, window.innerHeight - 260)} invert
                    onSize={detail => layout.set(l => ({ sizes: { ...l.sizes, detail } }))} />
          <Detail project={project} />
        </>}
      </div>
    </div>
  )
}
