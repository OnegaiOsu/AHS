import { useEffect, useMemo, useState } from 'react'
import { api, fileName, type Project, type Sample, type Status } from '../api'
import { useEngine, type AudioEngine } from '../audio'
import { layout, useLayout } from '../layout'
import { osuApi } from '../osuApi'
import { useShortcuts, withKeys } from '../shortcuts'
import type { Notify } from '../toast'
import { PluginList } from './PluginList'
import { laneOf, useMidi } from '../midi'
import { DEVICE_DRAG } from './DeviceChain'
import { chains, NATIVE_DEVICES } from '../chains'

/** The drag type a sample carries from the browser onto a lane. */
export const SAMPLE_DRAG = 'application/x-hsassist-sample'

type Category = 'samples' | 'plugins' | 'devices' | 'project' | 'places'
const CATEGORIES: { id: Category; label: string }[] = [
  { id: 'samples', label: 'Samples' }, { id: 'plugins', label: 'Plug-ins' }, { id: 'devices', label: 'Devices' },
  { id: 'project', label: 'Project' }, { id: 'places', label: 'Places' },
]

/**
 * The browser (Live's left column). Samples: search your library, click to hear, Q (or drag onto
 * a lane) to make it the selected lane's sample, which plays at once. Project: the song, its stems
 * and its sound groups. Places: the sample folders and the osu! Songs folder; a sample folder
 * narrows the search to it. Plug-ins and Devices fill in with the plug-in steps.
 */
export function Browser({ project, setProject, engine, status, onError }: {
  project: Project; setProject: (p: Project) => void; engine: AudioEngine; status: Status | null; onError: Notify
}) {
  useEngine(engine)
  const { selectedLane } = useLayout()
  const [category, setCategory] = useState<Category>('samples')
  const [query, setQuery] = useState('')
  const [place, setPlace] = useState<string | null>(null)
  const [results, setResults] = useState<Sample[]>([])
  const [active, setActive] = useState<string | null>(null)
  const [songsFolder, setSongsFolder] = useState<string | null>(null)

  useEffect(() => {
    const id = window.setTimeout(() => { api.library(query).then(setResults).catch(() => setResults([])) }, 200)
    return () => window.clearTimeout(id)
  }, [query])
  useEffect(() => { osuApi.view().then(v => setSongsFolder(v.songsFolder)).catch(() => setSongsFolder(null)) }, [project.song.path])

  const shown = useMemo(() => (place ? results.filter(r => r.path.toLowerCase().startsWith(place.toLowerCase())) : results).slice(0, 300),
    [place, results])
  const lane = project.instruments.find(i => i.id === selectedLane) ?? project.instruments[0]
  // A selected MIDI track takes plug-ins (its instrument) like a lane.
  const midiTrack = useMidi().find(t => laneOf(t) === selectedLane)
  const laneId = midiTrack ? laneOf(midiTrack) : lane?.id ?? null
  const laneLabel = midiTrack ? midiTrack.name : lane ? (lane.name ?? lane.id) : 'a lane'
  const addNative = async (laneId: string, path: string, name: string) => {
    try {
      await chains.add(laneId, path, '')
      onError(`${name} added to ${laneLabel}.`, { kind: 'done' })
      layout.set(l => ({ regions: { ...l.regions, detail: true }, detailView: 'device' }))
    } catch (e) { onError((e as Error).message) }
  }

  // Q / drop: the sample becomes the lane's sample for the whole song, and plays.
  const assign = async (laneId: string, path: string) => {
    try {
      const groups = project.soundLanes[laneId]?.length ?? 0
      const next = groups > 0 ? (await api.setLaneGroupSample(laneId, path)).project : await api.setLaneSamples(laneId, [path])
      setProject(next)
      engine.setProject(next)
      await engine.refresh()
      void engine.preview(path, false)
    } catch (e) {
      onError((e as Error).message)
    }
  }
  useShortcuts({ hotSwap: () => { if (active && lane) void assign(lane.id, active) } })

  return (
    <div className="region browser">
      <div className="browser-tabs">
        {CATEGORIES.map(c => <button key={c.id} className={category === c.id ? 'on' : ''} onClick={() => setCategory(c.id)}>{c.label}</button>)}
      </div>

      {category === 'samples' && <>
        <div className="browser-search">
          <input type="search" value={query} placeholder="Search samples (kick, snare 808, …)" onChange={e => setQuery(e.target.value)} />
          {place && <button onClick={() => setPlace(null)} title={place}>In {fileName(place)} ×</button>}
        </div>
        <div className="dim browser-hint">
          {lane ? <>{withKeys(`Click to hear; drag onto a lane, or press Q, to use it on ${lane.name ?? lane.id}`, 'hotSwap')}</> : 'Add a lane to use samples'}
        </div>
        <ul className="browser-list">
          {shown.map(s => (
            <li key={s.path} className={active === s.path ? 'active' : ''} draggable
                onDragStart={e => { e.dataTransfer.setData(SAMPLE_DRAG, s.path); e.dataTransfer.effectAllowed = 'copy' }}
                onClick={() => { setActive(s.path); void engine.preview(s.path, false) }} title={s.path}>
              <span>{s.name}</span>
              <span className="dim" title={s.tags.join(', ')}>{fileName(s.folder)}</span>
            </li>
          ))}
          {shown.length === 0 && <li className="dim">No samples match.</li>}
        </ul>
      </>}

      {category === 'plugins' && <PluginList lane={laneId} laneLabel={laneLabel} onError={onError} />}
      {category === 'devices' && <ul className="browser-list">
        <li className="browser-heading">Built-in</li>
        {NATIVE_DEVICES.map(d => (
          <li key={d.path} className="plugin-row" title={`${d.description}\nDouble-click or + to add it to ${laneLabel}, or drag it onto the device view`}
              draggable onDragStart={e => e.dataTransfer.setData(DEVICE_DRAG, JSON.stringify({ path: d.path, classId: '', name: d.name }))}
              onDoubleClick={() => laneId && void addNative(laneId, d.path, d.name)}>
            <span>{d.name}</span>
            <button className="plugin-add" disabled={!laneId} onClick={() => laneId && void addNative(laneId, d.path, d.name)} title={`Add to ${laneLabel}'s chain`}>+</button>
          </li>))}
      </ul>}

      {category === 'project' && <ul className="browser-list">
        <li className="browser-heading">Song</li>
        <li title={project.song.path}>{fileName(project.song.path)}</li>
        <li className="browser-heading">Stems</li>
        {engine.stemChannels.map(stem => {
          const channel = engine.channel(stem)
          return (
            <li key={stem} onClick={() => void engine.setChannel(stem, { mute: !channel.mute })} title="Click to hear it or mute it">
              <span>{stem === 'drums' ? 'Drum stem' : `${stem.replace('kit_', '')} stem`}</span>
              <span className="dim">{channel.mute ? 'muted' : 'playing'}</span>
            </li>
          )
        })}
        <li className="browser-heading">Sound groups</li>
        <li onClick={() => { engine.stop(); layout.set({ view: 'sounds' }) }} title="Open the sound sorting view">
          <span>Sort the drum stem's hits by sound</span><span className="dim">open</span>
        </li>
      </ul>}

      {category === 'places' && <ul className="browser-list">
        <li className="browser-heading">Sample folders</li>
        {(status?.library.roots ?? []).map(root => (
          <li key={root} onClick={() => { setPlace(root); setCategory('samples') }} title={`Search only in ${root}`}>
            <span>{fileName(root) || root}</span><span className="dim">{root}</span>
          </li>
        ))}
        <li className="browser-heading">osu! Songs folder</li>
        <li title={songsFolder ?? ''}><span>{songsFolder ? fileName(songsFolder) : 'Not found'}</span><span className="dim">{songsFolder ?? ''}</span></li>
      </ul>}
    </div>
  )
}
