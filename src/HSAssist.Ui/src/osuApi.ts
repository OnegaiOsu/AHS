// Types and calls for the osu! export screen (HSAssist.Server's /api/osu routes).

export type OsuSampleSet = 'Normal' | 'Soft' | 'Drum'
export type OsuHitsound = 'Normal' | 'Whistle' | 'Finish' | 'Clap'
export type CopyMode = 'Smart' | 'OverwriteEverything'
export type Slot = { set: OsuSampleSet; sound: OsuHitsound }

export type OsuSettings = {
  songsFolder: string | null
  mapsetFolder: string | null
  difficulties: string[]
  baseDifficulty: string | null
  mode: CopyMode
  /** Hits that land on no object sound through slider ticks and bodies (smart mode only). */
  hitsOnNoObject: boolean
  previewDifficulty: boolean
  confirmedOnly: boolean
  /** 0: every hit at full volume. 2 or 4: volume steps from hit velocity (more files). */
  velocitySteps: number
  slots: Record<string, Slot>
}

export type OsuLane = {
  id: string; type: string; name: string | null
  hits: number; confirmed: number; samples: string[]
  slot: Slot; customSlot: boolean
}

export type OsuView = {
  settings: OsuSettings
  songsFolder: string | null
  suggestedMapset: string | null
  lanes: OsuLane[]
  backups: number
}

export type OsuDifficulty = { fileName: string; version: string; mode: number; objects: number; error: string | null; notes: string[] }

export type DifficultyPlan = {
  fileName: string; version: string; error: string | null; notes: string[]
  sourceHits: number; matched: number; unmatched: number
  objectsChanged: number; objectsCleared: number; objectsWithOwnHitsoundsChanged: number
  timingSafe: boolean
  /** Section to [removed, added] line counts. */
  changedLines: Record<string, [number, number]>
  diffPreview: string[]
  willWrite: boolean
}

export type DryRun = {
  layers: { name: string; sampleSet: OsuSampleSet; hitsound: OsuHitsound; volume: number; hits: number; sample: string }[]
  export: {
    moments: number; customIndices: number; indexChanges: number; sampleFiles: string[]
    hitsPlaced: number; hits: number; lookups: number; lookupsFound: number
    skinFallbacks: string[]; minVolume: number; maxIndex: number
  }
  preview: { file: string; objects: number; samples: number } | null
  difficulties: DifficultyPlan[]
  files: { name: string; action: 'new' | 'replace' | 'remove'; kind: string }[]
  warnings: { code: string; text: string }[]
  tickSamples: number
  mapset: string
}

export type WriteResult = { backupFolder: string; created: number; replaced: number; removed: number }
export type Backup = {
  folder: string; name: string; mapset: string; time: string
  created: number; replaced: number; removed: number; complete: boolean; restored: boolean
}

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

export const osuApi = {
  view: () => call<OsuView>('GET', '/api/osu'),
  save: (settings: OsuSettings) => call<OsuView>('PUT', '/api/osu/settings', settings),
  mapsets: (query: string) => call<{ folder: string; name: string }[]>('GET', `/api/osu/mapsets?q=${encodeURIComponent(query)}`),
  difficulties: (folder: string) => call<OsuDifficulty[]>('GET', `/api/osu/difficulties?folder=${encodeURIComponent(folder)}`),
  /** Works everything out on copies in the project folder; the mapset is not touched. */
  dryRun: () => call<DryRun>('POST', '/api/osu/dry-run'),
  /** Writes exactly the last dry run, after backing up every file it replaces or removes. */
  write: () => call<WriteResult>('POST', '/api/osu/write'),
  backups: () => call<Backup[]>('GET', '/api/osu/backups'),
  restore: (folder: string) => call<unknown>('POST', '/api/osu/restore', { folder }),
}

export const MODES = ['osu!', 'taiko', 'catch', 'mania']
