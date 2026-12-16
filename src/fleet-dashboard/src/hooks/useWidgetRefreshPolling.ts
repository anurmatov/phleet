import { useCallback, useEffect, useRef, useState } from 'react'
import {
  REFRESH_POLL_LIMIT_MS, REFRESH_POLL_MS, REFRESH_STILL_RUNNING, settleRefreshes, type PendingRefresh, type WidgetCard,
} from '../widgets'
import { listWidgets } from '../widgetsApi'

/**
 * Waits for accepted widget refreshes (#787). After a 202, <code>track</code> the card: the cards are
 * read again every {@link REFRESH_POLL_MS} until its updatedAt moves or it is gone (then its note is
 * cleared), for at most 90 s (then the note says it is still running), even while a read hangs. One
 * timer, armed only once the last read has finished, and a read still out when the wait ends is
 * aborted, so reads never overlap; a failed read is tried again on the next tick; none runs after
 * unmount. A page reads its cards through <code>read</code>
 * and hands them to <code>observe</code>, so Reload settles them too, and an answer older than one
 * already shown (a slow Reload after a newer poll, say) is dropped.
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
  const sent = useRef(0)
  const shown = useRef(0)
  useEffect(() => { callbacks.current = { apply, setNote } })

  /**
   * Reads the cards to show; null when the read was aborted, or a read started later has been shown
   * already (this one is older).
   */
  const read = useCallback(async (signal?: AbortSignal) => {
    const n = ++sent.current
    try {
      const list = await listWidgets(signal)
      if (signal?.aborted || n < shown.current) return null
      shown.current = n
      return list
    } catch (e) {
      if (signal?.aborted || n < shown.current) return null
      throw e
    }
  }, [])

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

  // The earliest deadline has its own timer, so a read that hangs cannot hold a card past 90 s.
  useEffect(() => {
    const starts = Object.values(pending).map(p => p.startedAt)
    if (starts.length === 0) return
    const timer = setTimeout(() => observe(null), Math.min(...starts) + REFRESH_POLL_LIMIT_MS - Date.now())
    return () => clearTimeout(timer)
  }, [pending, observe])

  const waiting = Object.keys(pending).length > 0
  useEffect(() => {
    if (!waiting) return
    // Ending the wait (the last card settled or timed out, unmount) aborts the read in flight, so a
    // read that hangs cannot block the next wait's reads, and its late answer is never shown.
    const controller = new AbortController()
    const timer = setTimeout(() => {
      if (Object.keys(pendingRef.current).length === 0) { setTick(t => t + 1); return }
      read(controller.signal).catch(() => null).then(list => {
        if (controller.signal.aborted) return
        if (list) callbacks.current.apply(list)
        observe(list)
        setTick(t => t + 1) // the next read, if anything is still awaited
      })
    }, REFRESH_POLL_MS)
    return () => { controller.abort(); clearTimeout(timer) }
  }, [waiting, tick, observe, read])

  const isPending = (id: string) => Object.prototype.hasOwnProperty.call(pending, id)
  return { track, observe, isPending, read }
}
