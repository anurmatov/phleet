import { useEffect, useState } from 'react'
import { pinnedWidgets, type WidgetCard } from '../widgets'
import { refreshWidget } from '../widgetsApi'
import { useWidgetRefreshPolling } from '../hooks/useWidgetRefreshPolling'
import Icon from './Icon'
import WidgetCardTile from './WidgetCardTile'

/**
 * The widget cards pinned to the dashboard (#771), on the Agents page. Nothing at all while none is
 * pinned, or while the cards cannot be read.
 */
export default function PinnedWidgets() {
  const [cards, setCards] = useState<WidgetCard[]>([])
  const [busy, setBusy] = useState<string | null>(null)
  const [notes, setNotes] = useState<Record<string, string>>({})
  const [revision, setRevision] = useState(0)
  // #787: an accepted refresh is waited for, and the card updates when the agent has written it.
  const { track, observe, isPending, read } = useWidgetRefreshPolling(setCards, (id, note) => setNotes(n => ({ ...n, [id]: note })))

  useEffect(() => {
    let cancelled = false
    read()
      .then(list => { if (!cancelled && list) { setCards(list); observe(list) } })
      .catch(() => { /* the strip stays away */ })
    return () => { cancelled = true }
  }, [revision, observe, read])

  async function refresh(card: WidgetCard) {
    setBusy(card.id)
    const result = await refreshWidget(card.id)
    setBusy(null)
    setNotes(n => ({ ...n, [card.id]: result.message }))
    if (result.card) setCards(list => list.map(c => (c.id === card.id ? result.card! : c)))
    if (result.accepted) track(card.id, card.updatedAt)
  }

  const pinned = pinnedWidgets(cards)
  if (pinned.length === 0) return null
  return (
    <section className="pinned-widgets" aria-label="Pinned widgets">
      <div className="section-header">
        <span className="section-title">Widgets</span>
        <a className="pinned-widgets-manage" href="#widgets">Manage widgets</a>
        {/* Re-reads the cards, e.g. after a refresh was accepted: starts no workflow. */}
        <button className="icon-btn icon-btn-s" onClick={() => setRevision(r => r + 1)} title="Reload widgets" aria-label="Reload widgets">
          <Icon name="refresh" size={14} />
        </button>
      </div>
      <div className="widget-grid">
        {pinned.map(card => (
          <WidgetCardTile key={card.id} card={card} refreshing={busy === card.id || isPending(card.id)} note={notes[card.id]}
            onRefresh={() => void refresh(card)} />
        ))}
      </div>
    </section>
  )
}
