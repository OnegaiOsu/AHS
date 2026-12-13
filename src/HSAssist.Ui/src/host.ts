// The desktop window (WebView2) owns the UI size, so it stays the same across restarts and the
// timeline can use Ctrl+wheel for itself. In a plain browser (npm run dev) the browser's zoom does.
type WebView = {
  postMessage: (message: unknown) => void
  postMessageWithAdditionalObjects?: (message: unknown, objects: ArrayLike<File>) => void
  addEventListener: (type: 'message', listener: (e: { data: unknown }) => void) => void
  removeEventListener: (type: 'message', listener: (e: { data: unknown }) => void) => void
}

const webview = (window as unknown as { chrome?: { webview?: WebView } }).chrome?.webview

export const inDesktopApp = webview !== undefined

export const ZOOM_STEPS = [0.67, 0.75, 0.8, 0.9, 1, 1.1, 1.25, 1.5, 1.75, 2]

export function setUiZoom(zoom: number) {
  webview?.postMessage({ zoom })
}

/** Next UI size up or down from the current one. */
export function stepZoom(current: number, direction: 1 | -1) {
  const index = ZOOM_STEPS.findIndex(z => z >= current - 0.001)
  const at = index < 0 ? ZOOM_STEPS.length - 1 : index
  const exact = Math.abs(ZOOM_STEPS[at] - current) < 0.001
  const next = direction > 0 ? (exact ? at + 1 : at) : at - 1
  return ZOOM_STEPS[Math.max(0, Math.min(ZOOM_STEPS.length - 1, next))]
}

/** Calls back with the UI size whenever the window reports it; returns the unsubscribe. */
export function onUiZoom(callback: (zoom: number) => void) {
  if (!webview) return () => {}
  const listener = (e: { data: unknown }) => {
    const zoom = (e.data as { zoom?: unknown } | null)?.zoom
    if (typeof zoom === 'number') callback(zoom)
  }
  webview.addEventListener('message', listener)
  webview.postMessage({ getZoom: true })
  return () => webview.removeEventListener('message', listener)
}

/** Waits for the window's next message carrying `key`. */
function reply<T>(key: string): Promise<T | null> {
  return new Promise(resolve => {
    if (!webview) { resolve(null); return }
    const listener = (e: { data: unknown }) => {
      const data = e.data as Record<string, unknown> | null
      if (data && key in data) { webview.removeEventListener('message', listener); resolve(data[key] as T) }
    }
    webview.addEventListener('message', listener)
  })
}

/** Windows' own Open dialog (desktop app only): the chosen song's full path, or null. */
export async function browseForSong(): Promise<string | null> {
  if (!webview) return null
  const answer = reply<string | null>('browsed')
  webview.postMessage({ browse: true })
  return answer
}

/** Windows' Open dialog for a VST3 preset (desktop app); in a browser, a typed path. */
export async function browseForPreset(): Promise<string | null> {
  if (!webview) return window.prompt('Path of the .vstpreset file')?.trim().replace(/^"|"$/g, '') || null
  const answer = reply<string | null>('browsed')
  webview.postMessage({ browse: true, kind: 'preset' })
  return answer
}

/** Windows' Open dialog for a MIDI file (desktop app); in a browser, a typed path. */
export async function browseForMidi(): Promise<string | null> {
  if (!webview) return window.prompt('Path of the .mid file')?.trim().replace(/^"|"$/g, '') || null
  const answer = reply<string | null>('browsed')
  webview.postMessage({ browse: true, kind: 'midi' })
  return answer
}

/** Full paths of dropped files (desktop app only; a plain browser does not reveal them). */
export async function pathsOf(files: FileList): Promise<string[] | null> {
  if (!webview?.postMessageWithAdditionalObjects || files.length === 0) return null
  const answer = reply<string[]>('dropped')
  webview.postMessageWithAdditionalObjects({ dropped: true }, files)
  return answer
}
