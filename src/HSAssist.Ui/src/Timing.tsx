import { useCallback, useEffect, useState } from 'react'
import { useEngine, type AudioEngine } from './audio'
import type { Notify } from './toast'
import './hitsounds.css'

// Types and calls for /api/timing.
export type RedLine = { offsetMs: number; msPerBeat: number; meter: number }
export type TimingMap = { redLines: RedLine[]; audioOffsetMs: number; source: string; osuFile: string | null }
type Candidate = { path: string; version: string; mode: number; objects: number; redLines: number; bpm: number; firstOffsetMs: number; audioLeadInMs: number }
type Scores = { beats: number; medianErrorMs: number; within10Ms: number; suggestedOffsetMs: number | null; onObjects: number | null; objectsFile: string | null }
type TimingView = { timing: TimingMap; following: string; candidates: Candidate[]; scores: Scores; hits: number; offGrid: number; duration: number }

async function call<T>(method: string, url: string, body?: unknown): Promise<T> {
  const response = await fetch(url, {
    method,
    headers: body === undefined ? undefined : { 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body),
  })
  if (!response.ok) {
    const text = await response.text()
    let message = text
    try { message = JSON.parse(text).error ?? text } catch { /* plain text */ }
    throw new Error(message || `${response.status} ${response.statusText}`)
  }
  return (await response.json()) as T
}

const timingApi = {
  view: () => call<TimingView>('GET', '/api/timing'),
  score: (timing: TimingMap) => call<Scores>('POST', '/api/timing/score', timing),
  save: (timing: TimingMap) => call<TimingView>('PUT', '/api/timing', timing),
  lift: (path: string) => call<TimingView>('POST', '/api/timing/lift', { path }),
  detected: () => call<TimingView>('POST', '/api/timing/detected'),
}

const MODES = ['osu!', 'taiko', 'catch', 'mania']
const SOURCE_LABEL: Record<string, string> = {
  osu: 'lifted from an osu! difficulty', detected: 'the beats HSAssist detected', edited: 'edited by hand',
}
const round = (x: number, digits = 3) => Math.round(x * 10 ** digits) / 10 ** digits

/**
 * The timing editor. A song from an osu! mapset takes a difficulty's red lines (the one with the
 * most objects at first); any other song follows the detected beats. Here the timing can be lifted
 * again from another difficulty, its offset nudged, BPMs set by number or by tapping, and red lines
 * added or removed. Scores show how well it fits the detected beats and, for a mapset, how many
 * hits land on the beatmap's objects. Applying it snaps every hit to the new grid.
 */
export function Timing({ engine, onError, onApplied }: { engine: AudioEngine; onError: Notify; onApplied: () => void }) {
  useEngine(engine)
  const [view, setView] = useState<TimingView | null>(null)
  const [draft, setDraft] = useState<TimingMap | null>(null)
  const [scores, setScores] = useState<Scores | null>(null)
  const [pick, setPick] = useState('')
  const [taps, setTaps] = useState<number[]>([])
  const [selected, setSelected] = useState(0)
  const [busy, setBusy] = useState(false)

  const load = useCallback((next: TimingView) => {
    setView(next); setDraft(next.timing); setScores(next.scores)
    setPick(p => p || next.timing.osuFile || next.candidates[0]?.path || '')
  }, [])
  useEffect(() => { timingApi.view().then(load).catch(e => onError((e as Error).message)) }, [load, onError])

  // Live scores while editing (not saved until Apply).
  const dirty = draft !== null && view !== null && JSON.stringify(draft) !== JSON.stringify(view.timing)
  useEffect(() => {
    if (!draft || !dirty) return
    const id = window.setTimeout(() => void timingApi.score(draft).then(setScores).catch(() => { /* keep the last scores */ }), 350)
    return () => window.clearTimeout(id)
  }, [draft, dirty])

  const edit = (change: Partial<TimingMap>) => draft && setDraft({ ...draft, ...change, source: 'edited' })
  const editLine = (index: number, change: Partial<RedLine>) => draft &&
    edit({ redLines: draft.redLines.map((l, i) => i === index ? { ...l, ...change } : l) })

  const run = async (action: () => Promise<TimingView>, message: string) => {
    setBusy(true)
    try { load(await action()); onApplied(); onError(message, { kind: 'done' }) }
    catch (e) { onError((e as Error).message) }
    finally { setBusy(false) }
  }

  // Tap-to-sync: taps while the song plays, fitted to a straight line of beats.
  const tap = useCallback(() => {
    if (!engine.playing) { onError('Play the song, then tap along with the beat.', { kind: 'info' }); return }
    const t = engine.position
    setTaps(list => (list.length > 0 && t - list[list.length - 1] > 2 ? [t] : [...list, t]).slice(-32))
  }, [engine, onError])
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.key.toLowerCase() === 't' && (e.target as HTMLElement).tagName !== 'INPUT') { e.preventDefault(); tap() }
    }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [tap])
  const fit = tapFit(taps)

  if (!view || !draft) return <div className="hs"><p className="dim">Loading…</p></div>
  const lines = draft.redLines
  const line = lines[Math.min(selected, lines.length - 1)]
  const osuNow = engine.position * 1000 + draft.audioOffsetMs

  return (
    <div className="hs">
      <section>
        <h3>Timing</h3>
        <p className="dim">The grid, the snapping and the osu! export all follow this timing. It is now {SOURCE_LABEL[draft.source] ?? draft.source}
          {draft.osuFile && <> ({fileNameOf(draft.osuFile)})</>}. {view.hits} hits, {view.offGrid} left off the grid.</p>
        <div className="hs-stats">
          <div><b className="mono">{Number.isFinite(scores?.medianErrorMs) ? `${scores!.medianErrorMs} ms` : '–'}</b><span className="dim">median beat error</span></div>
          <div><b className="mono">{scores ? `${Math.round(scores.within10Ms * 100)} %` : '–'}</b><span className="dim">detected beats within 10 ms</span></div>
          {scores?.onObjects != null && <div><b className="mono">{Math.round(scores.onObjects * 100)} %</b>
            <span className="dim">hits on objects of {scores.objectsFile?.replace(/^.*\[(.*)\]\.osu$/, '$1')}</span></div>}
          {scores?.suggestedOffsetMs != null && <div><b className="mono">{scores.suggestedOffsetMs} ms</b><span className="dim">suggested audio offset</span></div>}
        </div>
      </section>

      <section>
        <h3>Source</h3>
        {view.candidates.length > 0 ? <div className="hs-row">
          <select value={pick} onChange={e => setPick(e.target.value)}>
            {view.candidates.map(c => <option key={c.path} value={c.path}>
              {c.version} · {MODES[c.mode] ?? c.mode} · {c.objects} objects · {round(c.bpm, 2)} BPM{c.redLines > 1 ? ` (${c.redLines} red lines)` : ''}
              {c.audioLeadInMs > 0 ? ` · lead-in ${c.audioLeadInMs} ms` : ''}</option>)}
          </select>
          <button disabled={busy || !pick} onClick={() => void run(() => timingApi.lift(pick), 'Timing lifted from the difficulty; hits snapped again.')}>
            Lift timing from this difficulty</button>
        </div> : <p className="dim">The song is not from an osu! mapset (or no difficulty's AudioFilename names it), so its timing comes from the detected beats.</p>}
        <div className="hs-row">
          <button disabled={busy || view.following === 'detected'} onClick={() => void run(timingApi.detected, 'Back to the detected beats.')}>
            Use the detected beats</button>
          <span className="dim">AudioLeadIn only adds silence before the song in osu!; it moves no time in the file.</span>
        </div>
      </section>

      <section>
        <h3>Audio offset</h3>
        <p className="dim">osu! time = song time as HSAssist plays it + this offset. It lines the beatmap's grid up with what you hear
          here, and the export adds it back so hits land on the beatmap's objects.</p>
        <div className="hs-row">
          {[-5, -1].map(d => <button key={d} onClick={() => edit({ audioOffsetMs: round(draft.audioOffsetMs + d, 1) })}>{d}</button>)}
          <input type="number" step={0.5} value={draft.audioOffsetMs} style={{ width: 90 }}
                 onChange={e => edit({ audioOffsetMs: Number(e.target.value) || 0 })} /> ms
          {[1, 5].map(d => <button key={d} onClick={() => edit({ audioOffsetMs: round(draft.audioOffsetMs + d, 1) })}>+{d}</button>)}
          {scores?.suggestedOffsetMs != null && scores.suggestedOffsetMs !== draft.audioOffsetMs &&
            <button onClick={() => edit({ audioOffsetMs: scores.suggestedOffsetMs! })}>Use the suggestion ({scores.suggestedOffsetMs} ms)</button>}
        </div>
      </section>

      <section>
        <h3>Red lines</h3>
        <table className="hs-table">
          <thead><tr><th /><th>Offset (ms)</th><th>BPM</th><th>Meter</th><th /></tr></thead>
          <tbody>
            {lines.map((l, i) => (
              <tr key={i} className={i === selected ? 'on' : ''} onClick={() => setSelected(i)}>
                <td><input type="radio" checked={i === selected} onChange={() => setSelected(i)} /></td>
                <td><input type="number" step={1} value={round(l.offsetMs, 3)} style={{ width: 110 }}
                           onChange={e => editLine(i, { offsetMs: Number(e.target.value) })} /></td>
                <td><input type="number" step={0.01} value={round(60000 / l.msPerBeat, 3)} style={{ width: 90 }}
                           onChange={e => { const bpm = Number(e.target.value); if (bpm > 0) editLine(i, { msPerBeat: 60000 / bpm }) }} /></td>
                <td><input type="number" min={1} max={16} value={l.meter} style={{ width: 50 }}
                           onChange={e => editLine(i, { meter: Math.max(1, Math.round(Number(e.target.value))) })} /></td>
                <td><button disabled={lines.length < 2} onClick={() => { edit({ redLines: lines.filter((_, j) => j !== i) }); setSelected(0) }}>Remove</button></td>
              </tr>
            ))}
          </tbody>
        </table>
        <div className="hs-row">
          <button onClick={() => {
            const at = Math.round(osuNow)
            const next = [...lines, { offsetMs: at, msPerBeat: line.msPerBeat, meter: line.meter }].sort((a, b) => a.offsetMs - b.offsetMs)
            edit({ redLines: next }); setSelected(next.findIndex(l => l.offsetMs === at))
          }}>Add a red line at the playhead ({Math.round(osuNow)} ms)</button>
        </div>
      </section>

      <section>
        <h3>Tap to sync</h3>
        <div className="hs-row">
          <button onClick={() => engine.playing ? engine.stop() : void engine.play(engine.position)}>{engine.playing ? 'Stop' : 'Play'}</button>
          <button className="primary" onClick={tap}>Tap (T)</button>
          <button disabled={taps.length === 0} onClick={() => setTaps([])}>Clear taps</button>
          <span className="dim">{taps.length} taps{fit && <>: {round(fit.bpm, 2)} BPM</>}</span>
        </div>
        {fit && line && <div className="hs-row">
          <button onClick={() => editLine(selected, { msPerBeat: 60000 / fit.bpm })}>Set the selected red line to {round(fit.bpm, 2)} BPM</button>
          <button onClick={() => {
            const phase = fit.first * 1000 + draft.audioOffsetMs
            const beats = Math.round((line.offsetMs - phase) / fit.msPerBeat)
            editLine(selected, { offsetMs: round(phase + beats * fit.msPerBeat, 1) })
          }}>Move its offset onto the taps</button>
        </div>}
      </section>

      <section>
        <div className="hs-row">
          <button className="primary" disabled={busy || !dirty}
                  onClick={() => void run(() => timingApi.save(draft), 'Timing applied; hits snapped again.')}>Apply timing</button>
          <button disabled={busy || !dirty} onClick={() => { setDraft(view.timing); setScores(view.scores) }}>Discard changes</button>
          <span className="dim">Applying snaps every hit to the new grid. Section bar numbers follow the new bars.</span>
        </div>
      </section>
    </div>
  )
}

const fileNameOf = (path: string) => path.replace(/^.*[\\/]/, '')

/** A straight line through the taps: beat length from the slope, phase from the intercept (audio seconds). */
function tapFit(taps: number[]): { bpm: number; msPerBeat: number; first: number } | null {
  if (taps.length < 4) return null
  const n = taps.length
  const xs = taps.map((_, i) => i)
  const mx = (n - 1) / 2
  const my = taps.reduce((a, b) => a + b, 0) / n
  let num = 0, den = 0
  for (let i = 0; i < n; i++) { num += (xs[i] - mx) * (taps[i] - my); den += (xs[i] - mx) ** 2 }
  const slope = num / den
  if (!(slope > 0.15 && slope < 2)) return null      // 30 to 400 BPM
  return { bpm: 60 / slope, msPerBeat: slope * 1000, first: my - slope * mx }
}
