import { useEffect, useRef, useState } from 'react'
import type { ActivityItem, AgentConfig, AgentState, WorkflowSummary } from '../types'
import { apiGet } from '../utils'
import ChatView from '../components/ChatView'
import { Elapsed, Step } from '../components/ActivityCard'
import { useActivity, type Activity } from '../hooks/useActivity'
import { useLogViewer } from '../hooks/useLogViewer'
import LogViewer from '../components/LogViewer'
import { toggleFullscreen, officeLayout, type Gate } from './officeState'
import WalkView from './WalkView'
import './office.css'

interface Props {
  principalId: string
  agents: Record<string, AgentState>
  running: readonly WorkflowSummary[]
  waiting: readonly WorkflowSummary[]
  chatAgents: ReadonlySet<string>
  onAgents: (name: string) => void
  onChat: (name: string) => void
  onWorkflows: (gate?: Gate) => void
}

export default function OfficeView({ principalId, agents, running, waiting, chatAgents, onAgents, onChat, onWorkflows }: Props) {
  const activity = useActivity('all', '', 'cards')
  const { state } = activity
  const [selected, setSelected] = useState<string | null>(null)
  const [showOffline, setShowOffline] = useState(false)
  const [fullscreen, setFullscreen] = useState(false)
  const page = useRef<HTMLElement>(null)
  const office = officeLayout(Object.values(agents), [...state.working, ...state.pinned, ...state.feed], waiting, showOffline)
  const inspected = office.agents.find(a => a.agent.agentName === selected)

  useEffect(() => {
    const changed = () => setFullscreen(document.fullscreenElement === page.current)
    const key = (event: KeyboardEvent) => {
      if (event.defaultPrevented || event.repeat || event.ctrlKey || event.metaKey || event.altKey) return
      if (event.key === 'Escape' && selected) setSelected(null)
      else if (page.current && (event.key.toLowerCase() === 'f' || (event.key === 'Escape' && fullscreen))) {
        if (event.key !== 'Escape' && event.target instanceof HTMLElement && (event.target.isContentEditable || event.target.matches('input, textarea, select'))) return
        void toggleFullscreen(page.current, fullscreen).then(setFullscreen)
      }
    }
    document.addEventListener('fullscreenchange', changed)
    window.addEventListener('keydown', key)
    return () => {
      document.removeEventListener('fullscreenchange', changed)
      window.removeEventListener('keydown', key)
    }
  }, [fullscreen, selected])

  const chat = !!selected && chatAgents.has(selected)
  const working = office.agents.filter(a => a.mode === 'work').length
  const idle = office.agents.filter(a => a.mode === 'lounge').length
  return (
    <section ref={page} className={'office-page' + (fullscreen ? ' office-full' : '')} aria-label="Office">
      <WalkView agents={office.agents} inspecting={!!inspected} inspect={setSelected}
        running={running} waiting={waiting} onBoard={() => onWorkflows(waiting[0])} />
      <header className="office-hud">
        <span className={state.live ? 'office-live' : ''} title={state.live ? 'Live activity' : 'Activity disconnected'}>
          {working} working · {idle} idle · {waiting.length} waiting
        </span>
        <select aria-label="Inspect agent" value={inspected?.agent.agentName ?? ''}
          onChange={e => setSelected(e.target.value || null)}>
          <option value="">Inspect</option>
          {office.agents.map(({agent,gate}) => <option key={agent.agentName} value={agent.agentName}>
            {agent.displayName || agent.agentName}{gate ? ' !' : ''}
          </option>)}
        </select>
        <button type="button" aria-pressed={showOffline} onClick={() => {
          setShowOffline(!showOffline)
          setSelected(null)
        }}>Show offline ({office.offline})</button>
        <button type="button" aria-pressed={fullscreen} aria-keyshortcuts="F" onClick={() => {
          if (page.current) void toggleFullscreen(page.current,fullscreen).then(setFullscreen)
        }}>{fullscreen ? 'Exit fullscreen' : 'Fullscreen'}</button>
      </header>
      {inspected && (
        <aside key={inspected.agent.agentName} className="office-drawer" aria-label="Monitor inspector">
          <button type="button" autoFocus aria-label="Close monitor" className="office-close" onClick={() => setSelected(null)}>×</button>
          <strong>{inspected.agent.displayName || inspected.agent.agentName}</strong>
          <MonitorDetails agent={inspected.agent} />
          <div><b className={inspected.gate ? 'office-wait' : ''}>
            {inspected.gate ? 'Awaiting decision' : inspected.mode === 'work' ? 'Working' : inspected.agent.effectiveStatus}
          </b> {inspected.task}</div>
          <div className="office-actions">
            {inspected.gate && <button type="button" onClick={() => onWorkflows(inspected.gate)}>Review Approval</button>}
            <button type="button" onClick={() => onAgents(inspected.agent.agentName)}>View Agent</button>
            {chat && <button type="button" onClick={() => onChat(inspected.agent.agentName)}>Open full chat</button>}
          </div>
          <MonitorTabs activity={activity} name={inspected.agent.agentName} agents={agents}
            chat={chat} offline={inspected.mode === 'away'}
            principalId={principalId} onAgents={onAgents} />
        </aside>
      )}
    </section>
  )
}

function MonitorTabs({ activity, name, agents, chat, offline, principalId, onAgents }: Pick<Props, 'agents' | 'principalId' | 'onAgents'> & {
  activity: Activity
  name: string
  chat: boolean
  offline: boolean
}) {
  const [tab, setTab] = useState('Activity')
  const active = !chat && tab === 'Chat' ? 'Activity' : tab
  const { working, pinned, feed } = activity.state
  const matches = (item: ActivityItem) => item.kind === 'turn' && item.agent?.toLowerCase() === name.toLowerCase()
  const turns = [...working, ...pinned].filter(matches).concat(feed.filter(matches).slice(0, 5))
  const recent = new Map(turns.map(turn => [turn.id, turn]))
  return (
    <>
      <div className="office-actions" role="tablist" aria-label="Monitor">
        {['Activity', 'Chat', 'Logs'].filter(label => chat || label !== 'Chat').map(label =>
          <button key={label} type="button" role="tab" aria-selected={active === label} onClick={() => setTab(label)}>{label}</button>)}
      </div>
      {active === 'Chat' ? (
        <ChatView embedded initialAgent={name} fleetAgents={agents} principalId={principalId} onOpenAgent={onAgents} />
      ) : active === 'Logs' ? (
        offline ? <p>Agent offline. Logs unavailable.</p> : <MonitorLogs name={name} close={() => setTab('Activity')} />
      ) : (
        <div className="office-activity">
          {!recent.size && <p>{activity.state.loading ? 'Loading activity…' : 'No recent activity.'}</p>}
          {Array.from(recent.values(), turn => <MonitorTurn key={turn.id} turn={turn} activity={activity} />)}
        </div>
      )}
    </>
  )
}

function MonitorTurn({ turn, activity: { state, toggle } }: { turn: ActivityItem; activity: Activity }) {
  const { id, origin, status, startedAt, endedAt } = turn
  const privateTurn = origin === 'chat' || origin === 'telegram'
  // The existing feed follows revisions while a card is open. Keep private messages out of the office.
  useEffect(() => {
    if (privateTurn) return
    toggle(id)
    return () => toggle(id)
  }, [id, privateTurn, toggle])
  const detail = privateTurn ? undefined : state.details.get(id)
  return (
    <article>
      <div>{status} · <Elapsed from={startedAt} to={endedAt} /></div>
      <h3>{privateTurn ? 'Chat message' : turn.title || origin}</h3>
      {detail?.error && <p role="alert">{detail.error}</p>}
      <ol className="act-steps">
        {detail?.steps.map(step => (
          <Step key={step.seq} kind={step.kind} at={step.at}>{step.text}{step.truncated && ' (shortened)'}</Step>
        ))}
      </ol>
    </article>
  )
}

function MonitorDetails({ agent }: { agent: Pick<AgentState,'agentName' | 'model' | 'role'> }) {
  // A heartbeat doesn't include the provider for default logins.
  const [config, setConfig] = useState<Pick<AgentConfig,'provider' | 'model'>>()
  useEffect(() => {
    const controller = new AbortController()
    apiGet<AgentConfig>(`/api/agents/${encodeURIComponent(agent.agentName)}/config`, { signal:controller.signal })
      .then(({ provider, model }) => setConfig({ provider, model }))
      .catch(() => {}) // Keep the heartbeat details when configuration isn't available.
    return () => controller.abort()
  }, [agent.agentName])
  return <span>{[agent.role, config?.provider, agent.model || config?.model].filter(Boolean).join(' · ') || 'Model not reported'}</span>
}

function MonitorLogs({ name, close }: { name: string; close: () => void }) {
  const log = useLogViewer('agent', name)
  return <LogViewer agentName={name} log={{ ...log, close }} />
}
