import { useEffect, useMemo, useRef, useState } from 'react'
import type { AgentConfig, AgentState, WorkflowSummary } from '../types'
import { cpu, memory, status, useContainerActions, useContainers, verbs, type Container } from '../components/ContainersView'
import { idleOverrides, usageBoard, serverBoard, serverKey, serverRacks, serverRoom, type LoungeOverrides } from './walkLayout'
import { apiGet, formatUptime } from '../utils'
import ChatView from '../components/ChatView'
import ActivityStream from '../components/ActivityStream'
import { avatarSrc } from '../avatar'
import { useTick } from '../hooks/useTick'
import { useActivity } from '../hooks/useActivity'
import { useLogViewer } from '../hooks/useLogViewer'
import LogViewer from '../components/LogViewer'
import { toggleFullscreen, officeLayout, type Gate } from './officeState'
import WalkView from './WalkView'
import { useUsage } from '../hooks/useUsage'
import { DEFAULT_USAGE_FILTERS } from '../usage'
import type { ProviderQuota } from '../providerQuota'
import ServerRoomDrawer from './ServerRoomDrawer'
import { serverSummary } from './serverBoard'
import UsageDrawer from './UsageDrawer'
import { usageSummary } from './usageBoard'
import './office.css'

const loungeChoices = [['bar', 'Espresso'], ['cafe', 'Snacks'], ['smoke', 'Smoke'], ['nap', 'Nap']] as const

interface Props {
  quotas: readonly ProviderQuota[]
  refreshQuotas: () => void
  onUsage: () => void
  principalId: string
  agents: Record<string, AgentState>
  running: readonly WorkflowSummary[]
  waiting: readonly WorkflowSummary[]
  chatAgents: ReadonlySet<string>
  onAgents: (name: string) => void
  onChat: (name: string) => void
  onWorkflows: (gate?: Gate) => void
}

export default function OfficeView({ quotas, refreshQuotas, onUsage, principalId, agents, running, waiting, chatAgents, onAgents, onChat, onWorkflows }: Props) {
  useTick(15_000)
  const { state } = useActivity('all', '', 'cards')
  const [overrides, setOverrides] = useState<LoungeOverrides>({})
  const [selected, setSelected] = useState<string | null>(null)
  const [showOffline, setShowOffline] = useState(false)
  const [fullscreen, setFullscreen] = useState(false)
  const page = useRef<HTMLElement>(null)
  const office = officeLayout(Object.values(agents), [...state.working, ...state.pinned, ...state.feed], waiting, showOffline, Date.now(), [...running, ...waiting])
  const { rows, refresh, error } = useContainers()
  const inventory = useMemo(() => serverSummary(rows, error), [rows, error])
  const showRoom = selected === serverBoard.name
  const usage = useUsage(DEFAULT_USAGE_FILTERS)
  const { state: usageState, reload } = usage
  useEffect(() => {
    const timer = window.setInterval(reload, 60_000)
    return () => window.clearInterval(timer)
  }, [reload])
  const summary = useMemo(() => usageSummary(usageState), [usageState])
  const showUsage = selected === usageBoard.name
  const servers = serverRacks(rows ?? [])
  const server = rows?.find(row => serverKey(row.id) === selected)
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

  const active = idleOverrides(office.agents, overrides)
  if (active !== overrides) setOverrides(active)

  const chat = !!selected && chatAgents.has(selected)
  const working = office.agents.filter(a => a.mode === 'work').length
  const idle = office.agents.filter(a => a.mode === 'lounge').length
  return (
    <section ref={page} className={'office-page' + (fullscreen ? ' office-full' : '')} aria-label="Office">
      <WalkView overrides={active} ready={!state.loading} agents={office.agents} servers={servers} inventory={inventory} roomOpen={showRoom}
        jumpToServers={selected === serverRoom} usage={{ quotas, summary }} inspecting={showRoom || showUsage || !!inspected || !!server} inspect={setSelected}
        running={running} waiting={waiting} onBoard={() => onWorkflows(waiting[0])} />
      <header className="office-hud">
        <span className={state.live ? 'office-live' : ''} title={state.live ? 'Live activity' : 'Activity disconnected'}>
          {working} working · {idle} idle · {waiting.length} waiting
        </span>
        <select aria-label="Inspect agent" value={inspected?.agent.agentName ?? ''}
          onChange={e => {
            setSelected(e.target.value || null)
            if (e.target.value === serverRoom) e.target.blur()
          }}>
          <option value="">Inspect</option>
          {servers.length > 0 && <option value={serverRoom}>Server Room</option>}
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
      {showUsage && <UsageDrawer quotas={quotas} refreshQuotas={refreshQuotas} usage={usage}
        close={() => setSelected(null)} open={onUsage} />}
      {showRoom && <ServerRoomDrawer data={inventory} close={() => setSelected(null)} inspect={row => {
        const desk = row.group === 'Agents' ? office.agents.find(a => agents[a.agent.agentName]?.containerName === row.name) : null
        setSelected(desk?.agent.agentName ?? serverKey(row.id))
      }} />}
      {server && <ServerDrawer key={server.id} row={server} refresh={refresh} close={() => setSelected(null)} />}
      {inspected && (
        <aside key={inspected.agent.agentName} className="office-drawer" aria-label="Monitor inspector">
          <button type="button" autoFocus aria-label="Close monitor" className="office-close" onClick={() => setSelected(null)}>×</button>
          <strong>{inspected.agent.displayName || inspected.agent.agentName}</strong>
          <MonitorDetails agent={inspected.agent} />
          <div><b className={inspected.gate ? 'office-wait' : ''}>
            {inspected.gate ? 'Awaiting decision' : inspected.mode === 'work' ? 'Working' : inspected.idleLabel || inspected.agent.effectiveStatus}
          </b> {inspected.task}</div>
          {inspected.mode === 'lounge' && (
            <div className="office-actions office-lounge" role="group" aria-label="Lounge activity">
              {loungeChoices.map(([pose, label]) => {
                const name = inspected.agent.agentName
                const pressed = overrides[name] === pose
                return <button key={pose} type="button" aria-pressed={pressed}
                  title={pressed ? 'Return to automatic placement' : label} onClick={() => {
                    const next = { ...overrides }
                    if (pressed) delete next[name]
                    else next[name] = pose
                    setOverrides(next)
                  }}>{label}</button>
              })}
            </div>
          )}
          <div className="office-actions">
            {inspected.gate && <button type="button" onClick={() => onWorkflows(inspected.gate)}>Review Approval</button>}
            <button type="button" onClick={() => onAgents(inspected.agent.agentName)}>View Agent</button>
            {chat && <button type="button" onClick={() => onChat(inspected.agent.agentName)}>Open full chat</button>}
          </div>
          <MonitorTabs onWorkflows={onWorkflows} name={inspected.agent.agentName} agents={agents}
            chat={chat} offline={inspected.mode === 'away'}
            principalId={principalId} onAgents={onAgents} />
        </aside>
      )}
    </section>
  )
}

function MonitorTabs({ onWorkflows, name, agents, chat, offline, principalId, onAgents }: Pick<Props, 'agents' | 'principalId' | 'onAgents' | 'onWorkflows'> & {
  name: string
  chat: boolean
  offline: boolean
}) {
  const [tab, setTab] = useState('Activity')
  const active = !chat && tab === 'Chat' ? 'Activity' : tab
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
        <MonitorStream name={name} agents={agents} onWorkflows={onWorkflows} onLogs={() => setTab('Logs')} />
      )}
    </>
  )
}

function MonitorStream({ name, agents, onWorkflows, onLogs }: Pick<Props, 'agents' | 'onWorkflows'> & {
  name: string
  onLogs: () => void
}) {
  const { state, loadMore, trim } = useActivity('all', name, 'stream')
  if (state.loading) return <p>Loading activity…</p>
  if (state.error) return <p role="alert">{state.error}</p>
  if (!state.steps.length && !state.more) return <p>No recent activity.</p>
  return (
    <ActivityStream state={state} onLoadOlder={loadMore} onAtEnd={trim}
      avatarOf={id => avatarSrc({ kind: 'agent', id }, agents[id]?.avatarVersion)}
      onViewLogs={onLogs}
      onOpenRun={({ namespace, workflowId, runId }) => onWorkflows(
        namespace && workflowId && runId ? { namespace, workflowId, runId } : undefined
      )}
    />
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

function ServerDrawer({ row, refresh, close }: { row: Container; refresh: () => void; close: () => void }) {
  const log = useLogViewer('container')
  const { pending, setPending, note, confirmation } = useContainerActions([row], refresh)
  return (
    <aside className="office-drawer" aria-label="Server inspector">
      <button autoFocus aria-label="Close server" className="office-close" onClick={close}>×</button>
      <strong>{row.name}</strong>
      <div><b className="office-server-group">{row.group}</b> {status(row)}</div>
      <span>CPU {cpu(row.cpuPercent)} · RAM {memory(row.memoryBytes)}</span>
      <span>Uptime {formatUptime(row.startedAt) ?? '—'} · Restarts {row.restartCount}</span>
      <div className="office-actions">
        <button aria-pressed={!!log.agent} onClick={() => log.toggle(row.id)}>Logs</button>
        {!row.actions.length && <small>Read only</small>}
        {!pending && row.actions.map(action =>
          <button key={action} onClick={() => setPending({ row, action })}>{verbs[action]}</button>)}
      </div>
      {confirmation}
      {!pending && note && <div role="status">{note}</div>}
      {log.agent && <LogViewer agentName={row.name} log={log} />}
    </aside>
  )
}
