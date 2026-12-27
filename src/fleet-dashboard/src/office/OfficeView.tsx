import { lazy, Suspense, useEffect, useRef, useState, type MouseEvent } from 'react'
import type { ActivityItem, AgentConfig, AgentState, WorkflowSummary } from '../types'
import { apiGet } from '../utils'
import ChatView from '../components/ChatView'
import { Elapsed, Step } from '../components/ActivityCard'
import { useActivity, type Activity } from '../hooks/useActivity'
import { useLogViewer } from '../hooks/useLogViewer'
import { delegationPulses, fitRoom, monitorTail, toggleFullscreen, hitTest, officeLayout, type Gate, type OfficeHit, type Point, type Turn } from './officeState'
import { drawOffice } from './drawOffice'
import './office.css'

const WalkView = lazy(() => import('./WalkView'))

interface Props {
  principalId: string
  agents: Record<string, AgentState>
  waiting: readonly WorkflowSummary[]
  chatAgents: ReadonlySet<string>
  onAgents: (name: string) => void
  onChat: (name: string) => void
  onWorkflows: (gate?: Gate) => void
}

export default function OfficeView({ principalId, agents, waiting, chatAgents, onAgents, onChat, onWorkflows }: Props) {
  const activity = useActivity('all', '', 'cards')
  const { state } = activity
  const [selected, setSelected] = useState<string | null>(null)
  const canvas = useRef<HTMLCanvasElement>(null)
  const [walk, setWalk] = useState(false)
  const [showOffline, setShowOffline] = useState(false)
  const [fullscreen, setFullscreen] = useState(false)
  const page = useRef<HTMLElement>(null)
  const walks = useRef(new Map<string, { mode: string; route: Point[] }>())
  const fit = useRef({ x:0, y:0, scale:1 })
  const hits = useRef<OfficeHit[]>([])
  const positions = useRef(new Map<string, Point>())
  const previous = useRef<readonly Turn[] | null>(null)
  const clock = useRef(0)
  const flights = useRef<{ from: Point; to: Point; start: number }[]>([])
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

  useEffect(() => {
    if (walk || !state.live || state.loading) {
      previous.current = null
      return
    }
    if (previous.current && !document.hidden && !window.matchMedia('(prefers-reduced-motion: reduce)').matches) {
      const desks = new Map(office.agents.map(a => [a.agent.agentName.toLowerCase(), a.desk]))
      for (const pulse of delegationPulses(previous.current, state.working)) {
        const from = desks.get(pulse.from), to = desks.get(pulse.to)
        if (from && to) flights.current.push({ from, to, start: clock.current })
      }
    }
    previous.current = state.working
  }, [walk, office.agents, state.live, state.loading, state.working])

  useEffect(() => {
    const element = canvas.current
    const ctx = element?.getContext('2d')
    if (!element || !ctx) return
    const media = window.matchMedia('(prefers-reduced-motion: reduce)')
    const points = positions.current
    const names = new Set(office.agents.map(a => a.agent.agentName))
    const paths = walks.current
    for (const name of points.keys()) if (!names.has(name)) {
      points.delete(name)
      paths.delete(name)
    }
    let raf = 0, last: number | undefined
    const render = (dt: number) => {
      for (const a of office.agents) {
        const name = a.agent.agentName
        const old = points.get(name)
        let walk = paths.get(name)
        if (!old || media.matches || a.mode === 'away' || walk?.mode === 'away') {
          points.set(name, a.target)
          paths.set(name, { mode:a.mode, route:[] })
          continue
        }
        if (walk?.mode !== a.mode) {
          const end = { x:a.chair.x-12, y:a.chair.y+21 }
          walk = { mode:a.mode, route:a.mode === 'work' ? [a.aisle,end] : [end,a.aisle] }
          paths.set(name,walk)
        }
        const goal = walk.route[0] ?? a.target
        const dx = goal.x-old.x, dy = goal.y-old.y
        const distance = Math.hypot(dx,dy)
        const step = distance ? Math.min(1, dt*0.14/distance) : 1
        if (step === 1) walk.route.shift()
        points.set(name, { x:old.x+dx*step, y:old.y+dy*step })
      }
      clock.current += dt
      flights.current = media.matches ? [] : flights.current.filter(p => clock.current-p.start<880)
      ctx.resetTransform()
      ctx.clearRect(0,0,element.width,element.height)
      const { x,y,scale } = fit.current
      ctx.setTransform(scale,0,0,scale,x,y)
      hits.current = drawOffice(ctx, office, points, inspected?.agent.agentName ?? null,
        media.matches ? 0 : clock.current,
        flights.current.map(p => ({ ...p, progress:(clock.current-p.start)/880 })))
    }
    const frame = (now: number) => {
      if (last === undefined || now-last >= 30) {
        render(last === undefined ? 0 : Math.min(now-last,40))
        last = now
      }
      raf = requestAnimationFrame(frame)
    }
    const sync = () => {
      cancelAnimationFrame(raf)
      last = undefined
      if (document.hidden) return
      render(0)
      if (!media.matches) raf = requestAnimationFrame(frame)
    }
    document.addEventListener('visibilitychange',sync)
    media.addEventListener('change',sync)
    const resize = () => {
      element.width = Math.round(element.clientWidth * window.devicePixelRatio)
      element.height = Math.round(element.clientHeight * window.devicePixelRatio)
      ctx.imageSmoothingEnabled = false
      fit.current = fitRoom(office,element.width,element.height)
      sync()
    }
    const observer = new ResizeObserver(resize)
    observer.observe(element)
    resize()
    return () => {
      observer.disconnect()
      cancelAnimationFrame(raf)
      document.removeEventListener('visibilitychange',sync)
      media.removeEventListener('change',sync)
    }
  }, [office, inspected])

  function inspect(event: MouseEvent<HTMLCanvasElement>) {
    const bounds = event.currentTarget.getBoundingClientRect()
    const {x,y,scale} = fit.current
    const hit = hitTest(hits.current, {
      x: ((event.clientX-bounds.left)*event.currentTarget.width/bounds.width-x)/scale,
      y: ((event.clientY-bounds.top)*event.currentTarget.height/bounds.height-y)/scale,
    })
    if (hit?.gate) onWorkflows(hit.gate)
    else setSelected(hit?.name ?? null)
  }

  const chat = !!selected && chatAgents.has(selected)
  const working = office.agents.filter(a => a.mode === 'work').length
  const idle = office.agents.filter(a => a.mode === 'lounge').length
  return (
    <section ref={page} className={'office-page' + (fullscreen ? ' office-full' : '')} aria-label="Office">
      {walk ? (
        <Suspense fallback={<p>Loading 3D office…</p>}>
          <WalkView agents={office.agents} inspecting={!!inspected} inspect={setSelected} exit={() => setWalk(false)} />
        </Suspense>
      ) : <canvas ref={canvas} onClick={inspect} aria-hidden="true" />}
      <header className="office-hud">
        <span className={state.live ? 'office-live' : ''} title={state.live ? 'Live activity' : 'Activity disconnected'}>
          {working} working · {idle} idle · {waiting.length} waiting
        </span>
        <button type="button" aria-pressed={!walk} onClick={() => setWalk(false)}>2.5D Iso</button>
        <button type="button" aria-pressed={walk} onClick={() => setWalk(true)}>3D Walk</button>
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
      {!walk && !office.agents.length && <p className="office-empty">No provisioned agents yet.</p>}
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
        offline ? <p>Agent offline. Logs unavailable.</p> : <MonitorTail name={name} />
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

function MonitorTail({ name }: { name: string }) {
  const { lines } = useLogViewer('agent', name)
  const terminal = useRef<HTMLPreElement>(null)
  useEffect(() => {
    if (terminal.current) terminal.current.scrollTop = terminal.current.scrollHeight
  }, [lines])
  return <pre aria-label="Last 20 log lines" ref={terminal} tabIndex={0}>{monitorTail(lines) || 'No logs available.'}</pre>
}
