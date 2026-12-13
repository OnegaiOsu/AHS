// Types and calls for HSAssist.Server's local API.

export type Stage = { name: string; fraction: number; detail: string | null; seconds: number; done: boolean }
export type Job = { audioPath: string; stages: Stage[]; finished: boolean; error: string | null; seconds: number }

/** A named part of the song, shown on the timeline (sections no longer hold samples). */
export type SectionEntry = { name: string; firstBar: number; lastBar: number }

export type Hit = {
  lane: string
  sampleLane: string
  time: number
  output: number
  velocity: number
  flag: string | null
  sample: string | null
  silent: boolean
}

export type RankedSample = { path: string; name: string; seconds: number; distance: number }

export type Project = {
  song: { path: string; name: string; folder: string; duration: number; outDir: string }
  grid: { beatsPerBar: number; beatTimes: number[] }
  sections: SectionEntry[]
  plan: { name: string; start: number; end: number }[]
  lanes: string[]
  /** What each lane plays for the whole song: the user's pick (auto: a pick from before picks were the user's). */
  laneSamples: Record<string, { files: string[]; auto: boolean }>
  history: { undo: string | null; redo: string | null }
  /** The project's lanes in order: a type (kick, ..., perc), and optionally the user's name and MIDI note. */
  instruments: Instrument[]
  /** The kit stems the song was split into (kick, snare, hh, toms, crash, ride). */
  stems: string[]
  /** Where the song was imported from (the project keeps its own copy). */
  source: string | null
  levels: Record<string, number> | null
  hits: Hit[]
}

/** A lane's sample box: where its sample starts and ends (ms; end 0 = the file's end) and its gain. */
export type ClipTrim = { startMs: number; endMs: number; gainDb: number }

export type Instrument = { id: string; type: string; name: string | null; note: number | null }

export type SavedProject = { folder: string; song: string; name: string; source: string | null; instruments: string[] | null; saved: string }

export type Gpu = { name: string; usedMiB: number; totalMiB: number; utilizationPercent: number }
export type Status = { gpu: Gpu | null; library: { roots: string[]; samples: number }; open: boolean }
export type Sample = { path: string; name: string; folder: string; tags: string[] }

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
  return response.status === 204 ? (undefined as T) : (await response.json()) as T
}

export const api = {
  status: () => call<Status>('GET', '/api/status'),
  open: (path: string) => call<Job>('POST', '/api/open', { path }),
  /** A new project: the song is copied into the app's project folder (the original stays put). */
  newProject: (path: string) => call<Job>('POST', '/api/projects/new', { path }),
  openProject: (folder: string) => call<Job>('POST', '/api/projects/open', { folder }),
  addInstrument: (type: string) => call<Project>('POST', `/api/instruments/${type}`),
  /** A lane for any other sound (shaker, cowbell, FX): its own name and MIDI note. */
  addCustomInstrument: (name: string, note: number | null) => call<Project>('POST', '/api/instruments', { type: 'perc', name, note }),
  duplicateInstrument: (id: string) => call<Project>('POST', `/api/instruments/${id}/duplicate`),
  setInstrument: (id: string, name: string | null, note: number | null) => call<Project>('PUT', `/api/instruments/${id}`, { name, note }),
  removeInstrument: (lane: string) => call<Project>('DELETE', `/api/instruments/${lane}`),
  reveal: (path: string) => call<void>('POST', '/api/reveal', { path }),
  /** Browser fallback for Browse and drag-and-drop: the file's bytes become the project's copy. */
  uploadProject: async (file: File) => {
    const response = await fetch(`/api/projects/upload?name=${encodeURIComponent(file.name)}`, { method: 'POST', body: file })
    if (!response.ok) throw new Error((await response.json().catch(() => null))?.error ?? `${response.status} ${response.statusText}`)
    return (await response.json()) as Job
  },
  job: () => call<Job | undefined>('GET', '/api/job'),
  project: () => call<Project>('GET', '/api/project'),
  setSections: (sections: SectionEntry[]) => call<Project>('PUT', '/api/sections', sections),
  /** The lane's samples for the whole song; [] clears the pick. */
  setLaneSamples: (lane: string, files: string[]) => call<Project>('PUT', `/api/lanes/${lane}/samples`, { files }),
  undo: () => call<Project>('POST', '/api/undo'),
  redo: () => call<Project>('POST', '/api/redo'),
  setLevels: (levels: Record<string, number>) => call<void>('PUT', '/api/levels', levels),
  projects: () => call<SavedProject[]>('GET', '/api/projects'),
  addHit: (lane: string, time: number) => call<Project>('POST', '/api/hits/add', { lane, time }),
  rejectHit: (lane: string, time: number) => call<Project>('POST', '/api/hits/reject', { lane, time }),
  moveHit: (lane: string, from: number, to: number) => call<Project>('POST', '/api/hits/move', { lane, from, to }),
  /** Several hits at once, one undo step (draw mode). */
  addHits: (lane: string, times: number[]) => call<Project>('POST', '/api/hits/add-many', { lane, times }),
  /** Moves a lane's hits in [start, end) onto a grid of `division` slots per beat, one undo step. */
  /** Pastes hits (times in song seconds) over [start, end) of each lane; with `from` that range is emptied first (a move). One undo step. */
  pasteHits: (lanes: Record<string, number[]>, start: number, end: number, from?: { start: number; end: number }) =>
    call<Project>('POST', '/api/hits/paste', { lanes, start, end, fromStart: from?.start ?? null, fromEnd: from?.end ?? null }),
  /** Removes every hit of the lanes in [start, end). One undo step. */
  deleteHits: (lanes: string[], start: number, end: number) => call<Project>('POST', '/api/hits/delete-range', { lanes, start, end }),
  quantise: (lane: string, start: number, end: number, division: number) => call<Project>('POST', '/api/hits/quantise', { lane, start, end, division }),
  /** Each lane's sample box: start and end in ms (0 = the sample's end) and gain in dB. */
  clips: () => call<Record<string, ClipTrim>>('GET', '/api/clips'),
  setClip: (lane: string, trim: ClipTrim) => call<Record<string, ClipTrim>>('PUT', `/api/clips/${encodeURIComponent(lane)}`, trim),
  exportMidi: () => call<{ path: string }>('POST', '/api/export'),
  exportMp3: (mix: { mode: string; song: number; drums: number; lanes: Record<string, number>; muted: string[] }) =>
    call<{ path: string; limitedDb: number }>('POST', '/api/export/mp3', mix),
  /** Min/max peaks of the song, or of a stem ("drums", "kit_kick", ...). */
  waveform: (bins: number, name?: string) => call<{ min: number[]; max: number[]; duration: number }>('GET', `/api/waveform?bins=${bins}${name ? `&name=${encodeURIComponent(name)}` : ''}`),
  library: (query: string) => call<Sample[]>('GET', `/api/library?q=${encodeURIComponent(query)}`),
  sampleUrl: (path: string) => `/api/sample?path=${encodeURIComponent(path)}`,
  /** Writes the open project's files now (File > Save). */
  save: () => call<{ saved: string }>('POST', '/api/project/save'),
  /** Copies the open project to a new folder under that name and opens the copy (File > Save As). */
  saveAs: (name: string) => call<Job>('POST', '/api/projects/save-as', { name }),
  plugins: () => call<PluginsView>('GET', '/api/plugins'),
  /** Scans the VST3 folders in the background: new and changed plug-ins only, or all of them (full). */
  scanPlugins: (full: boolean) => call<PluginsView>('POST', `/api/plugins/scan?full=${full}`),
  settings: () => call<SettingsView>('GET', '/api/settings'),
  audioDevices: () => call<AudioDevices>('GET', '/api/audio-devices'),
  setSettings: (settings: AppSettings) => call<SettingsView>('PUT', '/api/settings', settings),
}

/** The app's own settings (Settings dialog), kept in the app data folder (HSAssist/settings.json). */
export type AppSettings = { osuSongsFolder: string | null; sampleFolders: string[]; vst3Folders: string[]; tailCapSeconds: number
  audioDriver: 'wasapi' | 'wasapi-exclusive' | 'asio'; audioDevice: string; audioLatencyMs: number
  /** Who plays the arrangement: the browser (system output) or the app's own output above. */
  playback: 'browser' | 'native' }
export type AudioDevices = { wasapi: string[]; asio: string[]; defaultWasapi: string }
export type SettingsView = { settings: AppSettings; file: string; vst3Search: string[] }

/** The file name of a Windows or POSIX path. */
export const fileName = (path: string) => path.replace(/^.*[\\/]/, '')

/** Grid helpers: beat n of the grid is BeatTimes[n]; bar b (1-based) starts at beat (b - 1) * beatsPerBar. */
export function timeAtBeat(beats: number[], position: number): number {
  if (position <= 0) return beats[0] + position * (beats[1] - beats[0])
  const last = beats.length - 1
  if (position >= last) return beats[last] + (position - last) * (beats[last] - beats[last - 1])
  const i = Math.floor(position)
  return beats[i] + (position - i) * (beats[i + 1] - beats[i])
}

export function beatAtTime(beats: number[], time: number): number {
  if (time <= beats[0]) return (time - beats[0]) / (beats[1] - beats[0])
  const last = beats.length - 1
  if (time >= beats[last]) return last + (time - beats[last]) / (beats[last] - beats[last - 1])
  let lo = 0, hi = last
  while (hi - lo > 1) {
    const mid = (lo + hi) >> 1
    if (beats[mid] <= time) lo = mid; else hi = mid
  }
  return lo + (time - beats[lo]) / (beats[hi] - beats[lo])
}

export const barStart = (p: Project, bar: number) => timeAtBeat(p.grid.beatTimes, (bar - 1) * p.grid.beatsPerBar)
export const barAt = (p: Project, time: number) => Math.floor(beatAtTime(p.grid.beatTimes, time) / p.grid.beatsPerBar) + 1

export type PluginEntry = { path: string; classId: string; name: string; vendor: string; version: string; category: string
  subCategories: string; isInstrument: boolean; isEffect: boolean }
export type PluginsView = {
  folders: string[]; cacheFile: string; hostFound: boolean; modules: number
  failed: { path: string; error: string }[]
  plugins: PluginEntry[]
  scan: { running: boolean; progress: { done: number; total: number; current: string | null; reused: number; failed: number } | null; error: string | null }
}
