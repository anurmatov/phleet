import { useState } from 'react'
import { ACTIVITY_FILTERS, runOf, workingAgents, type ActivityFilter, type ActivityLayout } from '../activityFeed'
import { avatarSrc } from '../avatar'
import { useActivity } from '../hooks/useActivity'
import type { WorkflowActions } from '../hooks/useWorkflowActions'
import type { ActivityItem, AgentState, WorkflowSummary } from '../types'
import ActivityCard from './ActivityCard'
import ActivityStream from './ActivityStream'
import WorkflowHistoryPanel from './WorkflowHistoryPanel'
import WorkingNow from './WorkingNow'

const LAYOUT_KEY = 'fleet.activity.layout'
const LAYOUTS: { id: ActivityLayout; label: string }[] = [{ id: 'cards', label: 'Cards' }, { id: 'stream', label: 'Live stream' }]

function readLayout(): ActivityLayout {
  try { return localStorage.getItem(LAYOUT_KEY) === 'stream' ? 'stream' : 'cards' } catch { return 'cards' }
}

interface ActivityViewProps {
  agents: AgentState[]
  /** The workflow runs the app holds: a card's run opens with all that is known of it. */
  runs: WorkflowSummary[]
  workflowActions: WorkflowActions
  onViewLogs: (agentName: string) => void
  onEditDefinition: (defName: string) => void
}

/**
 * What the fleet is doing and did in the last 14 days: open cards on top, the ended ones below, or
 * the steps of all of them as they come.
 */
export default function ActivityView({ agents, runs, workflowActions, onViewLogs, onEditDefinition }: ActivityViewProps) {
  const [filter, setFilter] = useState<ActivityFilter>('all')
  const [agent, setAgent] = useState('')
  const [layout, setLayout] = useState(readLayout)
  const { state, toggle, loadMore, trim } = useActivity(filter, agent, layout)
  const agentNames = agents.map(a => a.agentName)
  const empty = state.pinned.length === 0 && state.feed.length === 0 && state.steps.length === 0 && !state.more

  function chooseLayout(next: ActivityLayout) {
    setLayout(next)
    try { localStorage.setItem(LAYOUT_KEY, next) } catch { /* not remembered */ }
  }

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
    <div className={`view-page act-page${layout === 'stream' ? ' act-page--stream' : ''}`}>
      <div className="view-page-header">
        <h1 className="view-page-title">Activity</h1>
        {!state.live && !state.loading && <span className="pill pill-warn" role="status">Reconnecting…</span>}
        <div className="seg" role="group" aria-label="View as">
          {LAYOUTS.map(({ id, label }) => (
            <button key={id} type="button" className={`seg-btn${layout === id ? ' active' : ''}`} aria-pressed={layout === id}
              onClick={() => chooseLayout(id)}>{label}</button>
          ))}
        </div>
      </div>
      <WorkingNow working={workingAgents(state.working, agents)} selected={agent} onSelect={setAgent} />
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
          {/* One that is at work and no longer listed. */}
          {agent && !agentNames.includes(agent) && <option value={agent}>{agent}</option>}
        </select>
      </div>

      {state.error && <p className="act-note act-error" role="alert">{state.error}</p>}
      {state.loading && <div className="view-empty">Loading activity…</div>}
      {!state.loading && !state.error && empty && (
        <div className="view-empty">
          {filter === 'all' && !agent ? 'No activity yet. An agent reports here once it has been reprovisioned.' : 'Nothing matches.'}
        </div>
      )}

      {layout === 'stream' && !empty && (
        <ActivityStream
          state={state}
          avatarOf={name => avatarSrc({ kind: 'agent', id: name }, agents.find(a => a.agentName.toLowerCase() === name)?.avatarVersion)}
          onLoadOlder={() => void loadMore()}
          onAtEnd={trim}
          onOpenRun={step => workflowActions.openDetail(runOf({ ...step, kind: step.itemKind, startedAt: step.at, endedAt: null }, runs))}
          onViewLogs={onViewLogs}
        />
      )}
      {state.pinned.length > 0 && <section className="list act-list" aria-label="Active now">{cards(state.pinned)}</section>}
      {state.feed.length > 0 && <section className="list act-list" aria-label="Earlier">{cards(state.feed)}</section>}
      {layout === 'cards' && state.more && (
        <button type="button" className="btn act-more" disabled={state.loadingMore} onClick={() => void loadMore()}>
          {state.loadingMore ? 'Loading…' : 'Load older'}
        </button>
      )}

      <WorkflowHistoryPanel actions={workflowActions} onEditDefinition={onEditDefinition} />
    </div>
  )
}
