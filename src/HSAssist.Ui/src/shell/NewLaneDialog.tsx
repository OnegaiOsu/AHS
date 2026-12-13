import { useState } from 'react'
import { Dialog } from './Dialogs'

export type LaneChoice = { kind: 'sample'; type: string } | { kind: 'other'; name: string; note: number | null } | { kind: 'midi' }
type Option = { id: string; label: string; colour: string; note: number; count: number }

/**
 * Ctrl+T (Ableton's "insert track"): which kind of lane. A drum sound type (a type you already have
 * adds another lane of it), any other sound with its own name and MIDI note, or a MIDI track for an
 * instrument such as Serum. Up and Down move, Enter or a number picks, Esc closes.
 */
export function NewLaneDialog({ types, other, onPick, onClose }: {
  types: Option[]; other: { colour: string; note: number }; onPick: (choice: LaneChoice) => void; onClose: () => void
}) {
  const items = [...types.map(t => ({ key: t.id, label: t.label, colour: t.colour, hint: t.count > 0 ? `another (${t.count} already)` : `note ${t.note}` })),
                 { key: 'other', label: 'Other sound…', colour: other.colour, hint: 'its own name and MIDI note' },
                 { key: 'midi', label: 'MIDI track', colour: 'var(--accent)', hint: 'notes for an instrument (Ctrl+Shift+T)' }]
  const [at, setAt] = useState(0)
  const [name, setName] = useState('')
  const [note, setNote] = useState('')
  const pick = (index: number) => {
    const item = items[index]
    if (item.key === 'midi') onPick({ kind: 'midi' })
    else if (item.key === 'other') {
      if (!name.trim()) { setAt(index); return }
      const n = note.trim() === '' ? null : Number(note)
      if (n !== null && !(Number.isInteger(n) && n >= 0 && n <= 127)) return
      onPick({ kind: 'other', name: name.trim(), note: n })
    }
    else onPick({ kind: 'sample', type: item.key })
  }
  const otherIndex = items.findIndex(i => i.key === 'other')
  return (
    <Dialog title="New lane" onClose={onClose}>
      <div className="new-lane" tabIndex={0} autoFocus onKeyDown={e => {
        if ((e.target as HTMLElement).tagName === 'INPUT' && e.key !== 'Enter') return
        if (e.key === 'ArrowDown') { e.preventDefault(); setAt(i => (i + 1) % items.length) }
        else if (e.key === 'ArrowUp') { e.preventDefault(); setAt(i => (i - 1 + items.length) % items.length) }
        else if (e.key === 'Enter') { e.preventDefault(); pick(at) }
        else if (/^[1-9]$/.test(e.key) && Number(e.key) <= items.length) { e.preventDefault(); pick(Number(e.key) - 1) }
      }}>
        {items.map((item, i) => (
          <button key={item.key} className={`new-lane-item${i === at ? ' on' : ''}`} onMouseEnter={() => setAt(i)} onClick={() => pick(i)}>
            <span className="dim mono">{i + 1 <= 9 ? i + 1 : ''}</span>
            <span className="swatch" style={{ background: item.colour }} />
            <span>{item.label}</span>
            <span className="dim">{item.hint}</span>
          </button>
        ))}
        {at === otherIndex && <div className="new-lane-other">
          <input placeholder="Name (shaker, cowbell, FX…)" value={name} onChange={e => setName(e.target.value)} autoFocus />
          <input placeholder={`MIDI note (empty: ${other.note})`} value={note} onChange={e => setNote(e.target.value)} style={{ width: 150 }} />
          <button className="primary" disabled={!name.trim()} onClick={() => pick(otherIndex)}>Add</button>
        </div>}
      </div>
    </Dialog>
  )
}
