import { fileName, type Job } from '../api'

const STAGES = ['Decode audio', 'Beat grid', 'Drum stem', 'Kit split', 'Transcription', 'Sample refinement', 'Grid check and snapping']

/** Progress of a song being opened: one bar per pipeline stage, with real seconds. */
export function Processing({ job }: { job: Job }) {
  return (
    <div className="stages">
      <h2>Processing {fileName(job.audioPath)}</h2>
      <div className="dim">{job.seconds.toFixed(0)} s elapsed</div>
      {STAGES.filter(name => name !== 'Decode audio').map(name => {
        const stage = job.stages.find(s => s.name === name)
        return (
          <div key={name} className={`stage ${stage ? '' : 'waiting'}`}>
            <span>{name}{stage?.detail && <span className="dim"> · {stage.detail}</span>}</span>
            <div className="bar"><div style={{ width: `${Math.round((stage?.fraction ?? 0) * 100)}%` }} /></div>
            <span className="mono dim">{stage ? `${stage.seconds.toFixed(1)} s` : 'waiting'}</span>
          </div>
        )
      })}
    </div>
  )
}
