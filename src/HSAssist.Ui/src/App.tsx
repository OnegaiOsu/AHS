import { useCallback, useEffect, useState } from 'react'
import { api, type Job, type Project, type SavedProject, type Status } from './api'
import { AudioEngine, useEngine } from './audio'
import { automation } from './automation'
import { chains } from './chains'
import { live } from './live'
import { midi, trackOfLane } from './midi'
import { Editor } from './Editor'
import { browseForSong, inDesktopApp, onUiZoom, pathsOf, setUiZoom, stepZoom } from './host'
import { layout, regionShortcuts, useLayout } from './layout'
import { OpenScreen } from './shell/OpenScreen'
import { Processing } from './shell/Processing'
import { StatusBar } from './shell/StatusBar'
import { ControlBar, type FileAction } from './shell/ControlBar'
import { ExportDialog, KeysDialog, SaveAsDialog, SettingsDialog } from './shell/Dialogs'
import { Regions } from './shell/Regions'
import { useShortcuts } from './shortcuts'
import { transport, useTransport } from './transport'
import { Sounds } from './Sounds'
import { Toasts, useToasts } from './toast'

/**
 * The shell: holds the open project, the job that opens one, and the audio engine, and lays out
 * the top bar, the current view and the status bar. The views live in their own files.
 */
export default function App() {
  const [status, setStatus] = useState<Status | null>(null)
  const [job, setJob] = useState<Job | null>(null)
  const [project, setProject] = useState<Project | null>(null)
  const { toasts, notify, close } = useToasts()
  const { view } = useLayout()
  const [engine] = useState(() => new AudioEngine())
  const { levels } = useEngine(engine)
  const [zoom, setZoom] = useState(1)
  const [projects, setProjects] = useState<SavedProject[]>([])
  const [historyVersion, setHistoryVersion] = useState(0)     // remounts the Sounds view after an undo
  const [dialog, setDialog] = useState<'export' | 'saveAs' | 'settings' | 'keys' | null>(null)
  const closeDialog = useCallback(() => setDialog(null), [])

  useEffect(() => onUiZoom(setZoom), [])

  // Who plays the arrangement (Settings): the browser, or the app's own output (WASAPI or ASIO).
  useEffect(() => {
    engine.setOnError(message => notify(message))
    api.settings().then(v => { engine.setBackend(v.settings.playback ?? 'browser'); live.follow(v.settings.playback === 'native') })
      .catch(() => { /* browser playback */ })
  }, [engine, notify])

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

  // Live playback: the engine gets the project ready as soon as it opens, so the first Play is instant.
  useEffect(() => { if (projectSong) engine.prepareNative() }, [engine, projectSong])

  // Automation for the open project: playback reads it, the status bar shows its budget.
  useEffect(() => {
    if (!projectSong) return
    automation.bind(engine)
    void automation.load(message => notify(message))
    chains.load().catch(e => notify((e as Error).message))
    void midi.load(message => notify(message))
  }, [engine, notify, projectSong])
  // The budget follows the hits and samples (a second after the last change).
  useEffect(() => {
    if (!project) return
    const id = window.setTimeout(() => void automation.refreshBudget(), 1000)
    return () => window.clearTimeout(id)
  }, [project])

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
    // With a MIDI track selected, undo and redo step through its clip edits.
    if (trackOfLane(layout.get().selectedLane) && (direction === 'undo' ? midi.canUndo() : midi.canRedo())) {
      if (direction === 'undo') midi.undo(); else midi.redo()
      return
    }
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

  // The control bar's Click switch drives the engine's metronome.
  const { metronome } = useTransport()
  useEffect(() => engine.setMetronome(metronome), [engine, metronome])

  const ready = project !== null && !(job !== null && !job.finished)
  const save = useCallback(async () => {
    try { await api.save(); notify('Project saved.', { kind: 'done' }) } catch (e) { notify((e as Error).message) }
  }, [notify])
  const exportOsu = useCallback(() => { engine.stop(); setDialog('export') }, [engine])

  useShortcuts({
    ...regionShortcuts,
    ...(ready ? { save: () => void save(), saveAs: () => setDialog('saveAs'), exportOsu } : {}),
    openSettings: () => setDialog('settings'),
    cheatSheet: () => setDialog(d => d === 'keys' ? null : 'keys'),
    goToStart: () => void engine.seek(0),
    metronome: () => transport.set(t => ({ metronome: !t.metronome })),
    undo: () => void step('undo'),
    redo: () => void step('redo'),
    stopAll: () => engine.stopAll(),
    ...(inDesktopApp ? {
      uiZoomIn: () => setUiZoom(stepZoom(zoom, 1)),
      uiZoomOut: () => setUiZoom(stepZoom(zoom, -1)),
      uiZoomReset: () => setUiZoom(1),
    } : {}),
  })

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
      layout.set({ view: 'editor' })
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

  const processing = job !== null && !job.finished
  const file = (action: FileAction) => {
    if (action === 'save') void save()
    else if (action === 'saveAs') setDialog('saveAs')
    else if (action === 'settings') setDialog('settings')
    else if (action === 'keys') setDialog('keys')
    else if (action === 'newLane' || action === 'newMidiTrack')
      window.dispatchEvent(new CustomEvent('hsassist:new-lane', { detail: action === 'newMidiTrack' ? 'midi' : 'sample' }))
    else {
      engine.stop()
      if (action === 'new' && inDesktopApp) { void browse(); return }
      setProject(null); setJob(null)
    }
  }
  return (
    <div className="app">
      <ControlBar project={project} ready={ready} view={view} status={status}
                  onView={v => layout.set({ view: v })} onStep={d => void step(d)}
                  onFile={file} onExport={exportOsu} engine={engine} />

      <div style={{ minHeight: 0, display: 'grid' }}>
        {project && !processing ? <Regions project={project} setProject={setProject} engine={engine} status={status} onError={notify}
                                           onTimingApplied={() => void refreshProject()}>{
          view === 'sounds'
            ? <Sounds key={historyVersion} project={project} setProject={setProject} engine={engine} onError={notify} />
            : <Editor project={project} setProject={setProject} engine={engine} onError={notify} />
        }</Regions> : processing ? (
          <Processing job={job} />
        ) : (
          <OpenScreen projects={projects} onImport={p => void importSong(p)} onBrowse={() => void browse()}
                      onDrop={files => void dropped(files)} onOpen={p => void start(() => api.openProject(p.folder))} />
        )}
      </div>

      <StatusBar status={status} zoom={zoom} onExport={exportOsu} />
      {dialog === 'export' && ready && <ExportDialog onClose={closeDialog} onError={notify} />}
      {dialog === 'saveAs' && project && <SaveAsDialog current={project.song.folder} onClose={closeDialog}
        onSave={async name => { const next = await api.saveAs(name); setDialog(null); setJob(next); setProject(null) }} />}
      {dialog === 'settings' && <SettingsDialog onClose={closeDialog} onError={notify} onSaved={s => { engine.setBackend(s.playback); live.follow(s.playback === 'native') }} />}
      {dialog === 'keys' && <KeysDialog onClose={closeDialog} />}
      <Toasts toasts={toasts} close={close} />
    </div>
  )
}
