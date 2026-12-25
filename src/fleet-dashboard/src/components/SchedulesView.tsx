import { Fragment, useEffect, useState, useMemo } from 'react'
import type { ScheduleSummary, ScheduleDetail, WorkflowSummary, WorkflowTypeInfo } from '../types'
import type { WorkflowActions } from '../hooks/useWorkflowActions'
import { apiGet, apiSend, errorMessage, temporalUiUrl } from '../utils'
import { recurrenceBadge, scheduleCadence } from '../schedules'
import { isScheduledRun, scheduledRuns, untilTime } from '../scheduledRuns'
import CreateScheduleModal from './CreateScheduleModal'
import ScheduleDetailPanel from './ScheduleDetailPanel'
import WorkflowHistoryPanel from './WorkflowHistoryPanel'
import { WorkflowRefs, shortWorkflowId } from './WorkflowBits'
import { useTick } from '../hooks/useTick'
import Icon from './Icon'

// ── ConfirmBar (local copy to avoid coupling) ─────────────────────────────────

function ConfirmBar({ description, onConfirm, onCancel }: {
  description: string
  onConfirm: () => void
  onCancel: () => void
}) {
  return (
    <div className="confirm-bar">
      <span className="confirm-bar-desc">{description}</span>
      <div className="confirm-bar-actions">
        <button className="btn confirm-bar-btn confirm-bar-cancel" onClick={onCancel}>Cancel</button>
        <button className="btn btn-danger confirm-bar-btn confirm-bar-confirm" onClick={() => { onConfirm(); onCancel() }}>Confirm</button>
      </div>
    </div>
  )
}

// ── ScheduleCard ──────────────────────────────────────────────────────────────

interface ScheduleCardProps {
  schedule: ScheduleSummary
  onRefresh: () => void
}

function ScheduleCard({ schedule, onRefresh }: ScheduleCardProps) {
  const [expanded, setExpanded] = useState(false)
  const [detail, setDetail] = useState<ScheduleDetail | null>(null)
  const [detailLoading, setDetailLoading] = useState(false)
  const [detailError, setDetailError] = useState<string | null>(null)

  const [actionState, setActionState] = useState<'idle' | 'pending' | 'success' | 'error'>('idle')
  const [actionMsg, setActionMsg] = useState('')
  const [confirmDelete, setConfirmDelete] = useState(false)

  function toggleExpand() {
    const next = !expanded
    setExpanded(next)
    if (next && !detail && !detailLoading) loadDetail()
  }

  function loadDetail() {
    setDetailLoading(true)
    setDetailError(null)
    apiGet<ScheduleDetail>(`/api/schedules/${encodeURIComponent(schedule.namespace)}/${encodeURIComponent(schedule.scheduleId)}`)
      .then((d: ScheduleDetail) => setDetail(d))
      .catch((e: unknown) => setDetailError(errorMessage(e)))
      .finally(() => setDetailLoading(false))
  }

  function doAction(action: 'pause' | 'unpause' | 'trigger') {
    setActionState('pending')
    const url = `/api/schedules/${encodeURIComponent(schedule.namespace)}/${action}/${encodeURIComponent(schedule.scheduleId)}`
    apiSend(url, 'POST')
      .then(() => {
        setActionState('success')
        setActionMsg(action === 'pause' ? 'Paused' : action === 'unpause' ? 'Unpaused' : 'Triggered')
        onRefresh()
        // Reload detail if expanded
        if (expanded) { setDetail(null); loadDetail() }
      })
      .catch((e: unknown) => { setActionState('error'); setActionMsg(errorMessage(e)) })
      .finally(() => setTimeout(() => { setActionState('idle'); setActionMsg('') }, 3000))
  }

  function doDelete() {
    setActionState('pending')
    apiSend(`/api/schedules/${encodeURIComponent(schedule.namespace)}/${encodeURIComponent(schedule.scheduleId)}`, 'DELETE')
      .then(() => {
        setActionState('success')
        setActionMsg('Deleted')
        onRefresh()
      })
      .catch((e: unknown) => { setActionState('error'); setActionMsg(errorMessage(e)) })
      .finally(() => setTimeout(() => { setActionState('idle'); setActionMsg('') }, 3000))
  }

  const cadence = scheduleCadence(schedule)
  const badge = recurrenceBadge(schedule, detail)

  return (
    <div className={`sched-row${schedule.paused ? ' paused' : ''}${expanded ? ' expanded' : ''}`}>
      <div
        className="sched-main"
        role="button" tabIndex={0} aria-expanded={expanded}
        onClick={toggleExpand}
        onKeyDown={e => { if (e.target === e.currentTarget && (e.key === 'Enter' || e.key === ' ')) { e.preventDefault(); toggleExpand() } }}
      >
        <div className="sched-id">{schedule.scheduleId}</div>
        <div className="sched-when">
          <Icon name="clock" size={15} />
          {cadence.length === 0 && <span>no schedule trigger</span>}
          {cadence.map((c, i) => (
            <Fragment key={i}>
              <span>{c.text}</span>
              {c.cron && c.cron !== c.text && <span className="sched-cron">{c.cron}</span>}
            </Fragment>
          ))}
          {cadence.some(c => c.cron) && <span className="sched-tz">{schedule.timeZone ?? 'UTC'}</span>}
        </div>
        <div className="sched-meta">
          <span className={`pill wf-status-badge ${schedule.paused ? 'wf-status-paused' : 'wf-status-running'}`}>
            {schedule.paused ? 'paused' : 'active'}
          </span>
          {badge && <span className="pill sched-recurrence">{badge}</span>}
          <span className="pill wf-ns-badge">{schedule.namespace}</span>
          {schedule.workflowType && <span className="sched-type">{schedule.workflowType}</span>}
          {schedule.memo && <span className="sched-memo">{schedule.memo}</span>}
        </div>
        <div className="sched-actions" onClick={e => e.stopPropagation()}>
          {actionState === 'idle' && (
            <>
              <button
                className="btn btn-s"
                onClick={() => doAction(schedule.paused ? 'unpause' : 'pause')}
                title={schedule.paused ? 'Unpause' : 'Pause'}
              >
                <Icon name={schedule.paused ? 'play' : 'pause'} size={15} />{schedule.paused ? 'Unpause' : 'Pause'}
              </button>
              <button className="btn btn-s" onClick={() => doAction('trigger')} title="Trigger immediate run">
                <Icon name="bolt" size={15} />Trigger
              </button>
              {!confirmDelete && (
                <button
                  className="icon-btn icon-btn-s sched-delete"
                  onClick={() => { setConfirmDelete(true); setTimeout(() => setConfirmDelete(false), 5000) }}
                  title="Delete schedule" aria-label="Delete schedule"
                >
                  <Icon name="trash" size={16} />
                </button>
              )}
            </>
          )}
          {actionState === 'pending' && <span className="wf-action-feedback wf-action-pending">…</span>}
          {actionState === 'success' && <span className="wf-action-feedback wf-action-success">{actionMsg}</span>}
          {actionState === 'error'   && <span className="wf-action-feedback wf-action-error">{actionMsg}</span>}
        </div>
      </div>

      {confirmDelete && (
        <ConfirmBar
          description={`Delete schedule "${schedule.scheduleId}"?`}
          onConfirm={doDelete}
          onCancel={() => setConfirmDelete(false)}
        />
      )}

      {expanded && (
        <div className="sched-detail">
          {detailLoading && <div className="config-loading">Loading details…</div>}
          {detailError  && <div className="config-feedback config-feedback-error">{detailError}</div>}
          {detail && <ScheduleDetailPanel detail={detail} />}
        </div>
      )}
    </div>
  )
}

// ── OneTimeRow ────────────────────────────────────────────────────────────────

type OneTimeAction = 'cancel' | 'terminate'

/** A run started with a start delay, waiting for its execution time (scheduledRuns.ts, #853). */
function OneTimeRow({ wf, now, actions, onAction }: {
  wf: WorkflowSummary
  now: number
  actions: WorkflowActions
  onAction: (wf: WorkflowSummary, action: OneTimeAction) => void
}) {
  const url = temporalUiUrl(wf)
  const shortId = shortWorkflowId(wf.workflowId)
  const state = actions.wfActionState(wf)
  const msg = actions.wfActionMsg[actions.wfKey(wf)] ?? ''
  const fires = wf.executionTime!

  return (
    <div className="wf-row wf-row-muted">
      <div className="wf-type wf-type-clickable" onClick={() => actions.openDetail(wf)} title="Click to view execution history">
        {wf.workflowType}
        {wf.title && <span className="wf-initiative" title={wf.title}>{wf.title}</span>}
      </div>
      <div className="wf-meta">
        <span className="pill wf-ns-badge">{wf.namespace}</span>
        {wf.taskQueue && wf.taskQueue !== wf.namespace && <span className="pill wf-queue">{wf.taskQueue}</span>}
        <WorkflowRefs wf={wf} />
        <span className="wf-age">{untilTime(fires, now)}</span>
        <span className="sched-fire">{new Date(fires).toLocaleString()}</span>
      </div>
      <div className="wf-id" title={wf.workflowId}>
        {url ? <a href={url} target="_blank" rel="noreferrer" className="wf-link">{shortId}</a> : shortId}
      </div>
      <div className="wf-actions">
        {state === 'idle' && (
          <>
            <button className="btn btn-s" onClick={() => onAction(wf, 'cancel')} title="Cancel before it starts">
              <Icon name="cancel" size={15} />Cancel
            </button>
            <button className="icon-btn icon-btn-s sched-delete" onClick={() => onAction(wf, 'terminate')} title="Kill" aria-label="Kill">
              <Icon name="stop" size={16} />
            </button>
          </>
        )}
        {state === 'pending' && <span className="wf-action-feedback wf-action-pending">…</span>}
        {state === 'success' && <span className="wf-action-feedback wf-action-success">{msg}</span>}
        {state === 'error'   && <span className="wf-action-feedback wf-action-error">{msg}</span>}
      </div>
    </div>
  )
}

// ── SchedulesView ─────────────────────────────────────────────────────────────

interface SchedulesViewProps {
  schedules: ScheduleSummary[]
  /** The running workflows, kept current by the dashboard socket: the delayed ones are listed here. */
  workflows: WorkflowSummary[]
  /** Cancel/kill and the history panel (hooks/useWorkflowActions.ts). */
  actions: WorkflowActions
  loading: boolean
  workflowTypes: WorkflowTypeInfo[]
  namespaces: string[]
  onRefresh: () => void
  onEditDefinition?: (defName: string) => void
}

export default function SchedulesView({
  schedules, workflows, actions, loading, workflowTypes, namespaces, onRefresh, onEditDefinition,
}: SchedulesViewProps) {
  // Next and last runs are shown relative to now ("in 4m"): redraw as the clock moves. The same
  // redraw takes a one-time run off this page when it fires; it is then under Workflows → Running.
  useTick()
  const [nsFilter, setNsFilter] = useState('all')
  const [showCreateModal, setShowCreateModal] = useState(false)
  const [pendingRun, setPendingRun] = useState<{ wf: WorkflowSummary; action: OneTimeAction } | null>(null)

  const now = Date.now()
  const oneTimeAll = scheduledRuns(workflows, now)

  const filterNamespaces = Array.from(new Set([
    ...schedules.map(s => s.namespace), ...oneTimeAll.map(wf => wf.namespace),
  ])).sort()

  // A namespace no longer offered (its last one-time run fired, its last schedule was deleted) is
  // not a filter any more: the page shows all, and the selection is cleared.
  const activeNs = nsFilter === 'all' || filterNamespaces.includes(nsFilter) ? nsFilter : 'all'
  useEffect(() => { if (activeNs !== nsFilter) setNsFilter('all') }, [activeNs, nsFilter])

  const filtered = useMemo(() => {
    if (activeNs === 'all') return schedules
    return schedules.filter(s => s.namespace === activeNs)
  }, [schedules, activeNs])

  const oneTime = activeNs === 'all' ? oneTimeAll : oneTimeAll.filter(wf => wf.namespace === activeNs)

  // A confirmation is for a run that has not started: once the run leaves One-time (it fired, or
  // ended elsewhere) the bar is gone, and Confirm checks the clock again for the gap between ticks.
  const pending = pendingRun && oneTime.some(wf =>
    wf.namespace === pendingRun.wf.namespace && wf.workflowId === pendingRun.wf.workflowId && wf.runId === pendingRun.wf.runId)
    ? pendingRun : null

  function confirmRun(wf: WorkflowSummary, action: OneTimeAction) {
    const next = { wf, action }
    setPendingRun(next)
    setTimeout(() => setPendingRun(p => p === next ? null : p), 5000)
  }

  return (
    <div className="view-page">
      <div className="view-page-header">
        <h1 className="view-page-title">
          Schedules
          <span className="section-count">{filtered.length + oneTime.length}</span>
        </h1>
        {filterNamespaces.length > 1 && (
          <div className="seg ns-filters" role="group" aria-label="Namespace">
            <button className={`seg-btn ns-btn${activeNs === 'all' ? ' active' : ''}`} onClick={() => setNsFilter('all')}>all</button>
            {filterNamespaces.map(ns => (
              <button key={ns} className={`seg-btn ns-btn${activeNs === ns ? ' active' : ''}`} onClick={() => setNsFilter(ns)}>{ns}</button>
            ))}
          </div>
        )}
        <button className="icon-btn" onClick={onRefresh} disabled={loading} title="Refresh" aria-label="Refresh schedules">
          {loading ? '…' : <Icon name="refresh" />}
        </button>
        <button className="btn btn-primary" onClick={() => setShowCreateModal(true)}>
          <Icon name="plus" size={16} />New schedule
        </button>
      </div>

      {/* ── One-time ── */}
      {/* Runs started with a start delay, soonest first. Only when there are any. */}
      {oneTime.length > 0 && (
        <>
          <div className="section-header">
            <span className="section-title">One-time</span>
            <span className="section-count">{oneTime.length}</span>
          </div>
          <div className="wf-table sched-one-time">
            {oneTime.map(wf => (
              <OneTimeRow key={`${wf.namespace}/${wf.workflowId}`} wf={wf} now={now} actions={actions} onAction={confirmRun} />
            ))}
          </div>
        </>
      )}

      {/* ── Recurring ── */}
      <div className="section-header">
        <span className="section-title">Recurring</span>
        {filtered.length > 0 && <span className="section-count">{filtered.length}</span>}
      </div>

      {loading && schedules.length === 0 && (
        <div className="view-empty">Loading schedules…</div>
      )}

      {!loading && filtered.length === 0 && (
        <div className="view-empty">{oneTime.length > 0 ? 'No recurring schedules.' : 'No schedules found.'}</div>
      )}

      <div className="list sched-list">
        {filtered.map(s => (
          <ScheduleCard
            key={`${s.namespace}/${s.scheduleId}`}
            schedule={s}
            onRefresh={onRefresh}
          />
        ))}
      </div>

      <WorkflowHistoryPanel actions={actions} onEditDefinition={onEditDefinition} />

      {pending && (
        <ConfirmBar
          description={`${pending.action === 'cancel' ? 'Cancel' : 'Kill'} workflow "${pending.wf.workflowType}" before it starts?`}
          onConfirm={() => { if (isScheduledRun(pending.wf, Date.now())) actions.runAction(pending.wf, pending.action) }}
          onCancel={() => setPendingRun(null)}
        />
      )}

      {showCreateModal && (
        <CreateScheduleModal
          workflowTypes={workflowTypes}
          namespaces={namespaces}
          onClose={() => setShowCreateModal(false)}
          onCreated={() => { setShowCreateModal(false); onRefresh() }}
        />
      )}
    </div>
  )
}
