import { useEffect, useRef, useState, type ReactNode } from 'react'
import { api, type AppSettings, type AudioDevices, type SettingsView } from '../api'
import { Hitsounds } from '../Hitsounds'
import { SHORTCUTS, type Shortcut } from '../shortcuts'
import type { Notify } from '../toast'

/**
 * A modal dialog over the window: Esc or the backdrop closes it, focus moves into it when it opens
 * and back to where it was when it closes.
 */
export function Dialog({ title, onClose, wide, children, actions }: {
  title: string; onClose: () => void; wide?: boolean; children: ReactNode; actions?: ReactNode
}) {
  const box = useRef<HTMLDivElement>(null)
  useEffect(() => {
    const before = document.activeElement as HTMLElement | null
    const first = box.current?.querySelector<HTMLElement>('input, select, textarea, button:not(.dialog-close)')
    ;(first ?? box.current)?.focus()
    const onKey = (e: KeyboardEvent) => { if (e.key === 'Escape') { e.stopPropagation(); onClose() } }
    window.addEventListener('keydown', onKey, true)
    return () => { window.removeEventListener('keydown', onKey, true); before?.focus() }
  }, [onClose])
  return (
    <div className="dialog-backdrop" onPointerDown={e => { if (e.target === e.currentTarget) onClose() }}>
      <div className={`dialog${wide ? ' wide' : ''}`} role="dialog" aria-modal="true" aria-label={title} ref={box} tabIndex={-1}>
        <div className="dialog-title">
          <span>{title}</span>
          <button className="dialog-close" onClick={onClose} title="Close (Esc)">✕</button>
        </div>
        <div className="dialog-body">{children}</div>
        {actions && <div className="dialog-actions">{actions}</div>}
      </div>
    </div>
  )
}

/** Export to osu! (Ctrl+Shift+R): the hitsound export, applying to a mapset, and its warnings. */
export function ExportDialog({ onClose, onError }: { onClose: () => void; onError: Notify }) {
  return <Dialog title="Export to osu!" onClose={onClose} wide><Hitsounds onError={onError} /></Dialog>
}

/** File > Save As: a new project folder under this name, which becomes the open project. */
export function SaveAsDialog({ current, onClose, onSave }: {
  current: string; onClose: () => void; onSave: (name: string) => Promise<void>
}) {
  const [name, setName] = useState(`${current} (copy)`)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const bad = /[<>:"/\\|?*]/.test(name)
  const save = async () => {
    setBusy(true); setError(null)
    try { await onSave(name.trim()) } catch (e) { setError((e as Error).message); setBusy(false) }
  }
  return (
    <Dialog title="Save project as" onClose={onClose} actions={<>
      <button onClick={onClose}>Cancel</button>
      <button className="primary" disabled={busy || bad || name.trim().length === 0} onClick={() => void save()}>{busy ? 'Saving…' : 'Save copy'}</button>
    </>}>
      <label className="field">
        <span>Name</span>
        <input value={name} onChange={e => setName(e.target.value)} onKeyDown={e => { if (e.key === 'Enter' && !bad) void save() }} autoFocus />
      </label>
      <p className="dim">The project is copied to a new folder under this name, and the copy becomes the open project. The original stays as it was last saved.
        Exported osu! files and bounces are not copied; they are made again on the next export.</p>
      {bad && <p className="warn-text">A name can't contain &lt; &gt; : " / \ | ? or *.</p>}
      {error && <p className="error-text">{error}</p>}
    </Dialog>
  )
}

const lines = (text: string) => text.split(/\r?\n/).map(l => l.trim().replace(/^"|"$/g, '')).filter(l => l.length > 0)

/** Settings (Ctrl+,): the app's folders and the plug-in render's tail cap, saved for every project. */
export function SettingsDialog({ onClose, onError, onSaved }: { onClose: () => void; onError: Notify; onSaved: (settings: AppSettings) => void }) {
  const [view, setView] = useState<SettingsView | null>(null)
  const [songs, setSongs] = useState('')
  const [samples, setSamples] = useState('')
  const [vst3, setVst3] = useState('')
  const [tail, setTail] = useState(5)
  const [output, setOutput] = useState<Pick<AppSettings, 'audioDriver' | 'audioDevice' | 'audioLatencyMs' | 'playback'>>({ audioDriver: 'wasapi', audioDevice: '', audioLatencyMs: 30, playback: 'browser' })
  const [devices, setDevices] = useState<AudioDevices | null>(null)
  const [devicesError, setDevicesError] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [saved, setSaved] = useState(false)
  useEffect(() => {
    api.settings().then(v => {
      setView(v)
      setSongs(v.settings.osuSongsFolder ?? '')
      setSamples(v.settings.sampleFolders.join('\n'))
      setVst3(v.settings.vst3Folders.join('\n'))
      setTail(v.settings.tailCapSeconds)
      setOutput({ audioDriver: v.settings.audioDriver ?? 'wasapi', audioDevice: v.settings.audioDevice ?? '', audioLatencyMs: v.settings.audioLatencyMs ?? 30, playback: v.settings.playback ?? 'browser' })
    }).catch(e => onError((e as Error).message))
    api.audioDevices().then(setDevices).catch(e => setDevicesError((e as Error).message))
  }, [onError])
  const names = output.audioDriver === 'asio' ? devices?.asio ?? [] : devices?.wasapi ?? []
  const before = view?.settings.sampleFolders.join('\n') ?? ''
  const save = async () => {
    const settings: AppSettings = { osuSongsFolder: songs.trim().replace(/^"|"$/g, '') || null, sampleFolders: lines(samples), vst3Folders: lines(vst3), tailCapSeconds: tail, ...output }
    setError(null)
    try { const next = await api.setSettings(settings); setView(next); setSaved(true); onSaved(next.settings) } catch (e) { setError((e as Error).message) }
  }
  return (
    <Dialog title="Settings" onClose={onClose} actions={<>
      {saved && <span className="dim">Saved.</span>}
      <button onClick={onClose}>Close</button>
      <button className="primary" disabled={!view} onClick={() => void save()}>Save</button>
    </>}>
      {!view ? <p className="dim">Loading…</p> : <div className="settings">
        <label className="field">
          <span>osu! Songs folder</span>
          <input value={songs} onChange={e => { setSongs(e.target.value); setSaved(false) }} placeholder="Found from osu!'s own install when empty" />
          <small className="dim">Where mapsets are looked up for timing and export. A project's own choice wins over this.</small>
        </label>
        <label className="field">
          <span>Sample folders, one per line</span>
          <textarea rows={3} value={samples} onChange={e => { setSamples(e.target.value); setSaved(false) }} placeholder="The default library when empty" />
          <small className="dim">The browser's sample library. These folders are only read, never written to.
            {lines(samples).join('\n') !== before && ' Takes effect the next time the app starts.'}</small>
        </label>
        <label className="field">
          <span>VST3 folders, one per line</span>
          <textarea rows={2} value={vst3} onChange={e => { setVst3(e.target.value); setSaved(false) }} />
          <small className="dim">Searched for plug-ins: {view.vst3Search.join(', ') || 'none found yet'}.</small>
        </label>
        <label className="field inline">
          <span>Plug-in tail cap</span>
          <input type="number" min={0.25} max={30} step={0.25} value={tail} onChange={e => { setTail(Number(e.target.value)); setSaved(false) }} />
          <span className="dim">seconds a rendered sample may ring on after it ends (reverb and delay tails)</span>
        </label>
        <div className="field">
          <span>Audio output</span>
          <div className="output-row">
            <select value={output.audioDriver} onChange={e => { setOutput({ ...output, audioDriver: e.target.value as AppSettings['audioDriver'], audioDevice: '' }); setSaved(false) }}>
              <option value="wasapi">WASAPI (shared)</option>
              <option value="wasapi-exclusive">WASAPI (exclusive)</option>
              <option value="asio" disabled={devices !== null && devices.asio.length === 0}>ASIO{devices && devices.asio.length === 0 ? ' (no driver installed)' : ''}</option>
            </select>
            <select value={output.audioDevice} onChange={e => { setOutput({ ...output, audioDevice: e.target.value }); setSaved(false) }}>
              <option value="">{output.audioDriver === 'asio' ? 'First ASIO driver' : `Default${devices?.defaultWasapi ? ` (${devices.defaultWasapi})` : ''}`}</option>
              {names.map(n => <option key={n} value={n}>{n}</option>)}
            </select>
            {output.audioDriver !== 'asio' && <label className="inline-number" title="Output buffer: lower is quicker to respond, higher is safer from dropouts">
              <input type="number" min={3} max={200} value={output.audioLatencyMs} onChange={e => { setOutput({ ...output, audioLatencyMs: Number(e.target.value) }); setSaved(false) }} /> ms
            </label>}
          </div>
          <small className="dim">{devicesError ? `Could not list the devices: ${devicesError}`
            : 'Where a plug-in window\'s ▶ plays, and the arrangement when it plays here. ASIO uses the buffer size set in its own control panel.'}</small>
        </div>
        <label className="field">
          <span>Arrangement playback</span>
          <select value={output.playback} onChange={e => { setOutput({ ...output, playback: e.target.value as AppSettings['playback'] }); setSaved(false) }}>
            <option value="browser">Browser audio (the system's default output)</option>
            <option value="native">Live, on the audio output above (plug-ins heard as you play)</option>
          </select>
          <small className="dim">Live plays the song, stems, hits and click from the app on that output (an interface's ASIO driver too), every lane through its plug-ins: a knob turned, a parameter, a chain or an automation change is heard while it plays. The export still renders each hit on its own, as osu! plays it.</small>
        </label>
        <small className="dim mono">{view.file}</small>
      </div>}
      {error && <p className="error-text">{error}</p>}
    </Dialog>
  )
}

const SCOPES: { scope: Shortcut['scope']; label: string }[] = [
  { scope: 'app', label: 'Everywhere' },
  { scope: 'editor', label: 'Arrangement and clip view' },
  { scope: 'timing', label: 'Timing' },
  { scope: 'picker', label: 'Sample picker' },
]

/** ?: every key binding, grouped by where it applies, with a filter. */
export function KeysDialog({ onClose }: { onClose: () => void }) {
  const [filter, setFilter] = useState('')
  const q = filter.trim().toLowerCase()
  return (
    <Dialog title="Keyboard shortcuts" onClose={onClose} wide>
      <input className="keys-filter" placeholder="Filter" value={filter} onChange={e => setFilter(e.target.value)} />
      <div className="keys">
        {SCOPES.map(({ scope, label }) => {
          const rows = SHORTCUTS.filter(s => s.scope === scope && (!q || s.description.toLowerCase().includes(q) || s.keys.toLowerCase().includes(q)))
          return rows.length === 0 ? null : <section key={scope}>
            <h4>{label}</h4>
            {rows.map(s => <div key={s.id} className="key-row"><kbd>{s.keys}</kbd><span>{s.description}</span></div>)}
          </section>
        })}
      </div>
    </Dialog>
  )
}
