import { useEffect, useRef, useState } from 'react'
import { api, fileName, type Project } from './api'
import { useEngine, type AudioEngine } from './audio'

const DEFAULT_QUERY: Record<string, string> = {
  kick: 'kick', snare: 'snare', clap: 'clap', hat: 'hat', openhat: 'open hat', tom: 'tom', crash: 'crash', ride: 'ride',
}

type Item = { path: string; name: string; detail: string }

/**
 * The sample picker for one lane, for the whole song. It opens on the library's drum one-shots
 * closest to the lane's typical hit; untick "Closest sound first" to search the library in its own
 * folder order (and the song's own folder). Click a row to hear it, Up and Down step through the
 * list and play each one, Enter uses the highlighted one.
 */
export function SamplePicker({ lane, type, project, engine, onAssign, onClose }: {
  lane: string; type: string; project: Project; engine: AudioEngine
  onAssign: (files: string[]) => void; onClose: () => void
}) {
  const [byShape, setByShape] = useState(true)
  const [query, setQuery] = useState(DEFAULT_QUERY[type] ?? type)
  const [items, setItems] = useState<Item[]>([])
  const [active, setActive] = useState(0)
  const { now, trial } = useEngine(engine)
  const playing = now?.kind === 'song'
  const groups = project.soundLanes[lane] ?? []
  const current = groups.length > 0
    ? [...new Set(groups.map(g => g.sample).filter((x): x is string => !!x))]
    : project.laneSamples[lane]?.files ?? []

  // Starting over for another lane: closest first, with that lane's default search.
  const [shownLane, setShownLane] = useState(lane)
  if (shownLane !== lane) {
    setShownLane(lane)
    setByShape(true)
    setQuery(DEFAULT_QUERY[type] ?? type)
  }

  useEffect(() => {
    let live = true
    const load = byShape
      ? api.rankLane(lane).then(r => r.map(x => ({ path: x.path, name: x.name, detail: `distance ${x.distance.toFixed(3)} · ${x.seconds.toFixed(2)} s` })))
      : api.library(query).then(r => r.map(x => ({ path: x.path, name: x.name, detail: x.folder })))
    const id = window.setTimeout(() => load.then(list => { if (live) { setItems(list); setActive(0) } }).catch(() => { if (live) setItems([]) }), byShape ? 0 : 200)
    return () => { live = false; window.clearTimeout(id) }
  }, [byShape, lane, query])

  // While the song plays, auditioning swaps the sample inside the loop; otherwise it plays once.
  const choose = (index: number, toggle = true) => {
    setActive(index)
    if (items[index]) void engine.preview(items[index].path, toggle, lane)
  }
  const apply = (files: string[]) => { engine.clearTrial(); onAssign(files) }
  useEffect(() => () => engine.clearTrial(), [engine])

  // Keys work wherever the focus is while the picker is open (clicking a row used to drop it), except
  // in another text field. Up/Down audition, Enter uses, Esc goes back to the lane's sample, then closes.
  const keys = useRef<(e: KeyboardEvent) => void>(() => {})
  useEffect(() => {
    keys.current = (e: KeyboardEvent) => {
      const target = e.target as HTMLElement
      if (target.tagName === 'INPUT' && !target.closest('.picker')) return
      if (e.key === 'ArrowDown') { e.preventDefault(); choose(Math.min(items.length - 1, active + 1), false) }
      else if (e.key === 'ArrowUp') { e.preventDefault(); choose(Math.max(0, active - 1), false) }
      else if (e.key === 'Enter' && items[active]) { e.preventDefault(); apply([items[active].path]) }
      else if (e.key === 'Escape') { e.preventDefault(); if (engine.trial) engine.clearTrial(); else onClose() }
    }
  })
  useEffect(() => {
    const listener = (e: KeyboardEvent) => keys.current(e)
    window.addEventListener('keydown', listener)
    return () => window.removeEventListener('keydown', listener)
  }, [])
  const list = useRef<HTMLUListElement>(null)
  useEffect(() => { list.current?.children[active]?.scrollIntoView({ block: 'nearest' }) }, [active])

  return (
    <div className="picker">
      <header>
        <div style={{ display: 'flex', gap: 6, alignItems: 'center' }}>
          <b style={{ flex: 1 }}>Sample for {lane} · whole song</b>
          <button onClick={onClose}>Close</button>
        </div>
        <label title="On: drum one-shots up to 1 s, closest to this lane's typical hit first. Off: the library in its own folder order, with search.">
          <input type="checkbox" checked={byShape} onChange={e => setByShape(e.target.checked)} /> Closest sound first
        </label>
        <input type="search" autoFocus value={query} disabled={byShape} onChange={e => setQuery(e.target.value)}
               placeholder="Search names, folders, tags" />
        <div className="dim">{items.length} shown · ↑↓ to audition{playing ? ' in the loop' : ''}, Enter to use, Esc to go back</div>
        {trial?.lane === lane && <div className="trial">In the loop: <b>{fileName(trial.path)}</b> · Enter keeps it, Esc goes back</div>}
        {current.length > 0 && <div className="dim" title={current.join('\n')}>Now: {current.map(fileName).join(' + ')}</div>}
        {groups.length > 0 && <div className="dim">This lane's hits come from {groups.length} sound group{groups.length > 1 ? 's' : ''}: a pick here goes to all of them.</div>}
      </header>
      <ul ref={list}>
        {items.map((s, i) => (
          <li key={s.path} className={i === active ? 'active' : ''} onClick={() => choose(i)} title={s.path}>
            <div>
              <div>{now?.kind === 'sample' && now.tag === s.path ? '■ ' : ''}{s.name}{current.includes(s.path) ? ' ✓' : ''}</div>
              <div className="path">{s.detail}</div>
            </div>
            <div style={{ display: 'grid', gap: 3 }}>
              <button onClick={e => { e.stopPropagation(); apply([s.path]) }}>Use</button>
              {current.length > 0 && groups.length === 0 && !current.includes(s.path) &&
                <button onClick={e => { e.stopPropagation(); apply([...current, s.path]) }} title="Add as a layer (e.g. a sub under a click)">+ Layer</button>}
            </div>
          </li>
        ))}
      </ul>
    </div>
  )
}
