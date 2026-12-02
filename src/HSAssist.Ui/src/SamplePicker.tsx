import { useEffect, useState } from 'react'
import { api, fileName, type Sample, type SectionEntry } from './api'
import { useEngine, type AudioEngine } from './audio'

const DEFAULT_QUERY: Record<string, string> = {
  kick: 'kick', snare: 'snare', clap: 'clap', hat: 'hat', openhat: 'open hat', tom: 'tom', crash: 'crash', ride: 'ride',
}

/**
 * The sample picker for one lane in the selected section: search the library (and the song's own
 * folder), click to hear a sample, then use it, or add it as a layer. Up and Down step through the
 * list and play each sample, Enter uses the highlighted one.
 */
export function SamplePicker({ lane, section, engine, onAssign, onClose }: {
  lane: string; section: SectionEntry; engine: AudioEngine
  onAssign: (files: string[]) => void; onClose: () => void
}) {
  const [query, setQuery] = useState(DEFAULT_QUERY[lane] ?? lane)
  const [results, setResults] = useState<Sample[]>([])
  const [active, setActive] = useState(0)
  const current = section.samples[lane] ?? []
  const { now } = useEngine(engine)

  useEffect(() => { setQuery(DEFAULT_QUERY[lane] ?? lane) }, [lane])
  useEffect(() => {
    const id = window.setTimeout(() => api.library(query).then(r => { setResults(r); setActive(0) }).catch(() => setResults([])), 200)
    return () => window.clearTimeout(id)
  }, [query])

  const choose = (index: number, toggle = true) => {
    setActive(index)
    if (results[index]) void engine.preview(results[index].path, toggle)
  }

  return (
    <div className="picker" onKeyDown={e => {
      if (e.key === 'ArrowDown') { e.preventDefault(); choose(Math.min(results.length - 1, active + 1), false) }
      if (e.key === 'ArrowUp') { e.preventDefault(); choose(Math.max(0, active - 1), false) }
      if (e.key === 'Enter' && results[active]) onAssign([results[active].path])
      if (e.key === 'Escape') onClose()
    }}>
      <header>
        <div style={{ display: 'flex', gap: 6, alignItems: 'center' }}>
          <b style={{ flex: 1 }}>Sample for {lane} · {section.name}</b>
          <button onClick={onClose}>Close</button>
        </div>
        <input type="search" autoFocus value={query} onChange={e => setQuery(e.target.value)}
               placeholder="Search names, folders, tags" />
        <div className="dim">{results.length} shown · ↑↓ to audition, Enter to use</div>
        {current.length > 0 && <div className="dim">Now: {current.map(fileName).join(' + ')}</div>}
      </header>
      <ul>
        {results.map((s, i) => (
          <li key={s.path} className={i === active ? 'active' : ''} onClick={() => choose(i)} title={s.path}>
            <div>
              <div>{now?.kind === 'sample' && now.tag === s.path ? '■ ' : ''}{s.name}</div>
              <div className="path">{s.folder}</div>
              <div>{s.tags.map(t => <span key={t} className="tag">{t}</span>)}</div>
            </div>
            <div style={{ display: 'grid', gap: 3 }}>
              <button onClick={e => { e.stopPropagation(); onAssign([s.path]) }}>Use</button>
              {current.length > 0 && <button onClick={e => { e.stopPropagation(); onAssign([...current, s.path]) }} title="Add as a layer (e.g. a sub under a click)">+ Layer</button>}
            </div>
          </li>
        ))}
      </ul>
    </div>
  )
}
