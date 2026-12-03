import { useCallback, useState } from 'react'
import { api } from './api'

export type ToastKind = 'error' | 'done' | 'info'
export type Toast = { id: number; kind: ToastKind; text: string; reveal?: string }

/** How views report: an error by default, or a finished action (with a file to show in File Explorer). */
export type Notify = (text: string | null, options?: { kind?: ToastKind; reveal?: string }) => void

let next = 1

/** Toasts in the corner instead of a status line: errors stay until closed, the rest go after 8 s. */
export function useToasts() {
  const [toasts, setToasts] = useState<Toast[]>([])
  const close = useCallback((id: number) => setToasts(list => list.filter(t => t.id !== id)), [])
  const notify = useCallback<Notify>((text, options) => {
    if (!text) return
    const toast: Toast = { id: next++, kind: options?.kind ?? 'error', text, reveal: options?.reveal }
    setToasts(list => [...list.filter(t => t.text !== text).slice(-3), toast])
    if (toast.kind !== 'error') window.setTimeout(() => close(toast.id), 8000)
  }, [close])
  return { toasts, notify, close }
}

export function Toasts({ toasts, close }: { toasts: Toast[]; close: (id: number) => void }) {
  return (
    <div className="toasts" role="status">
      {toasts.map(t => (
        <div key={t.id} className={`toast ${t.kind}`}>
          <span className="toast-mark">{t.kind === 'error' ? '!' : t.kind === 'done' ? '✓' : 'i'}</span>
          <span className="toast-text">{t.text}</span>
          {t.reveal && <button onClick={() => void api.reveal(t.reveal!)}>Show in folder</button>}
          {t.kind === 'error' && <button onClick={() => void navigator.clipboard?.writeText(t.text)}>Copy details</button>}
          <button className="toast-close" onClick={() => close(t.id)} aria-label="Close">×</button>
        </div>
      ))}
    </div>
  )
}
