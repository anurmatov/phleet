import { useState } from 'react'
import { ACTIVITY_FILTERS, runOf, type ActivityFilter } from '../activityFeed'
import { useActivity } from '../hooks/useActivity'
import type { WorkflowActions } from '../hooks/useWorkflowActions'
import type { ActivityItem, WorkflowSummary } from '../types'
import ActivityCard from './ActivityCard'
import WorkflowHistoryPanel from './WorkflowHistoryPanel'

interface ActivityViewProps {
  agentNames: string[]
  /** The workflow runs the app holds: a card's run opens with all that is known of it. */
  runs: WorkflowSummary[]
  workflowActions: WorkflowActions
  onViewLogs: (agentName: string) => void
  onEditDefinition: (defName: string) => void
}

/** What the fleet is doing and did in the last 14 days: open cards on top, the ended ones below. */
export default function ActivityView({ agentNames, runs, workflowActions, onViewLogs, onEditDefinition }: ActivityViewProps) {
  const [filter, setFilter] = useState<ActivityFilter>('all')
  const [agent, setAgent] = useState('')
  const { state, toggle, loadMore } = useActivity(filter, agent)

  const cards = (items: ActivityItem[]) => items.map(card => (
    <ActivityCard
      key={card.id}
      card={card}
      details={state.details}
      onToggle={toggle}
      onOpenRun={item => workflowActions.openDetail(runOf(item, runs))}
      onViewLogs={onViewLogs}
    />
  ))

  return (
    <div className="view-page act-page">
      <div className="view-page-header">
        <h1 className="view-page-title">Activity</h1>
        {!state.live && !state.loading && <span className="pill pill-warn" role="status">Reconnecting…</span>}
      </div>
      <div className="act-filters">
        <div className="seg" role="group" aria-label="Show">
          {ACTIVITY_FILTERS.map(({ id, label }) => (
            <button key={id} type="button" className={`seg-btn${filter === id ? ' active' : ''}`} aria-pressed={filter === id}
              onClick={() => setFilter(id)}>{label}</button>
          ))}
        </div>
        <select aria-label="Agent" value={agent} onChange={e => setAgent(e.target.value)}>
          <option value="">All agents</option>
          {agentNames.map(name => <option key={name} value={name}>{name}</option>)}
        </select>
      </div>

      {state.error && <p className="act-note act-error" role="alert">{state.error}</p>}
      {state.loading && <div className="view-empty">Loading activity…</div>}
      {!state.loading && !state.error && state.pinned.length === 0 && state.feed.length === 0 && (
        <div className="view-empty">
          {filter === 'all' && !agent ? 'No activity yet. An agent reports here once it has been reprovisioned.' : 'Nothing matches.'}
        </div>
      )}

      {state.pinned.length > 0 && <section className="list act-list" aria-label="Active now">{cards(state.pinned)}</section>}
      {state.feed.length > 0 && <section className="list act-list" aria-label="Earlier">{cards(state.feed)}</section>}
      {state.more && (
        <button type="button" className="btn act-more" disabled={state.loadingMore} onClick={() => void loadMore()}>
          {state.loadingMore ? 'Loading…' : 'Load older'}
        </button>
      )}

      <WorkflowHistoryPanel actions={workflowActions} onEditDefinition={onEditDefinition} />
    </div>
  )
}
