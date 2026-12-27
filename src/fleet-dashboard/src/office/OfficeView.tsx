import { useEffect, useRef, useState, type MouseEvent } from 'react'
import type { AgentState, WorkflowSummary } from '../types'
import { useActivity } from '../hooks/useActivity'
import { delegationPulses, hitTest, officeLayout, type Gate, type OfficeHit, type Point, type Turn } from './officeState'
import { drawOffice } from './drawOffice'
import './office.css'

interface Props {
  agents: readonly AgentState[]
  waiting: readonly WorkflowSummary[]
  chatAgents: ReadonlySet<string>
  onAgents: (name: string) => void
  onActivity: () => void
  onChat: (name: string) => void
  onWorkflows: (gate?: Gate) => void
}

export default function OfficeView({ agents, waiting, chatAgents, onAgents, onActivity, onChat, onWorkflows }: Props) {
  const { state } = useActivity('all', '', 'cards')
  const [selected, setSelected] = useState<string | null>(null)
  const canvas = useRef<HTMLCanvasElement>(null)
  const viewport = useRef<HTMLDivElement>(null)
  const hits = useRef<OfficeHit[]>([])
  const positions = useRef(new Map<string, Point>())
  const previous = useRef<readonly Turn[] | null>(null)
  const clock = useRef(0)
  const flights = useRef<{ from: Point; to: Point; start: number }[]>([])
  const office = officeLayout(agents, [...state.working, ...state.pinned, ...state.feed], waiting)
  const inspected = office.agents.find(a => a.agent.agentName === selected) ?? office.agents[0]

  useEffect(() => {
    const element = canvas.current
    const container = viewport.current
    const ctx = element?.getContext('2d')
    if (!element || !container || !ctx) return
    const resize = () => {
      const scale = Math.max(1, Math.min(3, Math.floor(container.clientWidth / office.width)))
      element.style.width = `${office.width * scale}px`
      element.style.height = `${office.height * scale}px`
    }
    const observer = new ResizeObserver(resize)
    observer.observe(container)
    resize()
    return () => observer.disconnect()
  }, [office.width, office.height])

  useEffect(() => {
    if (!state.live || state.loading) {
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
  }, [office.agents, state.live, state.loading, state.working])

  useEffect(() => {
    const ctx = canvas.current?.getContext('2d')
    if (!ctx) return
    ctx.imageSmoothingEnabled = false
    const media = window.matchMedia('(prefers-reduced-motion: reduce)')
    const points = positions.current
    const names = new Set(office.agents.map(a => a.agent.agentName))
    for (const name of points.keys()) if (!names.has(name)) points.delete(name)
    let raf = 0, last: number | undefined
    const render = (dt: number) => {
      for (const a of office.agents) {
        const name = a.agent.agentName
        const old = points.get(name)
        if (!old || media.matches || a.mode === 'away') {
          points.set(name, a.target)
          continue
        }
        const dx = a.target.x-old.x, dy = a.target.y-old.y
        const distance = Math.hypot(dx,dy)
        const step = distance ? Math.min(1, dt*0.095/distance) : 1
        points.set(name, { x:old.x+dx*step, y:old.y+dy*step })
      }
      clock.current += dt
      flights.current = media.matches ? [] : flights.current.filter(p => clock.current-p.start<880)
      hits.current = drawOffice(ctx, office, points, inspected?.agent.agentName ?? null,
        media.matches ? 0 : clock.current,
        flights.current.map(p => ({ ...p, progress:(clock.current-p.start)/880 })))
    }
    const frame = (now: number) => {
      render(last === undefined ? 0 : Math.min(now-last,40))
      last = now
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
    sync()
    return () => {
      cancelAnimationFrame(raf)
      document.removeEventListener('visibilitychange',sync)
      media.removeEventListener('change',sync)
    }
  }, [office, inspected])

  function inspect(event: MouseEvent<HTMLCanvasElement>) {
    const bounds = event.currentTarget.getBoundingClientRect()
    const hit = hitTest(hits.current, {
      x: (event.clientX-bounds.left)*office.width/bounds.width,
      y: (event.clientY-bounds.top)*office.height/bounds.height,
    })
    if (hit?.gate) onWorkflows(hit.gate)
    else if (hit) setSelected(hit.name)
  }

  return (
    <section className="office-page" aria-label="Office">
      <header className="office-heading">
        <div><h1>Office</h1><p>Watch your fleet at work. Select an agent to inspect their desk.</p></div>
        <span className={state.live ? 'office-live' : ''}>{state.error ? 'Activity unavailable' : state.live ? 'Live activity' : 'Connecting to activity…'}</span>
      </header>
      <div className="office-stage" ref={viewport}>
        <canvas ref={canvas} width={office.width} height={office.height} onClick={inspect} aria-hidden="true" />
      </div>
      <div className="office-legend">
        <span>{office.agents.filter(a => a.mode === 'work').length} working · {office.agents.filter(a => a.mode === 'lounge').length} on break</span>
        {waiting.length > 0 && <button type="button" className="btn btn-s" onClick={() => onWorkflows()}>! {waiting.length} awaiting a decision</button>}
      </div>
      {office.agents.length > 0 && (
        <div className="office-roster" aria-label="Office roster" role="group">
          {office.agents.map(a => <button key={a.agent.agentName} type="button" className="btn btn-s"
            aria-pressed={inspected === a} onClick={() => setSelected(a.agent.agentName)}>
            <span className="office-chip" style={{ backgroundColor: a.color }} aria-hidden="true" />
            {a.agent.displayName || a.agent.agentName}{a.gate ? ' !' : ''}
          </button>)}
        </div>
      )}
      {inspected ? (
        <div className="office-hud" aria-label="Selected agent">
          <div className="office-agent">
            <strong>{inspected.agent.displayName || inspected.agent.agentName}</strong>
            <span>{[inspected.agent.role, inspected.agent.model].filter(Boolean).join(' · ') || 'Model not reported'}</span>
            <span>{inspected.gate ? 'Awaiting decision' : inspected.mode === 'work' ? 'Working' : inspected.agent.effectiveStatus} · {inspected.task}</span>
          </div>
          <div className="office-actions">
            <button type="button" className="btn btn-s" onClick={() => onAgents(inspected.agent.agentName)}>Agents</button>
            <button type="button" className="btn btn-s" onClick={onActivity}>Activity</button>
            {chatAgents.has(inspected.agent.agentName) && <button type="button" className="btn btn-s" onClick={() => onChat(inspected.agent.agentName)}>Chat</button>}
            {inspected.gate && <button type="button" className="btn btn-s" onClick={() => onWorkflows(inspected.gate)}>Workflows</button>}
          </div>
        </div>
      ) : <p className="office-empty">No agents yet. Provision an agent to give it a desk.</p>}
    </section>
  )
}
