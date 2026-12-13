import { useEffect, useRef, useState } from 'react'
import { api, beatAtTime, type Project, type Status } from '../api'
import { live, useLive } from '../live'
import { DEFAULT_LEVELS, useEngine, type AudioEngine } from '../audio'
import { Fader } from '../Fader'
import type { View } from '../layout'
import { SHORTCUTS, withKeys, type ShortcutId } from '../shortcuts'
import { transport, useTransport } from '../transport'

export type FileAction = 'new' | 'open' | 'save' | 'saveAs' | 'settings' | 'keys' | 'newLane' | 'newMidiTrack'

const FILE_MENU: { action: FileAction; label: string; keys?: ShortcutId; needsProject?: boolean }[] = [
  { action: 'new', label: 'New project…' },
  { action: 'open', label: 'Open project…' },
  { action: 'save', label: 'Save', keys: 'save', needsProject: true },
  { action: 'saveAs', label: 'Save As…', keys: 'saveAs', needsProject: true },
  { action: 'newLane', label: 'New lane…', keys: 'newLane', needsProject: true },
  { action: 'newMidiTrack', label: 'New MIDI track', keys: 'newMidiTrack', needsProject: true },
  { action: 'settings', label: 'Settings…', keys: 'openSettings' },
  { action: 'keys', label: 'Keyboard shortcuts', keys: 'cheatSheet' },
]

/** The playhead's song time, updated about 30 times a second while playing. */
function usePosition(engine: AudioEngine): number {
  const { now } = useEngine(engine)
  const [position, setPosition] = useState(engine.position)
  const frame = useRef(0)
  useEffect(() => {
    let last = 0
    const tick = (t: number) => {
      if (t - last > 33) { setPosition(engine.position); last = t }
      frame.current = requestAnimationFrame(tick)
    }
    frame.current = requestAnimationFrame(tick)
    return () => cancelAnimationFrame(frame.current)
  }, [engine, now])
  return position
}

function clock(seconds: number): string {
  const s = Math.max(0, seconds)
  const minutes = Math.floor(s / 60)
  return `${String(minutes).padStart(2, '0')}:${(s - minutes * 60).toFixed(1).padStart(4, '0')}`
}

/** Bar.beat.sixteenth (1-based) and the tempo of the beat under the playhead, from the project's grid. */
function musical(project: Project, time: number): { position: string; bpm: number } {
  const beats = project.grid.beatTimes
  const per = project.grid.beatsPerBar
  const at = Math.max(0, beatAtTime(beats, time))
  const bar = Math.floor(at / per) + 1
  const beat = Math.floor(at % per) + 1
  const sixteenth = Math.floor((at % 1) * 4) + 1
  const i = Math.min(beats.length - 2, Math.max(0, Math.floor(at)))
  return { position: `${bar}.${beat}.${sixteenth}`, bpm: 60 / (beats[i + 1] - beats[i]) }
}

/**
 * The control bar (Live's top strip): the File menu, transport, position, tempo and meter from the
 * project's timing, loop, follow and metronome, undo and redo, Export to osu!, GPU use and master
 * volume. In the sound-sorting mode a button leads back to the arrangement.
 */
export function ControlBar({ project, ready, view, onView, onStep, onFile, onExport, engine, status }: {
  project: Project | null
  ready: boolean
  view: View
  onView: (view: View) => void
  onStep: (direction: 'undo' | 'redo') => void
  onFile: (action: FileAction) => void
  onExport: () => void
  engine: AudioEngine
  status: Status | null
}) {
  const { levels } = useEngine(engine)
  const { loop, follow, metronome } = useTransport()
  const backend = engine.backend
  const liveInfo = useLive()
  // Live (plug-ins in the audio) or browser audio: kept in Settings, switched here in one click.
  const toggleLive = async () => {
    try {
      const view = await api.settings()
      const playback = engine.backend === 'native' ? 'browser' : 'native'
      await api.setSettings({ ...view.settings, playback })
      engine.setBackend(playback)
      live.follow(playback === 'native')
    } catch { /* Settings shows why */ }
  }
  const position = usePosition(engine)
  const [menu, setMenu] = useState(false)
  const playing = engine.playing

  const play = () => {
    const action = transport.play()
    if (action) action()
    else if (engine.playing) engine.stop()
    else void engine.play(engine.position)
  }
  const info = project ? musical(project, position) : null

  return (
    <div className="topbar controlbar">
      <span className="title">HSAssist</span>
      <span className="cb-menu">
        <button className={menu ? 'on' : ''} onClick={() => setMenu(m => !m)}>File ▾</button>
        {menu && <div className="cb-menu-list" onMouseLeave={() => setMenu(false)}>
          {FILE_MENU.filter(f => !f.needsProject || (project && ready)).map(f => (
            <button key={f.action} onClick={() => { setMenu(false); onFile(f.action) }}>
              <span>{f.label}</span>{f.keys && <span className="dim mono">{SHORTCUTS.find(s => s.id === f.keys)?.keys}</span>}
            </button>))}
        </div>}
      </span>
      {project && <span className="dim project-name">{project.song.folder}</span>}
      {project && ready && <>
        <span className="cb-group">
          <button onClick={() => void engine.seek(0)} title={withKeys('Go to the start', 'goToStart')}>⏮</button>
          <button className={playing ? 'on' : ''} onClick={play} title={withKeys(playing ? 'Stop' : 'Play', 'playStop')}>{playing ? '■' : '▶'}</button>
        </span>
        <span className="cb-readout mono" title="Position: bar.beat.sixteenth, and minutes:seconds">
          {info?.position} <span className="dim">{clock(position)}</span>
        </span>
        <span className="cb-readout mono" title={project && 'Tempo and meter at the playhead, from the project\'s timing'}>
          {info && info.bpm.toFixed(2)} <span className="dim">BPM {project.grid.beatsPerBar}/4</span>
        </span>
        <span className="cb-group">
          <button className={loop ? 'on' : ''} onClick={() => transport.set(t => ({ loop: !t.loop }))} title="Loop switch: loops the brace (the strip under the sections), else the selected section. Ctrl+L loops the time selection">Loop</button>
          <button className={follow ? 'on' : ''} onClick={() => transport.set(t => ({ follow: !t.follow }))} title={withKeys('Follow the playhead', 'follow')}>Follow</button>
          <button className={metronome ? 'on' : ''} onClick={() => { transport.set(t => ({ metronome: !t.metronome })) }}
                  title={withKeys('Metronome', 'metronome')}>Click</button>
          <button className={backend === 'native' ? 'on live-on' : ''} onClick={() => void toggleLive()}
                  title={backend === 'native'
                    ? `Live: the app plays on ${liveInfo?.output.name || 'the output in Settings'}, every lane through its plug-ins (heard as you change them). Click for browser audio`
                    : 'Browser audio: the system output, plug-ins NOT heard (only in Hear and the export). Click to play live, with plug-ins, on the output in Settings'}>
            {backend === 'native' ? 'Live' : 'Live off'}</button>
        </span>
        <span className="cb-group">
          <button disabled={!project.history.undo} onClick={() => onStep('undo')}
                  title={project.history.undo ? withKeys(`Undo: ${project.history.undo}`, 'undo') : 'Nothing to undo'}>Undo</button>
          <button disabled={!project.history.redo} onClick={() => onStep('redo')}
                  title={project.history.redo ? withKeys(`Redo: ${project.history.redo}`, 'redo') : 'Nothing to redo'}>Redo</button>
        </span>
        {view === 'sounds' && <button onClick={() => { engine.stop(); onView('editor') }} title="Back to the arrangement">← Arrangement</button>}
        <button className="primary" onClick={() => { engine.stop(); onExport() }} title={withKeys('Export the hitsounds to an osu! mapset', 'exportOsu')}>Export to osu!</button>
      </>}
      <span style={{ flex: 1 }} />
      {status?.gpu && <span className="dim mono" title={`${status.gpu.name}: ${(status.gpu.usedMiB / 1024).toFixed(1)} of ${(status.gpu.totalMiB / 1024).toFixed(1)} GB`}>
        GPU {status.gpu.utilizationPercent}%</span>}
      <Fader label="Volume" value={levels.master} reset={DEFAULT_LEVELS.master}
             onChange={v => engine.setLevel('master', v)} title="Master volume for everything you hear" />
    </div>
  )
}
