import { useCallback, useEffect, useState } from 'react'
import { fileName } from './api'
import {
  MODES, osuApi, type Backup, type DryRun, type OsuDifficulty, type OsuHitsound, type OsuSampleSet,
  type OsuSettings, type OsuView,
} from './osuApi'
import type { Notify } from './toast'
import './hitsounds.css'

const SETS: OsuSampleSet[] = ['Normal', 'Soft', 'Drum']
const SOUNDS: OsuHitsound[] = ['Normal', 'Whistle', 'Finish', 'Clap']
const SOUND_LABEL: Record<OsuHitsound, string> = { Normal: 'hitnormal', Whistle: 'whistle', Finish: 'finish', Clap: 'clap' }

/**
 * The osu! export screen: pick a mapset and its difficulties, give each lane an osu! sample set and
 * slot, run a dry run on copies (nothing in the mapset changes), read the warnings, then write.
 * Every write backs up the files it replaces first, and a backup can be restored here.
 */
export function Hitsounds({ onError }: { onError: Notify }) {
  const [view, setView] = useState<OsuView | null>(null)
  const [difficulties, setDifficulties] = useState<OsuDifficulty[]>([])
  const [query, setQuery] = useState('')
  const [found, setFound] = useState<{ folder: string; name: string }[]>([])
  const [dryRun, setDryRun] = useState<DryRun | null>(null)
  const [busy, setBusy] = useState<'dry-run' | 'write' | null>(null)
  const [backups, setBackups] = useState<Backup[]>([])

  useEffect(() => { osuApi.view().then(setView).catch(e => onError((e as Error).message)) }, [onError])
  const mapset = view?.settings.mapsetFolder ?? null
  useEffect(() => {
    if (!mapset) return
    osuApi.difficulties(mapset).then(setDifficulties).catch(e => onError((e as Error).message))
  }, [mapset, onError])
  const refreshBackups = useCallback(() => { osuApi.backups().then(setBackups).catch(() => setBackups([])) }, [])
  useEffect(refreshBackups, [refreshBackups])

  // Any change to the settings makes the last dry run stale: it has to be run again before writing.
  const update = async (change: Partial<OsuSettings>) => {
    if (!view) return
    try {
      setView(await osuApi.save({ ...view.settings, ...change }))
      setDryRun(null)
    } catch (e) {
      onError((e as Error).message)
    }
  }

  const search = async (text: string) => {
    setQuery(text)
    if (text.trim().length < 2) { setFound([]); return }
    try { setFound(await osuApi.mapsets(text)) } catch { setFound([]) }
  }

  const pickMapset = (folder: string) => {
    setFound([]); setQuery('')
    void update({ mapsetFolder: folder, difficulties: [], baseDifficulty: null })
  }

  const runDryRun = async () => {
    setBusy('dry-run')
    try { setDryRun(await osuApi.dryRun()) } catch (e) { onError((e as Error).message) } finally { setBusy(null) }
  }

  const write = async () => {
    if (!dryRun) return
    const count = dryRun.files.length
    if (!window.confirm(`Write ${count} files into ${fileName(dryRun.mapset)}?\n\nEvery file that is replaced or removed is backed up first, and Restore puts them back.`)) return
    setBusy('write')
    try {
      const result = await osuApi.write()
      setDryRun(null)
      refreshBackups()
      onError(`Written: ${result.created} new, ${result.replaced} replaced, ${result.removed} removed. Reload the mapset in osu! (F5 in song select, or reopen the editor).`,
              { kind: 'done', reveal: result.backupFolder })
    } catch (e) {
      onError((e as Error).message)
    } finally {
      setBusy(null)
    }
  }

  const restore = async (backup: Backup) => {
    if (!window.confirm(`Restore ${backup.mapset} to how it was before the write of ${new Date(backup.time).toLocaleString()}?`)) return
    try {
      await osuApi.restore(backup.folder)
      refreshBackups()
      setDryRun(null)
      onError('Restored from the backup.', { kind: 'done' })
    } catch (e) {
      onError((e as Error).message)
    }
  }

  if (!view) return <div className="hs"><p className="dim">Loading…</p></div>
  const s = view.settings
  const ticked = new Set(s.difficulties)
  const toggle = (name: string) => void update({
    difficulties: ticked.has(name) ? s.difficulties.filter(d => d !== name) : [...s.difficulties, name],
  })
  const totalHits = view.lanes.reduce((n, l) => n + l.hits, 0)
  const confirmedHits = view.lanes.reduce((n, l) => n + l.confirmed, 0)

  return (
    <div className="hs">
      <section>
        <h3>Mapset</h3>
        <div className="hs-row">
          <span className="mono">{mapset ?? 'None picked'}</span>
          {view.suggestedMapset && view.suggestedMapset !== mapset &&
            <button onClick={() => pickMapset(view.suggestedMapset!)} title={view.suggestedMapset}>Use the song's mapset</button>}
        </div>
        <div className="hs-row">
          <input type="text" value={query} placeholder={view.songsFolder ? `Search ${view.songsFolder}` : 'No osu! Songs folder found'}
                 onChange={e => void search(e.target.value)} />
        </div>
        {found.length > 0 && <ul className="hs-found">
          {found.map(m => <li key={m.folder}><button onClick={() => pickMapset(m.folder)}>{m.name}</button></li>)}
        </ul>}
      </section>

      {mapset && <section>
        <h3>Difficulties</h3>
        <p className="dim">Ticked difficulties get the hitsounds, matched by time. The base gives the hitsound difficulty its timing.</p>
        <table className="hs-table">
          <thead><tr><th /><th>Difficulty</th><th>Mode</th><th>Objects</th><th>Base</th><th>Notes</th></tr></thead>
          <tbody>
            {difficulties.map(d => {
              const usable = d.error === null && d.mode === 0
              return (
                <tr key={d.fileName} className={usable ? '' : 'off'}>
                  <td><input type="checkbox" disabled={!usable} checked={ticked.has(d.fileName)} onChange={() => toggle(d.fileName)} /></td>
                  <td>{d.version}</td>
                  <td>{d.mode >= 0 ? MODES[d.mode] ?? d.mode : '?'}</td>
                  <td className="mono">{d.objects}</td>
                  <td><input type="radio" name="base" disabled={!usable}
                             checked={(s.baseDifficulty ?? s.difficulties[0]) === d.fileName}
                             onChange={() => void update({ baseDifficulty: d.fileName })} /></td>
                  <td className="dim">{d.error ?? (d.mode !== 0 ? 'Other modes come later' : d.notes.join(' '))}</td>
                </tr>
              )
            })}
          </tbody>
        </table>
      </section>}

      <section>
        <h3>Lanes</h3>
        <p className="dim">{totalHits} hits, {confirmedHits} placed or confirmed by you. Lanes higher up win when two pick a sample set at the same moment.</p>
        <table className="hs-table">
          <thead><tr><th>Lane</th><th>Hits</th><th>Sample set</th><th>Slot</th><th>Sample</th></tr></thead>
          <tbody>
            {view.lanes.map(l => (
              <tr key={l.id}>
                <td><span className="swatch" style={{ background: `var(--lane-${l.type}, var(--lane-perc))` }} /> {l.name ?? l.id}</td>
                <td className="mono">{l.hits}<span className="dim"> ({l.confirmed} yours)</span></td>
                <td><select value={l.slot.set} onChange={e => void update({ slots: { ...s.slots, [l.id]: { ...l.slot, set: e.target.value as OsuSampleSet } } })}>
                  {SETS.map(x => <option key={x} value={x}>{x.toLowerCase()}</option>)}
                </select></td>
                <td><select value={l.slot.sound} onChange={e => void update({ slots: { ...s.slots, [l.id]: { ...l.slot, sound: e.target.value as OsuHitsound } } })}>
                  {SOUNDS.map(x => <option key={x} value={x}>{SOUND_LABEL[x]}</option>)}
                </select></td>
                <td className="dim" title={l.samples.join('\n')}>{l.samples.map(fileName).join(', ') || 'no sample'}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </section>

      <section>
        <h3>Options</h3>
        <label className="hs-option">
          <select value={s.mode} onChange={e => void update({ mode: e.target.value as OsuSettings['mode'], hitsOnNoObject: e.target.value === 'Smart' && s.hitsOnNoObject })}>
            <option value="Smart">Smart: only objects that get a hitsound change</option>
            <option value="OverwriteEverything">Overwrite everything: clear every object's hitsounds first</option>
          </select>
        </label>
        <label className="hs-option">
          <input type="checkbox" checked={s.hitsOnNoObject} disabled={s.mode !== 'Smart'} onChange={e => void update({ hitsOnNoObject: e.target.checked })} />
          Hits on no object sound through slider ticks and slider bodies (off: they are dropped; smart mode only)
        </label>
        <label className="hs-option">
          <input type="checkbox" checked={s.previewDifficulty} onChange={e => void update({ previewDifficulty: e.target.checked })} />
          Write the preview difficulty ("HSAssist preview": one object per sound, to hear every sound in the osu! editor)
        </label>
        <label className="hs-option">
          <input type="checkbox" checked={s.confirmedOnly} onChange={e => void update({ confirmedOnly: e.target.checked })} />
          Only hits I placed or confirmed
        </label>
        <label className="hs-option">
          Volume from hit velocity
          <select value={s.velocitySteps} onChange={e => void update({ velocitySteps: Number(e.target.value) })}>
            <option value={0}>Off: every hit at full volume (fewest files)</option>
            <option value={2}>2 steps</option>
            <option value={4}>4 steps (more custom indices and files)</option>
          </select>
        </label>
      </section>

      <section>
        <div className="hs-row">
          <button className="primary" disabled={busy !== null || !mapset || s.difficulties.length === 0} onClick={() => void runDryRun()}>
            {busy === 'dry-run' ? 'Working…' : 'Dry run'}</button>
          <span className="dim">Works everything out on copies in the project folder. Nothing in the mapset changes.</span>
        </div>
      </section>

      {dryRun && <DryRunReport run={dryRun} />}

      {dryRun && <section>
        <div className="hs-row">
          <button className="primary" disabled={busy !== null || dryRun.files.length === 0} onClick={() => void write()}>
            {busy === 'write' ? 'Writing…' : `Write ${dryRun.files.length} files into the mapset`}</button>
          <span className="dim">Backs up every file it replaces or removes first. Close the mapset in the osu! editor before writing.</span>
        </div>
      </section>}

      {backups.length > 0 && <section>
        <h3>Backups</h3>
        <table className="hs-table">
          <thead><tr><th>Written</th><th>Mapset</th><th>Files</th><th /></tr></thead>
          <tbody>
            {backups.map(b => (
              <tr key={b.folder}>
                <td>{new Date(b.time).toLocaleString()}</td>
                <td>{b.mapset}</td>
                <td className="mono">{b.created} new, {b.replaced} replaced, {b.removed} removed</td>
                <td>{b.restored ? <span className="dim">restored</span>
                  : <button onClick={() => void restore(b)}>Restore</button>}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </section>}
    </div>
  )
}

function DryRunReport({ run }: { run: DryRun }) {
  const e = run.export
  const count = (action: string) => run.files.filter(f => f.action === action).length
  return (
    <section className="hs-report">
      <h3>Dry run</h3>
      <div className="hs-stats">
        <div><b className="mono">{e.hitsPlaced}/{e.hits}</b><span className="dim">hits placed</span></div>
        <div><b className="mono">{e.moments}</b><span className="dim">moments</span></div>
        <div><b className="mono">{e.customIndices}</b><span className="dim">custom indices</span></div>
        <div><b className="mono">{e.sampleFiles.length}</b><span className="dim">hitsound files</span></div>
        <div><b className="mono">{count('new')}/{count('replace')}/{count('remove')}</b><span className="dim">new / replaced / removed</span></div>
      </div>
      {e.skinFallbacks.length > 0 && <p className="dim">
        Moments with no hitnormal lane play the skin's hitnormal ({e.skinFallbacks.length} names, such as {e.skinFallbacks.slice(0, 3).join(', ')}).</p>}

      {run.warnings.length > 0 && <>
        <h4>Warnings ({run.warnings.length})</h4>
        <ul className="hs-warnings">
          {run.warnings.map((w, i) => <li key={i}><span className="hs-code">{w.code}</span>{w.text}</li>)}
        </ul>
      </>}

      <h4>Difficulties</h4>
      <table className="hs-table">
        <thead><tr><th>Difficulty</th><th>Matched</th><th>Dropped</th><th>Objects changed</th><th>Own hitsounds changed</th><th>Written</th></tr></thead>
        <tbody>
          {run.difficulties.map(d => (
            <tr key={d.fileName} className={d.willWrite ? '' : 'off'}>
              <td>{d.version}</td>
              <td className="mono">{d.matched}/{d.sourceHits}</td>
              <td className="mono">{d.unmatched}</td>
              <td className="mono">{d.objectsChanged}</td>
              <td className="mono">{d.objectsWithOwnHitsoundsChanged}{d.objectsCleared > 0 && <span className="dim"> ({d.objectsCleared} cleared)</span>}</td>
              <td>{d.error ? <span className="error">{d.error}</span> : !d.timingSafe ? <span className="error">No: timing would change</span>
                : d.willWrite ? 'Yes' : <span className="dim">No change</span>}</td>
            </tr>
          ))}
        </tbody>
      </table>
      {run.difficulties.filter(d => d.diffPreview.length > 0).map(d => (
        <details key={d.fileName}>
          <summary>{d.version}: lines that change ({Object.entries(d.changedLines).map(([section, [r, a]]) => `${section} −${r} +${a}`).join(', ')})</summary>
          <pre className="hs-diff">{d.diffPreview.join('\n')}</pre>
        </details>
      ))}

      <details>
        <summary>Files ({run.files.length})</summary>
        <ul className="hs-files">
          {run.files.map(f => <li key={f.action + f.name}><span className={`hs-action ${f.action}`}>{f.action}</span> {f.name} <span className="dim">{f.kind}</span></li>)}
        </ul>
      </details>
      <details>
        <summary>Layers ({run.layers.length})</summary>
        <ul className="hs-files">
          {run.layers.map(l => <li key={l.name + l.volume}>{l.name} <span className="dim">{l.sampleSet.toLowerCase()} {SOUND_LABEL[l.hitsound]}, volume {Math.round(l.volume * 100)} %, {l.hits} hits</span></li>)}
        </ul>
      </details>
    </section>
  )
}
