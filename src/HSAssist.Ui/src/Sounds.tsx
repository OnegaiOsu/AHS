import { useEffect, useRef, useState } from 'react'
import { api, fileName, type Project, type RankedSample, type SoundGroup, type Sounds as SoundsData } from './api'
import type { AudioEngine } from './audio'
import { LANES } from './Editor'

type Props = {
  project: Project
  setProject: (p: Project) => void
  engine: AudioEngine
  onError: (message: string | null) => void
}

const AUDITION = 16   // clips per audition: the most typical one, then 15 spread across the song

/**
 * The song's drum hits grouped by how they sound. Listen to a group, split it if it mixes two sounds,
 * merge two that are the same, then name it (one lane, two for hits that are both at once, or
 * ignore) and pick a sample. Named groups become their lanes' hits in the editor.
 */
export function Sounds({ project, setProject, engine, onError }: Props) {
  const [data, setData] = useState<SoundsData | null>(null)
  const [busy, setBusy] = useState<string | null>('Grouping the drum hits by sound')
  const [selected, setSelected] = useState<number[]>([])
  const [playing, setPlaying] = useState<number | null>(null)
  const [ranking, setRanking] = useState<{ id: number; samples: RankedSample[] } | null>(null)

  useEffect(() => {
    api.sounds().then(setData).catch(e => onError((e as Error).message)).finally(() => setBusy(null))
  }, [onError])

  const change = async (label: string, action: () => Promise<{ sounds: SoundsData; project: Project }>) => {
    setBusy(label)
    onError(null)
    try {
      const next = await action()
      setData(next.sounds)
      setProject(next.project)
      engine.setProject(next.project)
    } catch (e) {
      onError((e as Error).message)
    } finally {
      setBusy(null)
    }
  }

  const audition = (group: SoundGroup) => {
    if (!data) return
    if (playing === group.id) { engine.stopClips(); setPlaying(null); return }
    const others = group.clips.filter(c => c !== group.medoid)
    const take = Math.min(AUDITION - 1, others.length)
    const picks = [group.medoid, ...Array.from({ length: take }, (_, k) => others[Math.floor(k * others.length / take)])]
    setPlaying(group.id)
    void engine.playClips(picks.map(c => data.clipTimes[c]))
    window.setTimeout(() => setPlaying(p => (p === group.id ? null : p)), picks.length * 450 + 200)
  }

  const toggleLane = (group: SoundGroup, lane: string) => {
    const lanes = lane === 'ignore'
      ? (group.lanes.includes('ignore') ? [] : ['ignore'])
      : group.lanes.includes(lane) ? group.lanes.filter(l => l !== lane) : [...group.lanes.filter(l => l !== 'ignore'), lane]
    void change('Updating hits', () => api.setSoundLanes(group.id, lanes))
  }

  const showRanking = async (group: SoundGroup) => {
    if (ranking?.id === group.id) { setRanking(null); return }
    try { setRanking({ id: group.id, samples: await api.rankSamples(group.id) }) }
    catch (e) { onError((e as Error).message) }
  }

  if (!data) return <div className="sounds"><p className="dim">{busy ?? 'No sound groups.'}…</p></div>

  const named = data.groups.filter(g => g.lanes.length > 0).length
  return (
    <div className="sounds">
      <div className="topbar">
        <span><b>{data.groups.length}</b> sound groups from <b>{data.clipTimes.length}</b> hits · {named} named</span>
        <span className="dim">Play a group; split it if it mixes two sounds; name it. Named lanes replace the editor's hits.</span>
        <span style={{ flex: 1 }} />
        <button disabled={selected.length !== 2}
                onClick={() => { const [a, b] = selected; setSelected([]); void change('Merging', () => api.mergeSounds(a, b)) }}>
          Merge selected
        </button>
        {busy && <span className="dim">{busy}…</span>}
      </div>
      <div className="sound-list">
        {data.groups.map((g, index) => (
          <div key={g.id} className={`sound ${g.unsorted ? 'unsorted' : ''}`}>
            <input type="checkbox" checked={selected.includes(g.id)} title="Select two to merge"
                   onChange={() => setSelected(s => s.includes(g.id) ? s.filter(x => x !== g.id) : [...s.slice(-1), g.id])} />
            <button className={playing === g.id ? 'on' : ''} onClick={() => audition(g)}>{playing === g.id ? 'Stop' : 'Play'}</button>
            <div className="sound-info">
              <div>
                <b>{g.unsorted ? 'Unsorted' : `Group ${index + 1}`}</b> <span className="dim">· {g.clips.length} hits</span>
                {g.hint.length > 0 && <span className="dim"> · v1 heard {g.hint.map(h => `${h.lane} ${Math.round(h.share * 100)}%`).join(', ')}</span>}
              </div>
              <Strip times={g.clips.map(c => data.clipTimes[c])} duration={project.song.duration} />
            </div>
            <div className="sound-lanes">
              {LANES.map(l => (
                <button key={l.id} className={g.lanes.includes(l.id) ? 'on' : ''} style={g.lanes.includes(l.id) ? { borderColor: l.colour, color: l.colour } : undefined}
                        onClick={() => toggleLane(g, l.id)}>{l.label}</button>
              ))}
              <button className={g.lanes.includes('ignore') ? 'on' : ''} onClick={() => toggleLane(g, 'ignore')}>Not a drum</button>
            </div>
            <div className="sound-sample">
              <button onClick={() => void showRanking(g)} title="Library one-shots (up to 1 s) closest to this group's sound">
                {g.sample ? fileName(g.sample) : 'Pick sample'}
              </button>
              {g.sample && <button onClick={() => void engine.preview(g.sample!)}>▶</button>}
              <button disabled={g.clips.length < 2} onClick={() => void change('Splitting', () => api.splitSound(g.id))}>Split</button>
            </div>
            {ranking?.id === g.id && (
              <ul className="ranking">
                {ranking.samples.map(r => (
                  <li key={r.path}>
                    <button onClick={() => void engine.preview(r.path)}>▶</button>
                    <span title={r.path}>{r.name}</span>
                    <span className="dim mono">{r.distance.toFixed(3)}</span>
                    <button onClick={() => { setRanking(null); void change('Setting sample', () => api.setSoundSample(g.id, r.path)) }}>Use</button>
                  </li>
                ))}
              </ul>
            )}
          </div>
        ))}
      </div>
    </div>
  )
}

/** Where in the song a group's hits are: one tick per hit across the song's length. */
function Strip({ times, duration }: { times: number[]; duration: number }) {
  const ref = useRef<HTMLCanvasElement>(null)
  useEffect(() => {
    const canvas = ref.current
    if (!canvas) return
    const width = canvas.clientWidth, height = canvas.clientHeight
    canvas.width = width * devicePixelRatio
    canvas.height = height * devicePixelRatio
    const g = canvas.getContext('2d')!
    g.scale(devicePixelRatio, devicePixelRatio)
    g.clearRect(0, 0, width, height)
    g.fillStyle = getComputedStyle(canvas).getPropertyValue('--panel-2')
    g.fillRect(0, 0, width, height)
    g.fillStyle = getComputedStyle(canvas).getPropertyValue('--accent')
    for (const t of times) g.fillRect(Math.floor((t / duration) * width), 2, 1, height - 4)
  }, [times, duration])
  return <canvas ref={ref} className="strip" />
}
