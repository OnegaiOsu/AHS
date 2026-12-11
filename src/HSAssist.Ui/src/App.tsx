import { useCallback, useEffect, useState } from 'react'
import { api, fileName, type Job, type Project, type SavedProject, type Status } from './api'
import { AudioEngine, DEFAULT_LEVELS, useEngine } from './audio'
import { Editor } from './Editor'
import { Fader } from './Fader'
import { browseForSong, inDesktopApp, onUiZoom, pathsOf, setUiZoom, stepZoom } from './host'
import { Toasts, useToasts } from './toast'
import { Sounds } from './Sounds'
import { Hitsounds } from './Hitsounds'
import { Timing } from './Timing'
import { Automation } from './Automation'


export default function App() {
  const [status, setStatus] = useState<Status | null>(null)
  const [job, setJob] = useState<Job | null>(null)
  const [project, setProject] = useState<Project | null>(null)
  const { toasts, notify, close } = useToasts()
  const [dragging, setDragging] = useState(false)
  const [path, setPath] = useState('')
  const [tab, setTab] = useState<'editor' | 'sounds' | 'timing' | 'automation' | 'osu'>('editor')
  const [engine] = useState(() => new AudioEngine())
  const { levels } = useEngine(engine)
  const [zoom, setZoom] = useState(1)
  const [projects, setProjects] = useState<SavedProject[]>([])
  const [historyVersion, setHistoryVersion] = useState(0)     // remounts the Sounds view after an undo

  useEffect(() => onUiZoom(setZoom), [])

  // No browser menu ("Save image as", "Back", ...) on the app: right-click is the app's own (it removes a
  // hit on a lane). Text fields and selected text keep it, for copy and paste.
  useEffect(() => {
    const onMenu = (e: MouseEvent) => {
      const target = e.target as HTMLElement
      const editable = target.closest('input, textarea, [contenteditable="true"]') !== null
      if (!editable && !window.getSelection()?.toString()) e.preventDefault()
    }
    document.addEventListener('contextmenu', onMenu)
    return () => document.removeEventListener('contextmenu', onMenu)
  }, [])

  // Saved projects for the open screen.
  useEffect(() => {
    if (project) return
    api.projects().then(setProjects).catch(() => setProjects([]))
  }, [project])

  // A project's song, drum and lane levels come with it, and are saved with it as they change.
  const projectSong = project?.song.path
  useEffect(() => {
    if (!projectSong) return
    api.project().then(p => { if (p.levels) engine.applyProjectLevels(p.levels) }).catch(() => { /* keep current levels */ })
  }, [engine, projectSong])
  useEffect(() => {
    if (!projectSong) return
    const id = window.setTimeout(() => void api.setLevels(engine.projectLevels()).catch(() => { /* saved next time */ }), 600)
    return () => window.clearTimeout(id)
  }, [engine, levels, projectSong])

  // After the timing changes the grid and the snapped hits are new.
  const refreshProject = useCallback(async () => {
    try {
      const next = await api.project()
      setProject(next)
      engine.setProject(next)
      await engine.refresh()
    } catch (e) {
      notify((e as Error).message)
    }
  }, [engine, notify])

  const step = useCallback(async (direction: 'undo' | 'redo') => {
    if (!project || (direction === 'undo' ? !project.history.undo : !project.history.redo)) return
    try {
      const next = await (direction === 'undo' ? api.undo() : api.redo())
      setProject(next)
      engine.setProject(next)
      await engine.refresh()
      setHistoryVersion(v => v + 1)
    } catch (e) {
      notify((e as Error).message)
    }
  }, [engine, notify, project])

  // Ctrl+Z undoes and Ctrl+Y (or Ctrl+Shift+Z) redoes, except while typing in a field.
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (!e.ctrlKey || (e.target as HTMLElement).tagName === 'INPUT') return
      const key = e.key.toLowerCase()
      if (key === 'z' && !e.shiftKey) { e.preventDefault(); void step('undo') }
      if (key === 'y' || (key === 'z' && e.shiftKey)) { e.preventDefault(); void step('redo') }
    }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [step])

  // Escape stops every sound; Ctrl+= / Ctrl+- / Ctrl+0 change the UI size in the desktop app.
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape' && !document.querySelector('.picker')) engine.stopAll()
      if (!inDesktopApp || !e.ctrlKey) return
      if (e.key === '=' || e.key === '+') { e.preventDefault(); setUiZoom(stepZoom(zoom, 1)) }
      if (e.key === '-') { e.preventDefault(); setUiZoom(stepZoom(zoom, -1)) }
      if (e.key === '0') { e.preventDefault(); setUiZoom(1) }
    }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [engine, zoom])

  // GPU and library status, refreshed every 2 s for the status bar.
  useEffect(() => {
    const poll = () => api.status().then(setStatus).catch(() => setStatus(null))
    poll()
    const id = window.setInterval(poll, 2000)
    return () => window.clearInterval(id)
  }, [])

  // Reopen the song that is already loaded on the server (after a page reload).
  useEffect(() => { api.project().then(setProject).catch(() => { /* nothing open */ }) }, [])

  // While a song is being processed, poll its progress.
  useEffect(() => {
    if (!job || job.finished) return
    const id = window.setInterval(async () => {
      const next = await api.job()
      if (!next) return
      setJob(next)
      if (next.finished) {
        window.clearInterval(id)
        if (next.error) notify(next.error)
        else {
          engine.clearSongCache()
          setProject(await api.project())
        }
      }
    }, 400)
    return () => window.clearInterval(id)
  }, [engine, job, notify])

  // Importing makes a new project (the song is copied into the app's own folder); a saved project reopens.
  const start = useCallback(async (begin: () => Promise<Job>) => {
    try {
      setJob(await begin())
      setProject(null)
      setTab('editor')
    } catch (e) {
      notify((e as Error).message)
    }
  }, [notify])
  const importSong = (songPath: string) => start(() => api.newProject(songPath.replace(/^"|"$/g, '')))
  const browse = async () => {
    if (inDesktopApp) { const chosen = await browseForSong(); if (chosen) void importSong(chosen); return }
    document.getElementById('browse-file')?.click()
  }
  // A dropped song: its path in the desktop app (so its folder's hitsounds stay findable), else its bytes.
  const dropped = async (files: FileList) => {
    const file = files[0]
    if (!file) return
    const paths = await pathsOf(files)
    if (paths?.[0]) void importSong(paths[0])
    else void start(() => api.uploadProject(file))
  }

  const processing = job && !job.finished
  return (
    <div className="app">
      <div className="topbar">
        <span className="title">HSAssist</span>
        {project && <span className="dim">{project.song.folder}</span>}
        {project && !processing && <>
          <button className={tab === 'editor' ? 'on' : ''} onClick={() => setTab('editor')}>Editor</button>
          <button className={tab === 'sounds' ? 'on' : ''} onClick={() => { engine.stop(); setTab('sounds') }}>Sounds</button>
          <button className={tab === 'timing' ? 'on' : ''} onClick={() => setTab('timing')}
                  title="The song's timing: lifted from its osu! mapset, or the detected beats, and editable">Timing</button>
          <button className={tab === 'automation' ? 'on' : ''} onClick={() => setTab('automation')}
                  title="Volume, pan and pitch per lane">Automation</button>
          <button className={tab === 'osu' ? 'on' : ''} onClick={() => { engine.stop(); setTab('osu') }}
                  title="Export the hitsounds to an osu! mapset">osu! export</button>
        </>}
        {project && !processing && <>
          <button disabled={!project.history.undo} onClick={() => void step('undo')}
                  title={project.history.undo ? `Undo: ${project.history.undo} (Ctrl+Z)` : 'Nothing to undo'}>Undo</button>
          <button disabled={!project.history.redo} onClick={() => void step('redo')}
                  title={project.history.redo ? `Redo: ${project.history.redo} (Ctrl+Y)` : 'Nothing to redo'}>Redo</button>
          <span className="dim" title="Every change is saved with the song's project as you make it">Saved</span>
        </>}
        <span style={{ flex: 1 }} />
        <Fader label="Volume" value={levels.master} reset={DEFAULT_LEVELS.master}
               onChange={v => engine.setLevel('master', v)} title="Master volume for everything you hear" />
        {project && <button onClick={() => { engine.stop(); setProject(null); setJob(null) }}>Projects</button>}
      </div>

      <div style={{ minHeight: 0, display: 'grid' }}>
        {project && !processing ? (
          tab === 'osu'
            ? <Hitsounds onError={notify} />
            : tab === 'automation'
            ? <Automation project={project} engine={engine} onError={notify} />
            : tab === 'timing'
            ? <Timing engine={engine} onError={notify} onApplied={() => void refreshProject()} />
            : tab === 'sounds'
            ? <Sounds key={historyVersion} project={project} setProject={setProject} engine={engine} onError={notify} />
            : <Editor project={project} setProject={setProject} engine={engine} onError={notify} />
        ) : processing ? (
          <Processing job={job} />
        ) : (
          <div className={`open ${dragging ? 'drag' : ''}`}
               onDragOver={e => { e.preventDefault(); setDragging(true) }}
               onDragLeave={() => setDragging(false)}
               onDrop={e => { e.preventDefault(); setDragging(false); void dropped(e.dataTransfer.files) }}>
            <h2>New project</h2>
            <p className="dim">Paste the full path of a FLAC, MP3, WAV or OGG file. HSAssist copies it into its own project folder;
              your file stays where it is. The first time a song is used its drums are separated (about 1.5 minutes);
              another project of the same song reuses that work.</p>
            <div className="row">
              <input type="text" value={path} placeholder="D:\Music\song.flac" onChange={e => setPath(e.target.value)}
                     onKeyDown={e => e.key === 'Enter' && path && void importSong(path)} />
              <button className="primary" disabled={!path} onClick={() => void importSong(path)}>Import</button>
              <button onClick={() => void browse()}>Browse…</button>
              <input id="browse-file" type="file" accept=".flac,.mp3,.wav,.ogg,.m4a,.aac,audio/*" hidden
                     onChange={e => { if (e.target.files) void dropped(e.target.files); e.target.value = '' }} />
            </div>
            <div className="drop-zone">Or drop a FLAC, MP3, WAV or OGG file here</div>
            {projects.length > 0 && <>
              <h3>Projects</h3>
              {projects.map(p => (
                <button key={p.folder} className="project" onClick={() => void start(() => api.openProject(p.folder))} title={p.source ?? p.song}>
                  <b>{p.name}</b>
                  <span className="dim"> · {p.instruments ? `${p.instruments.length} instrument${p.instruments.length === 1 ? '' : 's'}` : 'all lanes'}
                    {' '}· saved {new Date(p.saved).toLocaleString()}</span>
                </button>
              ))}
            </>}
          </div>
        )}
      </div>

      <div className="statusbar">
        {status?.gpu
          ? <span>{status.gpu.name}, {(status.gpu.usedMiB / 1024).toFixed(1)} / {(status.gpu.totalMiB / 1024).toFixed(1)} GB, {status.gpu.utilizationPercent}% busy</span>
          : <span>GPU not detected</span>}
        {status && <span>Samples: {status.library.samples.toLocaleString()} in {status.library.roots.join(', ') || 'no library folder'}</span>}
        {inDesktopApp && <span className="ui-size" title="UI size (Ctrl + and Ctrl −, Ctrl 0 resets)">
          UI size
          <button onClick={() => setUiZoom(stepZoom(zoom, -1))}>−</button>
          <button onClick={() => setUiZoom(1)} className="mono">{Math.round(zoom * 100)}%</button>
          <button onClick={() => setUiZoom(stepZoom(zoom, 1))}>+</button>
        </span>}
      </div>
      <Toasts toasts={toasts} close={close} />
    </div>
  )
}

const STAGES = ['Decode audio', 'Beat grid', 'Drum stem', 'Kit split', 'Transcription', 'Sample refinement', 'Grid check and snapping']

function Processing({ job }: { job: Job }) {
  return (
    <div className="stages">
      <h2>Processing {fileName(job.audioPath)}</h2>
      <div className="dim">{job.seconds.toFixed(0)} s elapsed</div>
      {STAGES.filter(name => name !== 'Decode audio').map(name => {
        const stage = job.stages.find(s => s.name === name)
        return (
          <div key={name} className={`stage ${stage ? '' : 'waiting'}`}>
            <span>{name}{stage?.detail && <span className="dim"> · {stage.detail}</span>}</span>
            <div className="bar"><div style={{ width: `${Math.round((stage?.fraction ?? 0) * 100)}%` }} /></div>
            <span className="mono dim">{stage ? `${stage.seconds.toFixed(1)} s` : 'waiting'}</span>
          </div>
        )
      })}
    </div>
  )
}
