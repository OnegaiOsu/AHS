import { useEffect, useRef, useState } from 'react'
import { api, fileName, type Project } from './api'
import { useEngine, type AudioEngine } from './audio'
import { useShortcuts } from './shortcuts'

const DEFAULT_QUERY: Record<string, string> = {
  kick: 'kick', snare: 'snare', clap: 'clap', hat: 'hat', openhat: 'open hat', tom: 'tom', crash: 'crash', ride: 'ride',
}

type Item = { path: string; name: string; detail: string }

/**
 * The sample picker for one lane, for the whole song: the library in its own folder order (and the
 * song's own folder), searched by the lane's type to start with. Click a row to hear it, Up and Down step through the
 * list and play each one, Enter uses the highlighted one.
 */
export function SamplePicker({ lane, type, project, engine, onAssign, onClose }: {
  lane: string; type: string; project: Project; engine: AudioEngine
  onAssign: (files: string[]) => void; onClose: () => void
}) {
  const [query, setQuery] = useState(DEFAULT_QUERY[type] ?? type)
  const [items, setItems] = useState<Item[]>([])
  const [active, setActive] = useState(0)
  const { now, trial } = useEngine(engine)
  const playing = now?.kind === 'song'
  const current = project.laneSamples[lane]?.files ?? []

  // Starting over for another lane: that lane's default search.
  const [shownLane, setShownLane] = useState(lane)
  if (shownLane !== lane) {
    setShownLane(lane)
    setQuery(DEFAULT_QUERY[type] ?? type)
  }

  useEffect(() => {
    let live = true
    const id = window.setTimeout(() => api.library(query).then(r => r.map(x => ({ path: x.path, name: x.name, detail: x.folder })))
      .then(list => { if (live) { setItems(list); setActive(0) } }).catch(() => { if (live) setItems([]) }), 200)
    return () => { live = false; window.clearTimeout(id) }
  }, [lane, query])

  // While the song plays, auditioning swaps the sample inside the loop; otherwise it plays once.
  const choose = (index: number, toggle = true) => {
    setActive(index)
    if (items[index]) void engine.preview(items[index].path, toggle, lane)
  }
  const apply = (files: string[]) => { engine.clearTrial(); onAssign(files) }
  useEffect(() => () => engine.clearTrial(), [engine])

  // Keys work wherever the focus is while the picker is open (clicking a row used to drop it), except
  // in another text field. Up/Down audition, Enter uses, Esc goes back to the lane's sample, then closes.
  useShortcuts({
    pickerNext: () => choose(Math.min(items.length - 1, active + 1), false),
    pickerPrevious: () => choose(Math.max(0, active - 1), false),
    pickerUse: () => { if (items[active]) apply([items[active].path]) },
    pickerBack: () => { if (engine.trial) engine.clearTrial(); else onClose() },
  })
  const list = useRef<HTMLUListElement>(null)
  useEffect(() => { list.current?.children[active]?.scrollIntoView({ block: 'nearest' }) }, [active])

  return (
    <div className="picker">
      <header>
        <div style={{ display: 'flex', gap: 6, alignItems: 'center' }}>
          <b style={{ flex: 1 }}>Sample for {lane} · whole song</b>
          <button onClick={onClose}>Close</button>
        </div>
        <input type="search" autoFocus value={query} onChange={e => setQuery(e.target.value)}
               placeholder="Search names, folders, tags" />
        <div className="dim">{items.length} shown · ↑↓ to audition{playing ? ' in the loop' : ''}, Enter to use, Esc to go back</div>
        {trial?.lane === lane && <div className="trial">In the loop: <b>{fileName(trial.path)}</b> · Enter keeps it, Esc goes back</div>}
        {current.length > 0 && <div className="dim" title={current.join('\n')}>Now: {current.map(fileName).join(' + ')}</div>}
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
              {current.length > 0 && !current.includes(s.path) &&
                <button onClick={e => { e.stopPropagation(); apply([...current, s.path]) }} title="Add as a layer (e.g. a sub under a click)">+ Layer</button>}
            </div>
          </li>
        ))}
      </ul>
    </div>
  )
}
