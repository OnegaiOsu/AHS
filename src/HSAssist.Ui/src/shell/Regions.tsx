import { useRef, type ReactNode } from 'react'
import { fileName, type Project, type Status } from '../api'
import type { AudioEngine } from '../audio'
import type { Notify } from '../toast'
import { Browser } from './Browser'
import { layout, useLayout } from '../layout'
import { withKeys } from '../shortcuts'
import { slots } from '../slots'
import { Timing } from '../Timing'
import { DeviceChain } from './DeviceChain'
import { laneOf, useMidi } from '../midi'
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

/** The detail region (bottom): the selected lane's clip or its device chain, or the song's timing. */
function Detail({ project, engine, onError, onTimingApplied }: { project: Project; engine: AudioEngine; onError: Notify; onTimingApplied: () => void }) {
  const { detailView, selectedLane } = useLayout()
  const midiTrack = useMidi().find(t => laneOf(t) === selectedLane)
  const lane = project.instruments.find(i => i.id === selectedLane) ?? project.instruments[0]
  const samples = lane ? project.laneSamples[lane.id]?.files ?? [] : []
  const tracks = useMidi()
  return (
    <div className="region detail">
      <div className="region-title">
        <button className={detailView === 'clip' ? 'on' : ''} onClick={() => layout.set({ detailView: 'clip' })}
                title={withKeys('Clip view', 'showClipView')}>Clip</button>
        <button className={detailView === 'device' ? 'on' : ''} onClick={() => layout.set({ detailView: 'device' })}
                title={withKeys('Device view', 'showDeviceView')}>Device</button>
        <button className={detailView === 'timing' ? 'on' : ''} onClick={() => layout.set(l => ({ detailView: 'timing', sizes: { ...l.sizes, detail: Math.max(l.sizes.detail, 360) } }))}
                title="The song's timing: red lines, offset, and where it came from">Timing</button>
        {detailView !== 'timing' && <select value={midiTrack ? laneOf(midiTrack) : lane?.id ?? ''} onChange={e => layout.set({ selectedLane: e.target.value })}>
          {project.instruments.map(i => <option key={i.id} value={i.id}>{i.name ?? i.id}</option>)}
          {tracks.map(t => <option key={t.id} value={laneOf(t)}>{t.name} (MIDI)</option>)}
        </select>}
      </div>
      {detailView === 'timing' ? <div className="timing-slot"><Timing engine={engine} onError={onError} onApplied={onTimingApplied} /></div>
        : midiTrack && detailView === 'device'
          ? <DeviceChain lane={laneOf(midiTrack)} laneLabel={midiTrack.name} onError={onError} position={() => engine.position} />
        : midiTrack ? <div className="clip-slot" ref={slots.setClip} />
        : !lane ? <p className="dim">No lanes yet.</p>
        : detailView === 'clip'
          ? <div className="clip-slot" ref={slots.setClip}>
              {/* The arrangement draws the clip view here; this shows only while it has not. */}
              <div className="detail-body">
                <div><span className="dim">Lane</span> {lane.name ?? lane.id} <span className="dim">({lane.type})</span></div>
                <div><span className="dim">Sample</span> {samples.map(fileName).join(', ') || 'none'}</div>
              </div>
            </div>
          : <DeviceChain lane={lane.id} laneLabel={lane.name ?? lane.id} onError={onError} position={() => engine.position} />}
    </div>
  )
}

/**
 * The arrangement window's regions: browser on the left, the arrangement in the middle, the
 * detail view along the bottom, each resizable by its splitter and shown or hidden from the keys.
 */
export function Regions({ project, setProject, engine, status, onError, onTimingApplied, children }: {
  project: Project; setProject: (p: Project) => void; engine: AudioEngine; status: Status | null; onError: Notify
  onTimingApplied: () => void; children: ReactNode
}) {
  const { regions, sizes } = useLayout()
  return (
    <div className="regions" style={{ gridTemplateColumns: regions.browser ? `${sizes.browser}px 5px minmax(0, 1fr)` : 'minmax(0, 1fr)' }}>
      {regions.browser && <>
        <Browser project={project} setProject={setProject} engine={engine} status={status} onError={onError} />
        <Splitter axis="x" size={sizes.browser} min={160} max={520}
                  onSize={browser => layout.set(l => ({ sizes: { ...l.sizes, browser } }))} />
      </>}
      <div className="center"
           style={{ gridTemplateRows: regions.detail ? `minmax(0, 1fr) 5px ${sizes.detail}px` : 'minmax(0, 1fr)' }}>
        <div className="arrangement">{children}</div>
        {regions.detail && <>
          <Splitter axis="y" size={sizes.detail} min={100} max={Math.max(160, window.innerHeight - 260)} invert
                    onSize={detail => layout.set(l => ({ sizes: { ...l.sizes, detail } }))} />
          <Detail project={project} engine={engine} onError={onError} onTimingApplied={onTimingApplied} />
        </>}
      </div>
    </div>
  )
}
