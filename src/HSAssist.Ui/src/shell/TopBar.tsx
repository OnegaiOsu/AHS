import type { Project } from '../api'
import { DEFAULT_LEVELS, useEngine, type AudioEngine } from '../audio'
import { Fader } from '../Fader'
import type { View } from '../layout'
import { withKeys } from '../shortcuts'

const VIEWS: { view: View; label: string; title?: string; stops?: boolean }[] = [
  { view: 'editor', label: 'Editor' },
  { view: 'sounds', label: 'Sounds', stops: true },
  { view: 'timing', label: 'Timing', title: 'The song\'s timing: lifted from its osu! mapset, or the detected beats, and editable' },
  { view: 'automation', label: 'Automation', title: 'Volume, pan and pitch per lane' },
  { view: 'osu', label: 'osu! export', title: 'Export the hitsounds to an osu! mapset', stops: true },
]

/** The top bar: project name, the views, undo and redo, master volume and the way back to Projects. */
export function TopBar({ project, ready, view, onView, onStep, onProjects, engine }: {
  project: Project | null
  /** A project is open and not being processed. */
  ready: boolean
  view: View
  onView: (view: View) => void
  onStep: (direction: 'undo' | 'redo') => void
  onProjects: () => void
  engine: AudioEngine
}) {
  const { levels } = useEngine(engine)
  return (
    <div className="topbar">
      <span className="title">HSAssist</span>
      {project && <span className="dim">{project.song.folder}</span>}
      {project && ready && VIEWS.map(v => (
        <button key={v.view} className={view === v.view ? 'on' : ''} title={v.title}
                onClick={() => { if (v.stops) engine.stop(); onView(v.view) }}>{v.label}</button>
      ))}
      {project && ready && <>
        <button disabled={!project.history.undo} onClick={() => onStep('undo')}
                title={project.history.undo ? withKeys(`Undo: ${project.history.undo}`, 'undo') : 'Nothing to undo'}>Undo</button>
        <button disabled={!project.history.redo} onClick={() => onStep('redo')}
                title={project.history.redo ? withKeys(`Redo: ${project.history.redo}`, 'redo') : 'Nothing to redo'}>Redo</button>
        <span className="dim" title="Every change is saved with the song's project as you make it">Saved</span>
      </>}
      <span style={{ flex: 1 }} />
      <Fader label="Volume" value={levels.master} reset={DEFAULT_LEVELS.master}
             onChange={v => engine.setLevel('master', v)} title="Master volume for everything you hear" />
      {project && <button onClick={() => { engine.stop(); onProjects() }}>Projects</button>}
    </div>
  )
}
