import { useCallback, useEffect, useRef, useState } from 'react'
import {
  REFRESH_POLL_MS, REFRESH_STILL_RUNNING, settleRefreshes, type PendingRefresh, type WidgetCard,
} from '../widgets'
import { listWidgets } from '../widgetsApi'

/**
 * Waits for accepted widget refreshes (#787). After a 202, <code>track</code> the card: the cards are
 * read again every {@link REFRESH_POLL_MS} until its updatedAt moves or it is gone (then its note is
 * cleared), for at most 90 s (then the note says it is still running). One timer, armed only once the
 * last read has finished, so reads never overlap; a failed read is tried again on the next tick; none
 * runs after unmount. A page's own reads go through <code>observe</code>, so Reload settles them too.
 *
 * @param apply Replaces the page's cards with a fresh read.
 * @param setNote Sets one card's note ("" clears it).
 */
export function useWidgetRefreshPolling(
  apply: (list: WidgetCard[]) => void,
  setNote: (id: string, note: string) => void,
) {
  const [pending, setPending] = useState<Record<string, PendingRefresh>>({})
  const [tick, setTick] = useState(0)
  const pendingRef = useRef(pending)
  const callbacks = useRef({ apply, setNote })
  const reading = useRef(false)
  useEffect(() => { callbacks.current = { apply, setNote } })

  /** Settles what a fresh read (or a failed one, null) decides. */
  const observe = useCallback((list: readonly WidgetCard[] | null) => {
    const { done, timedOut } = settleRefreshes(pendingRef.current, list, Date.now())
    if (done.length + timedOut.length === 0) return
    for (const id of done) callbacks.current.setNote(id, '')
    for (const id of timedOut) callbacks.current.setNote(id, REFRESH_STILL_RUNNING)
    const settled = new Set([...done, ...timedOut])
    const next = Object.fromEntries(Object.entries(pendingRef.current).filter(([id]) => !settled.has(id)))
    pendingRef.current = next
    setPending(next)
  }, [])

  const track = useCallback((id: string, baseline: string) => {
    const next = { ...pendingRef.current, [id]: { baseline, startedAt: Date.now() } }
    pendingRef.current = next
    setPending(next)
  }, [])

  const waiting = Object.keys(pending).length > 0
  useEffect(() => {
    if (!waiting) return
    let cancelled = false
    const timer = setTimeout(() => {
      if (reading.current) { setTick(t => t + 1); return }
      reading.current = true
      listWidgets().then(list => list, () => null).then(list => {
        reading.current = false
        if (cancelled) return
        if (list) callbacks.current.apply(list)
        observe(list)
        setTick(t => t + 1) // the next read, if anything is still awaited
      })
    }, REFRESH_POLL_MS)
    return () => { cancelled = true; clearTimeout(timer) }
  }, [waiting, tick, observe])

  const isPending = (id: string) => id in pending
  return { track, observe, isPending }
}
