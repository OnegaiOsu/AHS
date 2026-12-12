import type { Project } from '../api'
import { toggleTiming, useLayout } from '../layout'

/** The tempo range of the project's beat grid, rounded to 0.1 BPM. */
function tempoRange(beats: number[]): { low: number; high: number } | null {
  if (beats.length < 2) return null
  let low = Infinity, high = 0
  for (let i = 1; i < beats.length; i++) {
    const bpm = 60 / (beats[i] - beats[i - 1])
    if (bpm < low) low = bpm
    if (bpm > high) high = bpm
  }
  return { low: Math.round(low * 10) / 10, high: Math.round(high * 10) / 10 }
}

/**
 * The timing track, pinned above the song: the grid's tempo and meter at a glance. Clicking it opens
 * the timing in the detail view, where the red lines, offset and source are edited.
 */
export function TimingTrack({ project }: { project: Project }) {
  const { detailView, regions } = useLayout()
  const open = regions.detail && detailView === 'timing'
  const range = tempoRange(project.grid.beatTimes)
  return (
    <div className={`timing-track${open ? ' on' : ''}`} title="The song's timing. Click to edit it in the detail view."
         onClick={toggleTiming}>
      <span className="label">Timing</span>
      <span className="mono">{range ? (Math.abs(range.high - range.low) < 0.2 ? `${range.low} BPM` : `${range.low}–${range.high} BPM`) : 'no grid'}</span>
      <span className="dim">{project.grid.beatsPerBar}/4 · {project.grid.beatTimes.length} beats</span>
      <span style={{ flex: 1 }} />
      <span className="dim">{open ? 'editing below' : 'edit ▸'}</span>
    </div>
  )
}
