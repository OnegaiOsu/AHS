import { gainOf } from './audio'

/** A volume slider: 0..1 positions, shown in dB of the gain it sets. Double-click resets it. */
export function Fader({ label, value, onChange, reset = 1, title, compact }: {
  label?: string; value: number; onChange: (value: number) => void; reset?: number; title?: string; compact?: boolean
}) {
  const gain = gainOf(value)
  const db = gain <= 0.0001 ? '-∞' : (20 * Math.log10(gain)).toFixed(gain >= 1 ? 0 : 1)
  return (
    <label className={`fader ${compact ? 'compact' : ''}`} title={`${title ?? label ?? 'Volume'}: ${db} dB (double-click resets)`}
           onDoubleClick={() => onChange(reset)}>
      {label && <span>{label}</span>}
      <input type="range" min={0} max={1} step={0.01} value={value} onChange={e => onChange(Number(e.target.value))} />
      {!compact && <span className="mono dim fader-value">{db} dB</span>}
    </label>
  )
}
