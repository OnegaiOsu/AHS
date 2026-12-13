import { useEffect, useRef, useState } from 'react'
import { barAt, barStart, beatAtTime, timeAtBeat, type Project } from './api'
import { useEngine, type AudioEngine } from './audio'
import { useChains } from './chains'
import { cssVar, useCanvas, type View } from './Editor'
import { browseForMidi } from './host'
import { layout, useLayout } from './layout'
import { laneOf, midi, newClipId, place, playedNotes, shift, split, trackOfLane, useMidi, useMidiSelection, type MidiClip, type MidiNote, type MidiTrack } from './midi'
import { Playhead } from './Playhead'
import { focus, useShortcuts } from './shortcuts'
import type { Notify } from './toast'

const NAMES = ['C', 'C#', 'D', 'D#', 'E', 'F', 'F#', 'G', 'G#', 'A', 'A#', 'B']
const noteName = (pitch: number) => `${NAMES[pitch % 12]}${Math.floor(pitch / 12) - 1}`
const black = (pitch: number) => [1, 3, 6, 8, 10].includes(pitch % 12)
const EDGE = 6          // px at a clip's ends that resize it
const HEADER = 12       // px of a clip's title bar on the track

/** What Ctrl+C took in the arrangement (a clip) and in the piano roll (notes from the first one's start, and their span). */
let clipClipboard: MidiClip | null = null
let noteClipboard: { notes: MidiNote[]; span: number } | null = null

/** Seconds of `bars` whole bars from `start` (on the song's beat grid). */
const barsFrom = (project: Project, start: number, bars: number) =>
  timeAtBeat(project.grid.beatTimes, beatAtTime(project.grid.beatTimes, start) + bars * project.grid.beatsPerBar) - start

/**
 * The arrangement's MIDI tracks, made of clips as in Live. On a track: double-click an empty spot for a
 * one-bar clip, or drag over it to draw a clip; drag a clip to move it (Ctrl copies), drag its ends to
 * resize it (the start keeps the notes where they sound); click it to edit it in the piano roll below.
 * With a clip selected: Ctrl+C, Ctrl+X, Ctrl+V (at the playhead), Ctrl+D (after itself), Delete, and
 * Ctrl+E splits it at the playhead.
 */
export function MidiTrackRows({ project, view, engine, snapTime }: { project: Project; view: View; engine: AudioEngine; snapTime: (t: number) => number }) {
  const tracks = useMidi()
  const sel = useMidiSelection()
  const { selectedLane } = useLayout()
  const track = tracks.find(t => t.id === trackOfLane(selectedLane))
  const clip = track && sel?.track === track.id ? track.clips.find(c => c.id === sel.clip) : undefined
  const onClip = (action: (track: MidiTrack, clip: MidiClip) => void) => () => {
    if (focus.area === 'lanes' && track && clip) action(track, clip)
  }
  const edit = (t: MidiTrack, clips: MidiClip[]) => { if (clips === t.clips) return; midi.checkpoint(); midi.setClips(t.id, clips) }
  useShortcuts({
    copy: onClip((_, c) => { clipClipboard = c }),
    cut: onClip((t, c) => { clipClipboard = c; edit(t, t.clips.filter(x => x.id !== c.id)) }),
    deleteSelection: onClip((t, c) => edit(t, t.clips.filter(x => x.id !== c.id))),
    duplicate: onClip((t, c) => {
      const copy = { ...c, id: newClipId(t), start: c.start + c.length }
      edit(t, place(t, copy))
      midi.select({ track: t.id, clip: copy.id })
    }),
    splitClip: onClip((t, c) => edit(t, split(t, c, snapTime(engine.position)))),
    paste: () => {
      if (focus.area !== 'lanes' || !track || !clipClipboard) return
      const copy = { ...clipClipboard, id: newClipId(track), start: Math.max(0, snapTime(engine.position)) }
      edit(track, place(track, copy))
      midi.select({ track: track.id, clip: copy.id })
    },
  })
  return <>{tracks.map(t => <MidiTrackRow key={t.id} project={project} track={t} view={view} engine={engine} snapTime={snapTime}
                                          selectedClip={sel?.track === t.id ? sel.clip : null} />)}</>
}

/** A clip being dragged: what it was, and where it would land (`copy`: Ctrl held on a move). */
type ClipDrag = { mode: 'move' | 'start' | 'end' | 'draw'; original: MidiClip; downX: number; downT: number; moved: boolean; draft: MidiClip; copy?: boolean }

function MidiTrackRow({ project, track, view, engine, snapTime, selectedClip }: {
  project: Project; track: MidiTrack; view: View; engine: AudioEngine; snapTime: (t: number) => number; selectedClip: string | null
}) {
  const { selectedLane, trackHeight } = useLayout()
  const instrument = useChains().instruments?.[laneOf(track)]
  const selected = selectedLane === laneOf(track)
  const [drag, setDrag] = useState<ClipDrag | null>(null)
  const notes = track.clips.flatMap(c => c.notes)
  const low = Math.min(...notes.map(n => n.pitch), 60), high = Math.max(...notes.map(n => n.pitch), 72)
  const noteCount = track.clips.reduce((n, c) => n + playedNotes(c).length, 0)

  const { ref } = useCanvas((ctx, w, h) => {
    ctx.fillStyle = cssVar('--bg')
    ctx.fillRect(0, 0, w, h)
    const x = (t: number) => (t - view.start) * view.pxPerSec
    const rows = Math.max(1, high - low + 1), body = h - HEADER - 4
    const drawClip = (c: MidiClip, ghost: boolean) => {
      const x0 = x(c.start), x1 = x(c.start + c.length)
      if (x1 < 0 || x0 > w) return
      ctx.globalAlpha = ghost ? 0.5 : 1
      ctx.fillStyle = cssVar('--panel-2')
      ctx.fillRect(x0, 0, x1 - x0, h)
      ctx.fillStyle = cssVar(track.muted ? '--line-strong' : '--accent')
      ctx.fillRect(x0, 0, x1 - x0, HEADER)
      ctx.save()
      ctx.beginPath(); ctx.rect(x0, 0, x1 - x0, h); ctx.clip()
      ctx.fillStyle = cssVar('--on-accent')
      ctx.font = '10px Segoe UI'
      ctx.fillText(`${c.name || 'Clip'}${c.loop > 0 ? ' ⟳' : ''}`, x0 + 4, 9)
      // Loop passes after the first are lighter; each loop start gets a tick.
      for (const n of playedNotes(c)) {
        const nx = x(n.time), width = Math.max(2, n.length * view.pxPerSec)
        ctx.globalAlpha = (ghost ? 0.5 : 1) * (n.pass > 0 ? 0.45 : 1) * (0.4 + 0.6 * n.velocity)
        ctx.fillStyle = cssVar(track.muted ? '--line-strong' : '--accent')
        ctx.fillRect(nx, HEADER + 2 + (high - n.pitch) / rows * (body - 2), width, Math.max(2, body / rows))
      }
      ctx.globalAlpha = ghost ? 0.5 : 1
      if (c.loop > 0) {
        ctx.fillStyle = cssVar('--text-dim')
        for (let t = c.start + c.loop; t < c.start + c.length - 1e-6; t += c.loop) ctx.fillRect(x(t), HEADER, 1, 4)
      }
      ctx.restore()
      ctx.strokeStyle = cssVar(c.id === selectedClip && !ghost ? '--text' : '--line-strong')
      ctx.strokeRect(x0 + 0.5, 0.5, Math.max(1, x1 - x0 - 1), h - 1)
      ctx.globalAlpha = 1
    }
    for (const c of track.clips) if (!(drag?.moved && drag.mode !== 'draw' && c.id === drag.original.id && !drag.copy)) drawClip(c, false)
    if (drag?.moved) drawClip(drag.draft, true)
  }, [project, view, track, low, high, selectedClip, drag])

  const open = (clip: string | null) => {
    midi.select(clip ? { track: track.id, clip } : null)
    layout.set(l => ({ selectedLane: laneOf(track), regions: { ...l.regions, detail: true }, detailView: 'clip' }))
  }
  const timeAt = (clientX: number) => view.start + (clientX - ref.current!.getBoundingClientRect().left) / view.pxPerSec
  const clipAt = (t: number) => [...track.clips].reverse().find(c => t >= c.start && t < c.start + c.length)
  const minLength = (start: number) => Math.max(0.02, snapTime(start + 0.25) - start || 0.25)

  return (
    <div data-lane={laneOf(track)} className={`lane midi-track${selected ? ' selected' : ''}`} style={{ flex: `0 0 ${Math.max(40, Math.round(trackHeight * 0.7))}px` }}>
      <div className="lane-head track-head" onMouseDown={() => open(null)} title="A MIDI track: its clips play live through its instrument (Live on)">
        <span className="track-colour" style={{ background: 'var(--accent)' }} />
        <div className="name">
          <span className="lane-name" onDoubleClick={() => {
            const name = window.prompt('Name of the MIDI track', track.name)
            if (name) void midi.change(track.id, { name })
          }} title="Double-click to rename">{track.name}</span>
          <span style={{ flex: 1 }} />
          <span className="dim mono" title="Clips and the notes they play">{track.clips.length} · {noteCount}</span>
          <button className={`activator ${track.muted ? '' : 'on'}`} onClick={e => { e.stopPropagation(); void midi.change(track.id, { muted: !track.muted }) }}
                  title={track.muted ? 'Muted: click to hear it' : 'Click to mute'}>{track.muted ? '○' : '●'}</button>
          <button onClick={e => { e.stopPropagation(); if (window.confirm(`Remove the MIDI track ${track.name} and its ${track.clips.length} clips?`)) void midi.remove(track.id) }}
                  title="Remove the track">✕</button>
        </div>
        <div className="dim midi-instrument" title={instrument ? `${instrument.name}: plays the notes (live playback)` : 'No instrument: pick one in the browser’s Plug-ins (+ on an instrument) with this track selected'}>
          {instrument ? instrument.name : 'no instrument'}
        </div>
      </div>
      <div className="canvas-wrap">
        <canvas ref={ref} style={{ cursor: drag ? (drag.mode === 'move' ? 'grabbing' : 'ew-resize') : 'default' }}
          onDoubleClick={e => {
            const t = timeAt(e.clientX)
            if (clipAt(t)) return
            // An empty bar: a one-bar clip there, selected for the piano roll.
            const start = barStart(project, barAt(project, t))
            const clip: MidiClip = { id: newClipId(track), start, length: barsFrom(project, start, 1), loop: 0, notes: [] }
            midi.checkpoint()
            midi.setClips(track.id, place(track, clip))
            open(clip.id)
          }}
          onPointerMove={e => {
            const r = ref.current!.getBoundingClientRect(), t = timeAt(e.clientX)
            if (!drag) {
              const c = clipAt(t)
              const px = e.clientX - r.left, x0 = (c ? c.start - view.start : 0) * view.pxPerSec, x1 = (c ? c.start + c.length - view.start : 0) * view.pxPerSec
              ref.current!.style.cursor = !c ? 'crosshair' : px - x0 < EDGE || x1 - px < EDGE ? 'ew-resize' : 'grab'
              return
            }
            if (!drag.moved && Math.abs(e.clientX - drag.downX) < 4) return
            const o = drag.original, end = o.start + o.length
            let draft: MidiClip
            if (drag.mode === 'move') draft = { ...o, start: Math.max(0, snapTime(o.start + t - drag.downT)) }
            else if (drag.mode === 'end') draft = { ...o, length: Math.max(minLength(o.start), snapTime(t) - o.start) }
            else if (drag.mode === 'start') {
              const start = Math.max(0, Math.min(end - minLength(o.start), snapTime(t)))
              draft = { ...shift(o, start - o.start), start, length: end - start }
            } else {
              const a = snapTime(drag.downT), b = snapTime(t)
              const start = Math.max(0, Math.min(a, b))
              draft = { ...o, start, length: Math.max(minLength(start), Math.abs(b - a)) }
            }
            setDrag({ ...drag, moved: true, draft, copy: drag.mode === 'move' && e.ctrlKey })
          }}
          onPointerDown={e => {
            if (e.button !== 0 || e.detail > 1) return
            ref.current!.setPointerCapture(e.pointerId)
            const r = ref.current!.getBoundingClientRect(), t = timeAt(e.clientX), px = e.clientX - r.left
            const c = clipAt(t)
            if (!c) {
              const draft: MidiClip = { id: newClipId(track), start: snapTime(t), length: 0, loop: 0, notes: [] }
              setDrag({ mode: 'draw', original: draft, downX: e.clientX, downT: t, moved: false, draft })
              return
            }
            open(c.id)
            const x0 = (c.start - view.start) * view.pxPerSec, x1 = (c.start + c.length - view.start) * view.pxPerSec
            const mode = x1 - px < EDGE ? 'end' : px - x0 < EDGE ? 'start' : 'move'
            setDrag({ mode, original: c, downX: e.clientX, downT: t, moved: false, draft: c })
          }}
          onPointerUp={e => {
            const d = drag
            setDrag(null)
            if (!d?.moved) return
            midi.checkpoint()
            if (d.mode === 'draw') { midi.setClips(track.id, place(track, d.draft)); open(d.draft.id); return }
            if (d.mode === 'move' && e.ctrlKey) {
              const copy = { ...d.draft, id: newClipId(track) }
              midi.setClips(track.id, place(track, copy, track.clips))
              open(copy.id)
              return
            }
            midi.setClips(track.id, place(track, d.draft))
          }} />
        <Playhead engine={engine} view={view} />
      </div>
    </div>
  )
}

/**
 * The piano roll: the selected clip's notes, a row per pitch, over the bars the clip covers. As in
 * Live: click an empty spot to deselect (and place the insert marker), drag over notes to select them,
 * double-click to add a note (or click, in Draw mode, B); drag a note to move the selection, Ctrl+drag
 * to copy it, drag a note's right edge to lengthen it; Shift+click adds to the selection; right-click
 * deletes a note. Keys: Ctrl+A, Ctrl+C, Ctrl+X, Ctrl+V (at the insert marker), Ctrl+D (after the
 * selection), Delete, Up and Down (Shift: an octave), Left and Right (a grid cell).
 */
export function PianoRoll({ project, track, engine, snapDiv, onError, drawMode }: {
  project: Project; track: MidiTrack; engine: AudioEngine; snapDiv: number; onError: Notify; drawMode: boolean
}) {
  useEngine(engine)
  const instrument = useChains().instruments?.[laneOf(track)]
  const sel = useMidiSelection()
  const clip = sel?.track === track.id ? track.clips.find(c => c.id === sel.clip) : undefined
  const toolbarRight = (
    <>
      <button onClick={async () => {
        const file = await browseForMidi()
        if (!file) return
        const at = barStart(project, Math.max(1, barAt(project, engine.position)))
        try { await midi.importFile(track.id, file, at); onError(`Imported ${file.replace(/^.*[\\/]/, '')} as a clip on ${track.name} at bar ${barAt(project, at)}.`, { kind: 'done' }) } catch (e) { onError((e as Error).message) }
      }} title="A .mid file (all its tracks, its tempo map) as a new clip at the playhead's bar">Import .mid</button>
      <button onClick={async () => {
        try { const file = await midi.exportFile(track.id); onError(`Saved ${file.replace(/^.*[\\/]/, '')}.`, { kind: 'done', reveal: file }) } catch (e) { onError((e as Error).message) }
      }} title="Save what the track plays as a .mid in the project's midi folder">Export .mid</button>
    </>
  )
  if (!clip) return (
    <div className="piano-roll">
      <div className="clip-toolbar">
        <b>{track.name}</b>
        <span className="dim">{track.clips.length === 0 ? 'No clips yet: double-click in the track (or drag over it) to make one, or import a .mid.' : 'Click a clip in the track to edit its notes.'}</span>
        <span style={{ flex: 1 }} />
        {toolbarRight}
      </div>
    </div>
  )
  return <ClipEditor key={clip.id} project={project} track={track} clip={clip} engine={engine} snapDiv={snapDiv} drawMode={drawMode}
                     instrument={instrument?.name ?? null} toolbarRight={toolbarRight} />
}

type NoteDrag = { mode: 'move' | 'resize'; anchor: number; grab: number; pitch: number; originals: Map<number, MidiNote>; copied: boolean; moved: boolean; downX: number }

function ClipEditor({ project, track, clip, engine, snapDiv, drawMode, instrument, toolbarRight }: {
  project: Project; track: MidiTrack; clip: MidiClip; engine: AudioEngine; snapDiv: number; drawMode: boolean
  instrument: string | null; toolbarRight: React.ReactNode
}) {
  const beats = project.grid.beatTimes
  const clipBars = Math.max(1, barAt(project, clip.start + clip.length - 0.001) - barAt(project, clip.start) + 1)
  const [bar, setBar] = useState(() => barAt(project, clip.start))
  const [bars, setBars] = useState(() => Math.min(64, clipBars))
  const [selected, setSelected] = useState<Set<number>>(new Set())
  const [band, setBand] = useState<{ x0: number; y0: number; x1: number; y1: number } | null>(null)
  const [marker, setMarker] = useState<number | null>(null)      // insert marker, seconds from the clip start
  const last = useRef({ length: 0, velocity: 0.8 })
  const drag = useRef<NoteDrag | null>(null)
  const scroller = useRef<HTMLDivElement>(null)
  const ROW = 12, KEYS = 34
  const start = barStart(project, bar), end = barStart(project, bar + bars)
  const div = snapDiv || 4
  const snap = (t: number) => timeAtBeat(beats, Math.round(beatAtTime(beats, t) * div) / div)
  const floorSnap = (t: number) => timeAtBeat(beats, Math.floor(beatAtTime(beats, t) * div + 1e-6) / div)
  const ceilSnap = (t: number) => timeAtBeat(beats, Math.ceil(beatAtTime(beats, t) * div - 1e-6) / div)
  const cell = Math.max(0.01, timeAtBeat(beats, beatAtTime(beats, start) + 1 / div) - start)
  const notes = clip.notes
  const song = (local: number) => clip.start + local, local = (t: number) => t - clip.start

  const setNotes = (next: MidiNote[]) => midi.setClip(track.id, clip.id, { notes: next })
  const edit = (next: MidiNote[]) => { midi.checkpoint(); setNotes(next) }

  // Open on the notes (or middle C).
  useEffect(() => {
    const pitches = notes.map(n => n.pitch)
    const centre = pitches.length ? (Math.min(...pitches) + Math.max(...pitches)) / 2 : 60
    scroller.current?.scrollTo({ top: (127 - centre) * ROW - (scroller.current.clientHeight / 2) })
  }, [])        // eslint-disable-line react-hooks/exhaustive-deps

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
    // Outside the clip (or past its loop) is shaded: notes there do not play.
    const playsTo = clip.loop > 0 ? Math.min(clip.loop, clip.length) : clip.length
    ctx.fillStyle = cssVar('--bg')
    ctx.globalAlpha = 0.6
    ctx.fillRect(KEYS, 0, Math.max(0, x(clip.start) - KEYS), h)
    ctx.fillRect(x(song(playsTo)), 0, w, h)
    ctx.globalAlpha = 1
    if (clip.loop > 0) { ctx.fillStyle = cssVar('--accent'); ctx.fillRect(x(clip.start), 0, x(song(playsTo)) - x(clip.start), 3) }
    // The loop's later passes, as Live shows them: lighter, not editable here.
    ctx.fillStyle = cssVar('--accent')
    for (const n of playedNotes(clip)) {
      if (n.pass === 0 || n.time + n.length < start || n.time > end) continue
      ctx.globalAlpha = 0.18
      ctx.fillRect(x(n.time), (127 - n.pitch) * ROW + 1, Math.max(3, x(n.time + n.length) - x(n.time) - 1), ROW - 2)
    }
    notes.forEach((n, i) => {
      const t = song(n.time)
      if (t + n.length < start || t > end) return
      const x0 = x(t), x1 = x(t + n.length), y = (127 - n.pitch) * ROW
      ctx.fillStyle = cssVar('--accent')
      ctx.globalAlpha = (n.time < 0 || n.time >= playsTo ? 0.35 : 1) * (0.35 + 0.65 * n.velocity)
      ctx.fillRect(x0, y + 1, Math.max(3, x1 - x0 - 1), ROW - 2)
      ctx.globalAlpha = 1
      if (selected.has(i)) { ctx.strokeStyle = cssVar('--text'); ctx.strokeRect(x0 + 0.5, y + 0.5, Math.max(3, x1 - x0 - 1), ROW - 1) }
    })
    if (marker !== null) { ctx.fillStyle = cssVar('--text'); ctx.fillRect(x(song(marker)), 0, 1, h) }
    if (band) {
      ctx.strokeStyle = cssVar('--text'); ctx.setLineDash([3, 3])
      ctx.strokeRect(Math.min(band.x0, band.x1) + 0.5, Math.min(band.y0, band.y1) + 0.5, Math.abs(band.x1 - band.x0), Math.abs(band.y1 - band.y0))
      ctx.setLineDash([])
    }
    const playX = x(engine.position)
    if (playX >= KEYS && playX <= w) { ctx.fillStyle = cssVar('--warn'); ctx.fillRect(playX, 0, 1, h) }
  }, [project, clip, start, end, selected, div, engine.position, band, marker])

  const toTime = (px: number) => start + (px - KEYS) / Math.max(1, width - KEYS) * (end - start)
  const xOf = (t: number) => KEYS + (t - start) / (end - start) * (width - KEYS)
  const at = (e: { clientX: number; clientY: number }) => {
    const r = ref.current!.getBoundingClientRect()
    return { px: e.clientX - r.left, py: e.clientY - r.top, pitch: 127 - Math.floor((e.clientY - r.top) / ROW) }
  }
  const noteAt = (px: number, pitch: number) => notes.findIndex(n => n.pitch === pitch && px >= xOf(song(n.time)) - 1 && px <= xOf(song(n.time + n.length)) + 1)
  const selectedNotes = () => [...selected].sort((a, b) => a - b).map(i => notes[i]).filter(Boolean)

  // ---- Keys (when the piano roll was clicked last) ----
  const inRoll = (action: () => void) => () => { if (focus.area === 'detail') action() }
  const copy = () => {
    const picked = selectedNotes()
    if (picked.length === 0) return false
    const from = floorSnap(song(Math.min(...picked.map(n => n.time))))
    const to = ceilSnap(song(Math.max(...picked.map(n => n.time + n.length))))
    noteClipboard = { notes: picked.map(n => ({ ...n, time: song(n.time) - from })), span: Math.max(cell, to - from) }
    return true
  }
  const removeSelected = () => { edit(notes.filter((_, i) => !selected.has(i))); setSelected(new Set()) }
  const addNotes = (added: MidiNote[]) => {
    edit([...notes, ...added])
    setSelected(new Set(added.map((_, k) => notes.length + k)))
  }
  useShortcuts({
    selectAll: inRoll(() => setSelected(new Set(notes.map((_, i) => i)))),
    copy: inRoll(() => { copy() }),
    cut: inRoll(() => { if (copy()) removeSelected() }),
    deleteSelection: inRoll(() => { if (selected.size) removeSelected() }),
    paste: inRoll(() => {
      if (!noteClipboard) return
      const base = marker ?? Math.max(0, local(snap(engine.position)))
      addNotes(noteClipboard.notes.map(n => ({ ...n, time: base + n.time })))
      setMarker(base + noteClipboard.span)
    }),
    duplicate: inRoll(() => {
      if (!copy() || !noteClipboard) return
      const from = floorSnap(song(Math.min(...selectedNotes().map(n => n.time))))
      addNotes(noteClipboard.notes.map(n => ({ ...n, time: local(from) + noteClipboard!.span + n.time })))
    }),
  })
  useEffect(() => {
    const key = (e: KeyboardEvent) => {
      if (focus.area !== 'detail' || selected.size === 0 || (e.target as HTMLElement).tagName === 'INPUT' || document.querySelector('.picker, .dialog-backdrop')) return
      const dp = e.key === 'ArrowUp' ? (e.shiftKey ? 12 : 1) : e.key === 'ArrowDown' ? (e.shiftKey ? -12 : -1) : 0
      const dt = e.key === 'ArrowRight' ? cell : e.key === 'ArrowLeft' ? -cell : 0
      if (!dp && !dt) return
      e.preventDefault()
      edit(notes.map((n, i) => selected.has(i) ? { ...n, pitch: Math.min(127, Math.max(0, n.pitch + dp)), time: n.time + dt } : n))
    }
    window.addEventListener('keydown', key)
    return () => window.removeEventListener('keydown', key)
  })

  const addNoteAt = (px: number, pitch: number) => {
    const t = toTime(px)
    const time = local(Math.max(0, snap(t) <= t ? snap(t) : snap(t - cell)))
    const note: MidiNote = { time, length: last.current.length || cell, pitch: Math.min(127, Math.max(0, pitch)), velocity: last.current.velocity }
    midi.checkpoint()
    setNotes([...notes, note])
    const index = notes.length
    setSelected(new Set([index]))
    drag.current = { mode: 'resize', anchor: index, grab: 0, pitch, originals: new Map([[index, note]]), copied: true, moved: true, downX: px }
  }
  const one = selected.size > 0 ? notes[[...selected][0]] : undefined

  return (
    <div className="piano-roll">
      <div className="clip-toolbar">
        <b title="Double-click to rename the clip" onDoubleClick={() => {
          const name = window.prompt('Name of the clip', clip.name ?? '')
          if (name !== null) { midi.checkpoint(); midi.setClip(track.id, clip.id, { name: name || null }) }
        }}>{clip.name || 'Clip'}</b>
        <span className="dim">{track.name} · {instrument ?? 'no instrument yet: + on an instrument in Plug-ins'}</span>
        {engine.backend !== 'native' && <span className="warn-text" title="Plug-in instruments play only in live playback (the Live button)">Live is off: notes are silent</span>}
        <label title="The clip's length in bars (drag its right edge in the track too)">
          <span className="dim">Length</span>
          <input type="number" min={1} max={256} value={clipBars} style={{ width: 44 }}
                 onChange={e => { const n = Math.max(1, Math.min(256, Math.round(Number(e.target.value)))); midi.checkpoint(); midi.setClips(track.id, place(track, { ...clip, length: barsFrom(project, clip.start, n) })) }} />
        </label>
        <button className={clip.loop > 0 ? 'on' : ''} title="Loop the clip: its first part repeats until the clip ends (set how many bars)"
                onClick={() => { midi.checkpoint(); midi.setClip(track.id, clip.id, { loop: clip.loop > 0 ? 0 : clip.length }) }}>Loop</button>
        {clip.loop > 0 && <label title="Bars that repeat">
          <input type="number" min={1} max={64} style={{ width: 40 }}
                 value={Math.max(1, barAt(project, clip.start + clip.loop - 0.001) - barAt(project, clip.start) + 1)}
                 onChange={e => { const n = Math.max(1, Math.min(64, Math.round(Number(e.target.value)))); midi.checkpoint(); midi.setClip(track.id, clip.id, { loop: barsFrom(project, clip.start, n) }) }} />
          <span className="dim">bars</span>
        </label>}
        <span style={{ flex: 1 }} />
        <button onClick={() => setBar(b => Math.max(1, b - Math.max(1, bars / 2)))} title="Earlier">◀</button>
        <span className="mono">bars {bar}–{bar + bars - 1}</span>
        <button onClick={() => setBar(b => b + Math.max(1, bars / 2))} title="Later">▶</button>
        <button onClick={() => setBars(n => Math.min(64, n * 2))} title="Show more bars">−</button>
        <button onClick={() => setBars(n => Math.max(1, Math.floor(n / 2)))} title="Show fewer bars">+</button>
        <button onClick={() => { setBar(barAt(project, clip.start)); setBars(Math.min(64, clipBars)) }} title="Show the whole clip">Fit</button>
        <button onClick={() => void engine.play(clip.start)} title="Play from the clip's start">▶ Play</button>
        {one && <label className="native-param" title="Velocity of the selected notes (1-127)">
          <span className="dim">Vel</span>
          <input type="number" min={1} max={127} value={Math.round(one.velocity * 127)}
                 onChange={e => { const v = Math.min(127, Math.max(1, Number(e.target.value))) / 127; last.current.velocity = v; edit(notes.map((n, i) => selected.has(i) ? { ...n, velocity: v } : n)) }} />
        </label>}
        <span className="dim">{selected.size ? `${selected.size} of ` : ''}{notes.length} notes</span>
        {toolbarRight}
      </div>
      <div className="piano-scroll" ref={scroller}>
        <div style={{ height: 128 * ROW, position: 'relative' }}>
          <canvas ref={ref} style={{ cursor: drawMode ? 'crosshair' : 'default' }}
            onContextMenu={e => {
              e.preventDefault()
              const { px, pitch } = at(e)
              const i = noteAt(px, pitch)
              if (i >= 0) { edit(notes.filter((_, k) => k !== i)); setSelected(new Set()) }
            }}
            onDoubleClick={e => {
              if (drawMode) return
              const { px, pitch } = at(e)
              if (px >= KEYS && noteAt(px, pitch) < 0) { addNoteAt(px, pitch); drag.current = null }
            }}
            onPointerDown={e => {
              if (e.button !== 0) return
              const { px, py, pitch } = at(e)
              if (px < KEYS) return
              ref.current!.setPointerCapture(e.pointerId)
              const i = noteAt(px, pitch)
              if (i >= 0) {
                const n = notes[i]
                if (e.shiftKey) { setSelected(s => { const next = new Set(s); if (next.has(i)) next.delete(i); else next.add(i); return next }); return }
                const group = selected.has(i) ? selected : new Set([i])
                if (!selected.has(i)) setSelected(group)
                last.current = { length: n.length, velocity: n.velocity }
                const nearEnd = xOf(song(n.time + n.length)) - px <= 6
                drag.current = { mode: nearEnd ? 'resize' : 'move', anchor: i, grab: toTime(px) - song(n.time), pitch,
                                 originals: new Map([...group].map(k => [k, notes[k]])), copied: false, moved: false, downX: px }
                return
              }
              if (drawMode) { addNoteAt(px, pitch); return }
              // Empty: the insert marker goes here; a drag selects the notes it covers.
              setMarker(local(snap(toTime(px))))
              if (!e.shiftKey) setSelected(new Set())
              setBand({ x0: px, y0: py, x1: px, y1: py })
            }}
            onPointerMove={e => {
              const { px, py, pitch } = at(e)
              if (band) {
                const next = { ...band, x1: px, y1: py }
                setBand(next)
                const t0 = toTime(Math.min(next.x0, next.x1)), t1 = toTime(Math.max(next.x0, next.x1))
                const p1 = 127 - Math.floor(Math.min(next.y0, next.y1) / ROW), p0 = 127 - Math.floor(Math.max(next.y0, next.y1) / ROW)
                setSelected(new Set(notes.flatMap((n, i) => n.pitch >= p0 && n.pitch <= p1 && song(n.time) < t1 && song(n.time + n.length) > t0 ? [i] : [])))
                return
              }
              const d = drag.current
              if (!d) return
              if (!d.moved && Math.abs(px - d.downX) < 3) return
              let current = notes, indices = [...d.originals.keys()]
              if (!d.moved) {
                midi.checkpoint()
                d.moved = true
                // Ctrl+drag copies: the copies move, the originals stay.
                if (d.mode === 'move' && e.ctrlKey) {
                  current = [...notes, ...indices.map(k => d.originals.get(k)!)]
                  const map = new Map(indices.map((k, j) => [notes.length + j, d.originals.get(k)!]))
                  d.anchor = notes.length + indices.indexOf(d.anchor)
                  d.originals = map
                  indices = [...map.keys()]
                  d.copied = true
                  setSelected(new Set(indices))
                }
              }
              const anchor = d.originals.get(d.anchor)!
              let next: MidiNote[]
              if (d.mode === 'resize') {
                const newEnd = Math.max(song(anchor.time) + cell / 4, snap(toTime(px)))
                const dl = newEnd - song(anchor.time + anchor.length)
                last.current.length = Math.max(0.01, anchor.length + dl)
                next = current.map((n, k) => d.originals.has(k) ? { ...n, length: Math.max(0.01, d.originals.get(k)!.length + dl) } : n)
              } else {
                const dt = snap(toTime(px) - d.grab) - song(anchor.time), dp = pitch - d.pitch
                next = current.map((n, k) => {
                  const o = d.originals.get(k)
                  return o ? { ...n, time: o.time + dt, pitch: Math.min(127, Math.max(0, o.pitch + dp)) } : n
                })
              }
              setNotes(next)
            }}
            onPointerUp={() => { drag.current = null; setBand(null) }} />
        </div>
      </div>
    </div>
  )
}
