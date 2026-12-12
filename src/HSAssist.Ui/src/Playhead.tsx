import { useEffect, useRef } from 'react'
import type { AudioEngine } from './audio'
import type { View } from './Editor'

/**
 * The playhead line over one track, moved by the engine's position each frame without a React
 * render or a canvas redraw: the track's canvas is drawn again only when what it shows changes.
 */
export function Playhead({ engine, view }: { engine: AudioEngine; view: View }) {
  const ref = useRef<HTMLDivElement>(null)
  const latest = useRef(view)
  useEffect(() => { latest.current = view })
  useEffect(() => {
    let frame = 0, last = NaN
    const tick = () => {
      const v = latest.current
      const x = Math.round((engine.position - v.start) * v.pxPerSec)
      if (x !== last && ref.current) { ref.current.style.transform = `translateX(${x}px)`; last = x }
      frame = requestAnimationFrame(tick)
    }
    frame = requestAnimationFrame(tick)
    return () => cancelAnimationFrame(frame)
  }, [engine])
  return <div className="playhead" ref={ref} />
}
