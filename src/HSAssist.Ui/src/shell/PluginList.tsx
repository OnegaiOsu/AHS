import { Fragment, useEffect, useMemo, useState } from 'react'
import { api, fileName, type PluginEntry, type PluginsView } from '../api'
import { chains, NATIVE_DEVICES } from '../chains'
import { DEVICE_DRAG } from './DeviceChain'
import { layout } from '../layout'
import type { Notify } from '../toast'

/**
 * The browser's Plug-ins: the VST3 plug-ins found in the Settings folders, by vendor, with a search.
 * The first visit scans the folders (in the plug-in host, so a plug-in that crashes is only listed
 * as failed); later visits read the cache, and Rescan picks up new and changed plug-ins.
 */
export function PluginList({ lane, laneLabel, onError }: { lane: string | null; laneLabel: string; onError: Notify }) {
  const [view, setView] = useState<PluginsView | null>(null)
  const [query, setQuery] = useState('')
  const [showFailed, setShowFailed] = useState(false)
  const [adding, setAdding] = useState<string | null>(null)
  const addBuiltIn = (d: { path: string; name: string }) => {
    if (!lane) return
    chains.add(lane, d.path, '')
      .then(() => { onError(`${d.name} added to ${laneLabel}.`, { kind: 'done' }); layout.set(l => ({ regions: { ...l.regions, detail: true }, detailView: 'device' })) })
      .catch(e => onError((e as Error).message))
  }
  const add = (p: PluginEntry) => {
    if (!lane) return
    setAdding(p.path + p.classId)
    ;(p.isInstrument ? chains.setInstrument(lane, p.path, p.classId) : chains.add(lane, p.path, p.classId))
      .then(() => {
        onError(p.isInstrument ? `${p.name} now plays ${laneLabel}.` : `${p.name} added to ${laneLabel}.`, { kind: 'done' })
        layout.set(l => ({ regions: { ...l.regions, detail: true }, detailView: 'device' }))
      })
      .catch(e => onError((e as Error).message))
      .finally(() => setAdding(null))
  }

  useEffect(() => {
    let live = true
    api.plugins().then(v => {
      if (!live) return
      setView(v)
      if (v.modules === 0 && !v.scan.running && v.hostFound) api.scanPlugins(false).then(next => { if (live) setView(next) }).catch(e => onError((e as Error).message))
    }).catch(e => onError((e as Error).message))
    return () => { live = false }
  }, [onError])
  // While a scan runs, follow its progress.
  const running = view?.scan.running ?? false
  useEffect(() => {
    if (!running) return
    const id = window.setInterval(() => void api.plugins().then(setView).catch(() => { /* next tick */ }), 500)
    return () => window.clearInterval(id)
  }, [running])

  const groups = useMemo(() => {
    const q = query.trim().toLowerCase()
    const shown = (view?.plugins ?? []).filter(p => !q || `${p.name} ${p.vendor} ${p.subCategories}`.toLowerCase().includes(q))
    const byVendor = new Map<string, typeof shown>()
    for (const p of shown) byVendor.set(p.vendor || 'Unknown vendor', [...(byVendor.get(p.vendor || 'Unknown vendor') ?? []), p])
    return [...byVendor.entries()]
  }, [view, query])

  if (!view) return <p className="dim browser-hint">Loading plug-ins…</p>
  const progress = view.scan.progress
  return <>
    <div className="browser-search">
      <input placeholder="Search plug-ins" value={query} onChange={e => setQuery(e.target.value)} />
    </div>
    <div className="plugin-scan dim">
      {running && progress
        ? <span title={progress.current ?? ''}>Scanning {progress.done} of {progress.total}{progress.current ? `: ${fileName(progress.current)}` : ''}</span>
        : <span title={view.folders.join('\n')}>{view.plugins.length} plug-ins in {view.modules} files</span>}
      <button disabled={running || !view.hostFound} onClick={e => void api.scanPlugins(e.shiftKey).then(setView).catch(err => onError((err as Error).message))}
              title="Look for new and changed plug-ins (Shift+click: load every plug-in again)">Rescan</button>
    </div>
    {!view.hostFound && <p className="warn-text browser-hint">The plug-in host is not built next to the server.</p>}
    {view.scan.error && <p className="warn-text browser-hint">{view.scan.error}</p>}
    <ul className="browser-list">
      {/* The built-in devices are plug-ins too, as far as a lane is concerned (Devices lists them as well). */}
      {NATIVE_DEVICES.filter(d => !query.trim() || d.name.toLowerCase().includes(query.trim().toLowerCase())).length > 0 && <li className="browser-heading">Built-in (HSAssist)</li>}
      {NATIVE_DEVICES.filter(d => !query.trim() || d.name.toLowerCase().includes(query.trim().toLowerCase())).map(d => (
        <li key={d.path} className="plugin-row" onDoubleClick={() => addBuiltIn(d)} title={`${d.description}\nDouble-click or + to add it to ${laneLabel}, or drag it onto the device view`}
            draggable onDragStart={e => e.dataTransfer.setData(DEVICE_DRAG, JSON.stringify({ path: d.path, classId: '', name: d.name }))}>
          <span>{d.name}</span><span className="dim">effect</span>
          <button className="plugin-add" disabled={!lane} onClick={() => addBuiltIn(d)} title={`Add to ${laneLabel}'s chain`}>+</button>
        </li>))}
      {groups.map(([vendor, plugins]) => <Fragment key={vendor}>
        <li className="browser-heading">{vendor}</li>
        {plugins.map(p => (
          <li key={`${p.path}|${p.classId}`} className="plugin-row" onDoubleClick={() => add(p)}
              draggable onDragStart={e => e.dataTransfer.setData(DEVICE_DRAG, JSON.stringify({ path: p.path, classId: p.classId, name: p.name, isInstrument: p.isInstrument }))}
              title={`${p.name} ${p.version}\n${p.subCategories}\n${p.path}${p.isInstrument ? `\nDouble-click or + to let it play ${laneLabel}` : `\nDouble-click or + to add it to ${laneLabel}, or drag it onto the device view`}`}>
            <span>{p.name}</span>
            {p.isInstrument && <span className="dim">instrument</span>}
            {adding === p.path + p.classId ? <span className="dim">adding…</span>
              : <button className="plugin-add" disabled={!lane || adding !== null} onClick={() => add(p)}
                        title={p.isInstrument ? `Let it play ${laneLabel} (its note instead of the sample)` : `Add to ${laneLabel}'s chain`}>+</button>}
          </li>))}
      </Fragment>)}
      {groups.length === 0 && <li className="dim">{view.plugins.length === 0 ? 'No VST3 plug-ins found yet.' : 'No plug-ins match.'}</li>}
      {view.failed.length > 0 && <li className="browser-heading" onClick={() => setShowFailed(s => !s)} style={{ cursor: 'pointer' }}
                                      title="Plug-ins that failed to load in the scan">{showFailed ? '▾' : '▸'} {view.failed.length} could not be loaded</li>}
      {showFailed && view.failed.map(f => <li key={f.path} title={f.error}><span>{fileName(f.path)}</span><span className="dim">{f.error}</span></li>)}
    </ul>
  </>
}
