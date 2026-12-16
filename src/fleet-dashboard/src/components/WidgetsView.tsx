import { useEffect, useState } from 'react'
import { errorMessage } from '../utils'
import {
  ACCENTS, LAYOUTS, emptyWidgetForm, widgetFormFor, widgetSaveBody,
  type WidgetCard, type WidgetForm,
} from '../widgets'
import { deleteWidget, patchWidget, refreshWidget, saveWidget } from '../widgetsApi'
import { useWidgetRefreshPolling } from '../hooks/useWidgetRefreshPolling'
import Icon from './Icon'
import Modal from './Modal'
import WidgetCardTile from './WidgetCardTile'

/**
 * The Widgets page (#771): every widget card, with its live preview, who made it and who refreshes
 * it. A stored card can be pinned to the Agents page, moved, refreshed, edited and deleted; the
 * built-in provider quotas card can only be refreshed.
 */
export default function WidgetsView({ agentNames }: { agentNames: readonly string[] }) {
  const [cards, setCards] = useState<WidgetCard[] | null>(null)
  const [loadError, setLoadError] = useState('')
  const [revision, setRevision] = useState(0)
  const [busy, setBusy] = useState<string | null>(null)
  const [notes, setNotes] = useState<Record<string, string>>({})
  const [editing, setEditing] = useState<{ form: WidgetForm; isNew: boolean } | null>(null)
  const [formError, setFormError] = useState('')
  const [saving, setSaving] = useState(false)
  const [confirmDelete, setConfirmDelete] = useState<string | null>(null)

  // #787: an accepted refresh is waited for, and the card updates when the agent has written it.
  const { track, observe, isPending, read } = useWidgetRefreshPolling(setCards, (id, note) => setNotes(n => ({ ...n, [id]: note })))

  useEffect(() => {
    let cancelled = false
    read()
      .then(list => { if (!cancelled && list) { setCards(list); setLoadError(''); observe(list) } })
      .catch(e => { if (!cancelled) setLoadError(errorMessage(e, 'Could not load widgets')) })
    return () => { cancelled = true }
  }, [revision, observe, read])
  const reload = () => setRevision(r => r + 1)

  async function act(id: string, write: () => Promise<unknown>) {
    setBusy(id)
    try {
      await write()
      setNotes(n => ({ ...n, [id]: '' }))
      reload()
    } catch (e) {
      setNotes(n => ({ ...n, [id]: errorMessage(e) }))
    } finally {
      setBusy(null)
    }
  }

  async function refresh(card: WidgetCard) {
    setBusy(card.id)
    const result = await refreshWidget(card.id)
    setBusy(null)
    setNotes(n => ({ ...n, [card.id]: result.message }))
    if (result.card) setCards(list => list?.map(c => (c.id === card.id ? result.card! : c)) ?? list)
    if (result.accepted) track(card.id, card.updatedAt)
  }

  async function save() {
    if (!editing) return
    const checked = widgetSaveBody(editing.form)
    if (!checked.ok) { setFormError(checked.error); return }
    if (editing.isNew && cards?.some(c => c.id === checked.id)) { setFormError('A widget with this ID exists already.'); return }
    setSaving(true)
    try {
      await saveWidget(checked.id, checked.body)
      setEditing(null)
      reload()
    } catch (e) {
      setFormError(errorMessage(e, 'Could not save the widget'))
    } finally {
      setSaving(false)
    }
  }

  const open = (form: WidgetForm, isNew: boolean) => { setFormError(''); setEditing({ form, isNew }) }
  const change = (patch: Partial<WidgetForm>) => setEditing(e => (e ? { ...e, form: { ...e.form, ...patch } } : e))
  const form = editing?.form

  return (
    <div className="view-page">
      <div className="view-page-header">
        <h1 className="view-page-title">
          Widgets
          {cards && <span className="section-count">{cards.length}</span>}
        </h1>
        {/* Re-reads the cards, e.g. after a refresh was accepted: starts no workflow. */}
        <button className="icon-btn" onClick={reload} title="Reload widgets" aria-label="Reload widgets">
          <Icon name="refresh" />
        </button>
        <button className="btn btn-primary" onClick={() => open(emptyWidgetForm(), true)}>
          <Icon name="plus" size={16} />New widget
        </button>
      </div>

      {loadError && <div className="view-empty" role="alert">{loadError}</div>}
      {!cards && !loadError && <div className="view-empty">Loading widgets…</div>}
      {cards && (
        <div className="widget-manage-list">
          {cards.map(card => (
            <div key={card.id} className="widget-manage-row">
              <WidgetCardTile card={card} refreshing={busy === card.id || isPending(card.id)} note={notes[card.id]} onRefresh={() => void refresh(card)} />
              <div className="widget-manage-side">
                <div className="widget-manage-meta">
                  <span className="mono">{card.id}</span>
                  {card.readOnly
                    ? <span className="pill">built-in</span>
                    : <span>by {card.createdByAgent}{card.refreshPrompt ? ` · refreshed by ${card.refreshAgent || card.createdByAgent}` : ''}</span>}
                </div>
                {!card.readOnly && (
                  <div className="widget-manage-actions">
                    <button className="btn btn-s" aria-pressed={card.pinnedOnDashboard === true} disabled={busy === card.id}
                      onClick={() => void act(card.id, () => patchWidget(card.id, { pinnedOnDashboard: !card.pinnedOnDashboard }))}>
                      {card.pinnedOnDashboard ? 'Unpin' : 'Pin to dashboard'}
                    </button>
                    <span className="widget-order" title="Order on the dashboard">
                      <button className="icon-btn icon-btn-s" aria-label={`Move ${card.title} up`} disabled={busy === card.id}
                        onClick={() => void act(card.id, () => patchWidget(card.id, { dashboardOrder: (card.dashboardOrder ?? 0) - 1 }))}>↑</button>
                      <span>{card.dashboardOrder ?? 0}</span>
                      <button className="icon-btn icon-btn-s" aria-label={`Move ${card.title} down`} disabled={busy === card.id}
                        onClick={() => void act(card.id, () => patchWidget(card.id, { dashboardOrder: (card.dashboardOrder ?? 0) + 1 }))}>↓</button>
                    </span>
                    <button className="btn btn-s" onClick={() => open(widgetFormFor(card), false)}>Edit</button>
                    {confirmDelete === card.id ? (
                      <>
                        <button className="btn btn-s btn-danger" disabled={busy === card.id}
                          onClick={() => { setConfirmDelete(null); void act(card.id, () => deleteWidget(card.id)) }}>Delete for good</button>
                        <button className="btn btn-s" onClick={() => setConfirmDelete(null)}>Keep</button>
                      </>
                    ) : (
                      <button className="btn btn-s" onClick={() => setConfirmDelete(card.id)}>Delete</button>
                    )}
                  </div>
                )}
              </div>
            </div>
          ))}
        </div>
      )}

      {editing && form && (
        <Modal label={editing.isNew ? 'New widget' : `Edit ${form.title}`} overlayClassName="config-modal-overlay"
          className="config-modal widget-modal" onClose={() => setEditing(null)}>
          <div className="config-modal-header"><h2>{editing.isNew ? 'New widget' : `Edit ${form.id}`}</h2></div>
          <div className="config-modal-body">
            <label className="config-field"><span className="config-label">ID</span>
              <input className="config-input mono" value={form.id} disabled={!editing.isNew} placeholder="open-prs"
                onChange={e => change({ id: e.target.value })} /></label>
            <label className="config-field"><span className="config-label">Title</span>
              <input className="config-input" value={form.title} maxLength={60} onChange={e => change({ title: e.target.value })} /></label>
            <label className="config-field"><span className="config-label">Subtitle</span>
              <input className="config-input" value={form.subtitle} maxLength={80} onChange={e => change({ subtitle: e.target.value })} /></label>
            <label className="config-field"><span className="config-label">Accent</span>
              <select className="config-input" value={form.accent} onChange={e => change({ accent: e.target.value })}>
                {ACCENTS.map(a => <option key={a} value={a}>{a}</option>)}
              </select></label>
            <label className="config-field"><span className="config-label">Icon (SF Symbol name)</span>
              <input className="config-input" value={form.icon} maxLength={40} onChange={e => change({ icon: e.target.value })} /></label>
            <label className="config-field"><span className="config-label">Layout</span>
              <select className="config-input" value={form.layout} onChange={e => change({ layout: e.target.value })}>
                {LAYOUTS.map(l => <option key={l} value={l}>{l}</option>)}
              </select></label>
            <label className="config-field"><span className="config-label">Payload (JSON)</span>
              <textarea className="config-textarea config-textarea-mono" rows={6} spellCheck={false} value={form.payloadJson}
                onChange={e => change({ payloadJson: e.target.value })} /></label>
            <label className="config-field"><span className="config-label">Refreshed by</span>
              <select className="config-input" value={form.refreshAgent} onChange={e => change({ refreshAgent: e.target.value })}>
                <option value="">Its creator</option>
                {agentNames.map(name => <option key={name} value={name}>{name}</option>)}
              </select></label>
            <label className="config-field"><span className="config-label">Refresh instruction</span>
              <textarea className="config-textarea" rows={3} maxLength={500} value={form.refreshPrompt}
                placeholder="What the agent should fetch to update this card. Empty: no Refresh."
                onChange={e => change({ refreshPrompt: e.target.value })} /></label>
            <label className="config-field config-field-checkbox">
              <input type="checkbox" checked={form.pinnedOnDashboard} onChange={e => change({ pinnedOnDashboard: e.target.checked })} />
              <span className="config-label">Pin to the dashboard</span>
            </label>
            <label className="config-field"><span className="config-label">Order on the dashboard</span>
              <input className="config-input config-input-short" type="number" step={1} value={form.dashboardOrder}
                onChange={e => change({ dashboardOrder: e.target.value })} /></label>
            {formError && <div className="config-feedback config-feedback-error" role="alert">{formError}</div>}
          </div>
          <div className="config-modal-footer">
            <div className="config-actions">
              <button className="config-save-btn" disabled={saving} onClick={() => void save()}>{saving ? '…' : 'Save'}</button>
              <button className="btn" onClick={() => setEditing(null)}>Cancel</button>
            </div>
          </div>
        </Modal>
      )}
    </div>
  )
}
