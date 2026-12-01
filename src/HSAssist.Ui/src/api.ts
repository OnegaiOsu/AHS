// Types and calls for HSAssist.Server's local API.

export type Stage = { name: string; fraction: number; detail: string | null; seconds: number; done: boolean }
export type Job = { audioPath: string; stages: Stage[]; finished: boolean; error: string | null; seconds: number }

export type SectionEntry = {
  name: string
  firstBar: number
  lastBar: number
  samples: Record<string, string[]>
  thresholds: Record<string, number>
}

export type Hit = {
  lane: string
  sampleLane: string
  time: number
  output: number
  velocity: number
  confidence: number
  flag: string | null
}

export type Project = {
  song: { path: string; name: string; folder: string; duration: number; outDir: string }
  grid: { beatsPerBar: number; beatTimes: number[] }
  sections: SectionEntry[]
  plan: { name: string; start: number; end: number }[]
  lanes: string[]
  hits: Hit[]
}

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
  job: () => call<Job | undefined>('GET', '/api/job'),
  project: () => call<Project>('GET', '/api/project'),
  setSections: (sections: SectionEntry[]) => call<Project>('PUT', '/api/sections', sections),
  setSamples: (section: number, lane: string, files: string[]) =>
    call<Project>('PUT', `/api/sections/${section}/samples/${lane}`, { files }),
  setThreshold: (section: number, lane: string, threshold: number | null) =>
    call<Project>('PUT', `/api/sections/${section}/thresholds/${lane}`, { threshold }),
  addHit: (lane: string, time: number) => call<Project>('POST', '/api/hits/add', { lane, time }),
  rejectHit: (lane: string, time: number) => call<Project>('POST', '/api/hits/reject', { lane, time }),
  exportMidi: () => call<{ path: string }>('POST', '/api/export'),
  waveform: (bins: number) => call<{ min: number[]; max: number[]; duration: number }>('GET', `/api/waveform?bins=${bins}`),
  library: (query: string) => call<Sample[]>('GET', `/api/library?q=${encodeURIComponent(query)}`),
  sampleUrl: (path: string) => `/api/sample?path=${encodeURIComponent(path)}`,
}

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
