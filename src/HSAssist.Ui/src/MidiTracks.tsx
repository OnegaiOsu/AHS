import { useEffect, useRef, useState } from 'react'
import { barAt, barStart, beatAtTime, timeAtBeat, type Project } from './api'
import { useEngine, type AudioEngine } from './audio'
import { useChains } from './chains'
import { cssVar, useCanvas, type View } from './Editor'
import { browseForMidi } from './host'
import { layout, useLayout } from './layout'
import { laneOf, midi, useMidi, type MidiNote, type MidiTrack } from './midi'
import { Playhead } from './Playhead'
import type { Notify } from './toast'

const NAMES = ['C', 'C#', 'D', 'D#', 'E', 'F', 'F#', 'G', 'G#', 'A', 'A#', 'B']
const noteName = (pitch: number) => `${NAMES[pitch % 12]}${Math.floor(pitch / 12) - 1}`
const black = (pitch: number) => [1, 3, 6, 8, 10].includes(pitch % 12)

/** The arrangement's MIDI tracks: each a row of its notes on the song's timeline; click to edit it below. */
export function MidiTrackRows({ project, view, engine }: { project: Project; view: View; engine: AudioEngine }) {
  const tracks = useMidi()
  return <>{tracks.map(t => <MidiTrackRow key={t.id} project={project} track={t} view={view} engine={engine} />)}</>
}

function MidiTrackRow({ project, track, view, engine }: { project: Project; track: MidiTrack; view: View; engine: AudioEngine }) {
  const { selectedLane, trackHeight } = useLayout()
  const instrument = useChains().instruments?.[laneOf(track)]
  const selected = selectedLane === laneOf(track)
  const low = Math.min(...track.notes.map(n => n.pitch), 60), high = Math.max(...track.notes.map(n => n.pitch), 72)
  const { ref } = useCanvas((ctx, w, h) => {
    ctx.fillStyle = cssVar('--bg')
    ctx.fillRect(0, 0, w, h)
    ctx.fillStyle = cssVar(track.muted ? '--line-strong' : '--accent')
    const rows = Math.max(1, high - low + 1)
    for (const n of track.notes) {
      const x = (n.time - view.start) * view.pxPerSec, width = Math.max(2, n.length * view.pxPerSec)
      if (x + width < 0 || x > w) continue
      const y = 4 + (high - n.pitch) / rows * (h - 10)
      ctx.globalAlpha = 0.4 + 0.6 * n.velocity
      ctx.fillRect(x, y, width, Math.max(2, (h - 10) / rows))
    }
    ctx.globalAlpha = 1
  }, [project, view, track, low, high])
  const select = () => layout.set(l => ({ selectedLane: laneOf(track), regions: { ...l.regions, detail: true }, detailView: 'clip' }))
  return (
    <div className={`lane midi-track${selected ? ' selected' : ''}`} style={{ flex: `0 0 ${Math.max(40, Math.round(trackHeight * 0.7))}px` }}>
      <div className="lane-head track-head" onMouseDown={select} title="A MIDI track: its notes play live through its instrument (Live on)">
        <span className="track-colour" style={{ background: 'var(--accent)' }} />
        <div className="name">
          <span className="lane-name" onDoubleClick={() => {
            const name = window.prompt('Name of the MIDI track', track.name)
            if (name) void midi.change(track.id, { name })
          }} title="Double-click to rename">{track.name}</span>
          <span style={{ flex: 1 }} />
          <span className="dim mono" title="Notes on the track">{track.notes.length}</span>
          <button className={`activator ${track.muted ? '' : 'on'}`} onClick={e => { e.stopPropagation(); void midi.change(track.id, { muted: !track.muted }) }}
                  title={track.muted ? 'Muted: click to hear it' : 'Click to mute'}>{track.muted ? '○' : '●'}</button>
          <button onClick={e => { e.stopPropagation(); if (window.confirm(`Remove the MIDI track ${track.name} and its ${track.notes.length} notes?`)) void midi.remove(track.id) }}
                  title="Remove the track">✕</button>
        </div>
        <div className="dim midi-instrument" title={instrument ? `${instrument.name}: plays the notes (live playback)` : 'No instrument: pick one in the browser’s Plug-ins (+ on an instrument) with this track selected'}>
          {instrument ? instrument.name : 'no instrument'}
        </div>
      </div>
      <div className="canvas-wrap"><canvas ref={ref} onMouseDown={select} /><Playhead engine={engine} view={view} /></div>
    </div>
  )
}

/**
 * The piano roll (the clip view of a MIDI track): a few bars at a time, a row per pitch. Click an empty
 * spot to add a note (one grid cell, or the last length used), drag a note to move it, drag its right
 * edge to lengthen it, right-click to delete it. The selected note's velocity is set in the toolbar.
 */
export function PianoRoll({ project, track, engine, snapDiv, onError }: {
  project: Project; track: MidiTrack; engine: AudioEngine; snapDiv: number; onError: Notify
}) {
  useEngine(engine)
  const instrument = useChains().instruments?.[laneOf(track)]
  const beats = project.grid.beatTimes
  const [bar, setBar] = useState(() => Math.max(1, barAt(project, engine.position)))
  const [bars, setBars] = useState(8)
  const [selected, setSelected] = useState<number | null>(null)
  const last = useRef({ length: 0, velocity: 0.8 })
  const drag = useRef<{ index: number; mode: 'move' | 'resize'; dt: number; dp: number; original: MidiNote } | null>(null)
  const scroller = useRef<HTMLDivElement>(null)
  const ROW = 12, KEYS = 34
  const start = barStart(project, bar), end = barStart(project, bar + bars)
  const div = snapDiv || 4
  const snap = (t: number) => timeAtBeat(beats, Math.round(beatAtTime(beats, t) * div) / div)
  const cell = Math.max(0.01, timeAtBeat(beats, beatAtTime(beats, start) + 1 / div) - start)

  // Open on the notes (or middle C).
  useEffect(() => {
    const pitches = track.notes.filter(n => n.time >= start && n.time < end).map(n => n.pitch)
    const centre = pitches.length ? (Math.min(...pitches) + Math.max(...pitches)) / 2 : 60
    scroller.current?.scrollTo({ top: (127 - centre) * ROW - (scroller.current.clientHeight / 2) })
  }, [track.id])        // eslint-disable-line react-hooks/exhaustive-deps

  const { ref, width } = useCanvas((ctx, w, h) => {
    const x = (t: number) => KEYS + (t - start) / (end - start) * (w - KEYS)
    for (let p = 0; p < 128; p++) {
      const y = (127 - p) * ROW
      ctx.fillStyle = cssVar(black(p) ? '--sunken' : '--bg')
      ctx.fillRect(KEYS, y, w - KEYS, ROW)
      ctx.fillStyle = cssVar(black(p) ? '--line-strong' : '--panel-2')
      ctx.fillRect(0, y, KEYS - 2, ROW - 1)
      if (p % 12 === 0) {
        ctx.fillStyle = cssVar('--text-dim'); ctx.font = '9px Segoe UI'; ctx.fillText(noteName(p), 3, y + ROW - 3)
        ctx.fillStyle = cssVar('--line'); ctx.fillRect(KEYS, y + ROW - 1, w - KEYS, 1)
      }
    }
    // Grid: cells, beats, bars.
    const first = Math.floor(beatAtTime(beats, start) * div), lastCell = Math.ceil(beatAtTime(beats, end) * div)
    for (let c = first; c <= lastCell; c++) {
      const t = timeAtBeat(beats, c / div), px = Math.round(x(t))
      const isBeat = c % div === 0, isBar = isBeat && (c / div) % project.grid.beatsPerBar === 0
      ctx.fillStyle = cssVar(isBar ? '--line-strong' : '--line')
      ctx.globalAlpha = isBar ? 1 : isBeat ? 0.8 : 0.35
      ctx.fillRect(px, 0, 1, h)
    }
    ctx.globalAlpha = 1
    track.notes.forEach((n, i) => {
      if (n.time + n.length < start || n.time > end) return
      const x0 = x(n.time), x1 = x(n.time + n.length), y = (127 - n.pitch) * ROW
      ctx.fillStyle = cssVar('--accent')
      ctx.globalAlpha = 0.35 + 0.65 * n.velocity
      ctx.fillRect(x0, y + 1, Math.max(3, x1 - x0 - 1), ROW - 2)
      ctx.globalAlpha = 1
      if (i === selected) { ctx.strokeStyle = cssVar('--text'); ctx.strokeRect(x0 + 0.5, y + 0.5, Math.max(3, x1 - x0 - 1), ROW - 1) }
    })
    const playX = x(engine.position)
    if (playX >= KEYS && playX <= w) { ctx.fillStyle = cssVar('--warn'); ctx.fillRect(playX, 0, 1, h) }
  }, [project, track, start, end, selected, div, engine.position])

  const toTime = (px: number) => start + (px - KEYS) / Math.max(1, width - KEYS) * (end - start)
  const at = (e: React.PointerEvent | React.MouseEvent) => {
    const r = ref.current!.getBoundingClientRect()
    return { px: e.clientX - r.left, pitch: 127 - Math.floor((e.clientY - r.top) / ROW) }
  }
  const noteAt = (px: number, pitch: number) => track.notes.findIndex(n => n.pitch === pitch && px >= xOf(n.time) - 1 && px <= xOf(n.time + n.length) + 1)
  const xOf = (t: number) => KEYS + (t - start) / (end - start) * (width - KEYS)
  const set = (notes: MidiNote[]) => midi.setNotes(track.id, notes)
  const sel = selected !== null ? track.notes[selected] : undefined

  return (
    <div className="piano-roll">
      <div className="clip-toolbar">
        <b>{track.name}</b>
        <span className="dim">{instrument ? `${instrument.name}` : 'No instrument yet: select this track, then + on an instrument in Plug-ins'}</span>
        {engine.backend !== 'native' && <span className="warn-text" title="Plug-in instruments play only in live playback (the Live button)">Live is off: notes are silent</span>}
        <span style={{ flex: 1 }} />
        <button onClick={() => setBar(b => Math.max(1, b - Math.max(1, bars / 2)))} title="Earlier">◀</button>
        <span className="mono">bars {bar}–{bar + bars - 1}</span>
        <button onClick={() => setBar(b => b + Math.max(1, bars / 2))} title="Later">▶</button>
        <button onClick={() => setBars(n => Math.min(64, n * 2))} title="Show more bars">−</button>
        <button onClick={() => setBars(n => Math.max(1, n / 2))} title="Show fewer bars">+</button>
        <button onClick={() => setBar(Math.max(1, barAt(project, engine.position)))} title="Go to the playhead's bar">⌖</button>
        <button onClick={() => void engine.play(start)} title="Play from the first bar shown">▶ Play</button>
        {sel && <label className="native-param" title="The selected note's velocity (1-127)">
          <span className="dim">Vel</span>
          <input type="number" min={1} max={127} value={Math.round(sel.velocity * 127)} key={`${selected}`}
                 onChange={e => { const v = Math.min(127, Math.max(1, Number(e.target.value))) / 127; last.current.velocity = v; set(track.notes.map((n, i) => i === selected ? { ...n, velocity: v } : n)) }} />
        </label>}
        <span className="dim">{track.notes.length} notes</span>
        <button onClick={async () => {
          const file = await browseForMidi()
          if (!file) return
          try { await midi.importFile(track.id, file); onError(`Imported ${file.replace(/^.*[\\/]/, '')} onto ${track.name}.`, { kind: 'done' }) } catch (e) { onError((e as Error).message) }
        }} title="Replace the notes with a .mid file's (all its tracks, its tempo map)">Import .mid</button>
        <button onClick={async () => {
          try { const file = await midi.exportFile(track.id); onError(`Saved ${file.replace(/^.*[\\/]/, '')}.`, { kind: 'done', reveal: file }) } catch (e) { onError((e as Error).message) }
        }} title="Save the notes as a .mid in the project's midi folder">Export .mid</button>
      </div>
      <div className="piano-scroll" ref={scroller}>
        <div style={{ height: 128 * ROW, position: 'relative' }}>
          <canvas ref={ref} style={{ cursor: 'crosshair' }}
            onContextMenu={e => {
              e.preventDefault()
              const { px, pitch } = at(e)
              const i = noteAt(px, pitch)
              if (i >= 0) { set(track.notes.filter((_, k) => k !== i)); setSelected(null) }
            }}
            onPointerDown={e => {
              if (e.button !== 0) return
              const { px, pitch } = at(e)
              if (px < KEYS) return
              const i = noteAt(px, pitch)
              ref.current!.setPointerCapture(e.pointerId)
              if (i >= 0) {
                const n = track.notes[i]
                setSelected(i)
                last.current = { length: n.length, velocity: n.velocity }
                const nearEnd = xOf(n.time + n.length) - px <= 6
                drag.current = { index: i, mode: nearEnd ? 'resize' : 'move', dt: toTime(px) - n.time, dp: 0, original: n }
                return
              }
              const time = Math.max(0, snap(toTime(px)) <= toTime(px) ? snap(toTime(px)) : snap(toTime(px) - cell))
              const note: MidiNote = { time, length: last.current.length || cell, pitch: Math.min(127, Math.max(0, pitch)), velocity: last.current.velocity }
              const notes = [...track.notes, note]
              set(notes)
              const index = [...notes].sort((a, b) => a.time - b.time || a.pitch - b.pitch).indexOf(note)
              setSelected(index)
              drag.current = { index, mode: 'resize', dt: 0, dp: 0, original: note }
            }}
            onPointerMove={e => {
              const d = drag.current
              if (!d) return
              const { px, pitch } = at(e)
              const n = track.notes[d.index]
              if (!n) return
              let next: MidiNote
              if (d.mode === 'resize') {
                const endTime = Math.max(n.time + cell / 4, snap(toTime(px)))
                next = { ...n, length: Math.max(0.01, endTime - n.time) }
                last.current.length = next.length
              } else {
                next = { ...n, time: Math.max(0, snap(toTime(px) - d.dt)), pitch: Math.min(127, Math.max(0, pitch)) }
              }
              if (next.time === n.time && next.length === n.length && next.pitch === n.pitch) return
              const notes = track.notes.map((x, k) => k === d.index ? next : x)
              set(notes)
              const sorted = [...notes].sort((a, b) => a.time - b.time || a.pitch - b.pitch)
              d.index = sorted.indexOf(next)
              setSelected(d.index)
            }}
            onPointerUp={() => { drag.current = null }} />
        </div>
      </div>
    </div>
  )
}
