import { useEngine, type AudioEngine, type SourceMode } from './audio'
import { Fader } from './Fader'

const STEM_LABELS: Record<string, string> = {
  drums: 'Drum stem', kit_kick: 'Kick stem', kit_snare: 'Snare stem', kit_hh: 'Hi-hat stem', kit_toms: 'Toms stem',
  kit_crash: 'Crash stem', kit_ride: 'Ride stem',
}

/**
 * The mixer: the song, the sample pattern, the separated drum stem and each kit stem, with mute,
 * solo and volume, all on the playback clock, so the stem can be A/B'd against the samples. Stems
 * start muted; unmuting one while playing brings it in at the playhead.
 */
export function Mixer({ engine, mode, onClose }: { engine: AudioEngine; mode: SourceMode; onClose: () => void }) {
  const { levels } = useEngine(engine)
  const rows: { name: string; label: string; hint?: string; level: number; setLevel: (v: number) => void }[] = [
    {
      name: 'song', label: mode === 'replaced' ? 'Song without drums' : 'Song',
      hint: mode === 'pattern' ? 'Not playing in Pattern only' : undefined,
      level: levels.song, setLevel: v => engine.setLevel('song', v),
    },
    {
      name: 'pattern', label: 'Samples (pattern)', hint: mode === 'original' ? 'Not playing in Original' : undefined,
      level: levels.drums, setLevel: v => engine.setLevel('drums', v),
    },
    ...engine.stemChannels.map(stem => ({
      name: stem, label: STEM_LABELS[stem] ?? stem.replace('kit_', '') + ' stem',
      level: engine.stemLevel(stem), setLevel: (v: number) => engine.setStemLevel(stem, v),
    })),
  ]
  return (
    <div className="picker mixer">
      <header>
        <div style={{ display: 'flex', gap: 6, alignItems: 'center' }}>
          <b style={{ flex: 1 }}>Mixer</b>
          <button onClick={onClose}>Close</button>
        </div>
        <div className="dim">M mutes, S solos (several can be soloed). Stems play in sync with the song and the samples.</div>
      </header>
      <ul>
        {rows.map(row => {
          const channel = engine.channel(row.name)
          const heard = engine.audible(row.name)
          return (
            <li key={row.name} className={`mixer-row ${heard ? '' : 'silent'}`}>
              <div>
                <div>{row.label}</div>
                {row.hint && <div className="path">{row.hint}</div>}
              </div>
              <div className="mixer-controls">
                <button className={channel.mute ? 'on mute' : ''} onClick={() => void engine.setChannel(row.name, { mute: !channel.mute })}
                        title={channel.mute ? 'Unmute' : 'Mute'}>M</button>
                <button className={channel.solo ? 'on' : ''} onClick={() => void engine.setChannel(row.name, { solo: !channel.solo, mute: false })}
                        title={channel.solo ? 'Unsolo' : 'Solo: hear only soloed channels'}>S</button>
                <Fader compact value={row.level} onChange={row.setLevel} title={`${row.label} volume`} />
              </div>
            </li>
          )
        })}
      </ul>
    </div>
  )
}
