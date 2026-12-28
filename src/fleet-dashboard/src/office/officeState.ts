import type { ActivityItem, AgentState, WorkflowSummary } from '../types'

type Agent = Pick<AgentState, 'agentName' | 'displayName' | 'model' | 'role' | 'currentTaskId' | 'effectiveStatus'> & {
  credentialProvider?: string | null
  registeredAt?: string | null
  containerStartedAt?: string | null
}
export type Turn = Pick<ActivityItem, 'id' | 'kind' | 'agent' | 'sender' | 'status' | 'origin' | 'lastStep' | 'namespace' | 'runId'> & { endedAt?: string | null }
export type Gate = Pick<WorkflowSummary, 'workflowId' | 'runId' | 'namespace'>
export type WorkflowRef = Pick<WorkflowSummary, 'workflowId' | 'runId' | 'namespace' | 'title'>
export const palette = ['#60d5ac', '#f5b77d', '#a6a0ee', '#77beda', '#ef8ca6', '#bad17b']

export function shortLabel(text: string, max: number): string {
  const chars = Array.from(text.trim().replace(/\s+/g, ' '))
  return chars.length > max ? chars.slice(0, max - 1).join('') + '…' : chars.join('')
}

export function activityLabel(turn?: Turn): string {
  if (turn?.origin === 'chat' || turn?.origin === 'telegram') return 'Chatting...'
  // lastStep is the card's already-redacted tool/phase label. No titles, messages,
  // result bodies, or heartbeat task text (which can contain a chat prompt).
  return turn?.lastStep ? shortLabel(turn.lastStep, 34) || 'Working...' : 'Working...'
}

export function agentAccent(name: string): number {
  let seed = 0
  for (const ch of name) seed = (Math.imul(seed, 31) + ch.charCodeAt(0)) >>> 0
  return seed
}

function matchWorkflow(workflows: readonly WorkflowRef[], turn: Turn | undefined, gate: Gate | undefined, currentTaskId: string | null | undefined) {
  if (turn && turn.runId && turn.namespace) {
    const match = workflows.find(wf => wf.runId === turn.runId && wf.namespace === turn.namespace)
    if (match) return match
  }
  if (gate) {
    const match = workflows.find(wf => wf.runId === gate.runId && wf.namespace === gate.namespace)
    if (match) return match
  }
  if (currentTaskId) {
    return workflows.find(wf => currentTaskId === wf.workflowId || currentTaskId.startsWith(wf.workflowId + '/'))
  }
  return undefined
}

export function officeLayout(agents: readonly Agent[], turns: readonly Turn[], gates: readonly Gate[], showOffline = false, now = Date.now(), workflows: readonly WorkflowRef[] = []) {
  const provisioned = agents.filter(a => a.effectiveStatus.toLowerCase() !== 'not_provisioned')
  const ordered = (showOffline ? [...agents] : provisioned).sort((a, b) => a.agentName < b.agentName ? -1 : a.agentName === b.agentName ? 0 : 1)
  const newest = [...turns].filter(turn => turn.kind === 'turn' && turn.agent).sort((a, b) => b.id - a.id)
  const active = new Map<string, Turn>()
  const completed = new Map<string, number>()
  const trails = new Map<string, string[]>()
  const seen = new Set<number>()
  for (const turn of newest) {
    // Running turns can appear in both working and pinned.
    if (seen.has(turn.id)) continue
    seen.add(turn.id)
    const name = turn.agent!.toLowerCase()
    if (turn.endedAt && turn.status !== 'running' && turn.status !== 'waiting') {
      const end = Date.parse(turn.endedAt)
      if (Number.isFinite(end) && end > (completed.get(name) ?? 0)) completed.set(name, end)
    }
    if (turn.status === 'running' && !active.has(name)) {
      active.set(name, turn)
      continue
    }
    const trail = trails.get(name) ?? []
    if (trail.length === 4) continue
    const label = turn.origin === 'chat' || turn.origin === 'telegram' || !turn.lastStep?.trim()
      ? turn.origin : activityLabel(turn)
    trail.push(shortLabel(turn.status + ' · ' + label, 34))
    trails.set(name, trail)
  }
  const known = new Map(ordered.map(agent => [agent.agentName.toLowerCase(), agent.agentName]))
  const peers = new Map(provisioned.map(agent => [agent.agentName.toLowerCase(), agent.agentName]))
  const approvals = new Map<string, Gate>()
  for (const gate of gates) {
    const related = newest.filter(turn => turn.runId === gate.runId && turn.namespace === gate.namespace)
    const sender = related.find(turn => turn.sender && known.has(turn.sender.toLowerCase()))?.sender
    const owner = sender
      || related.find(turn => known.has(turn.agent!.toLowerCase()))?.agent
      || ordered.find(agent => agent.currentTaskId === gate.workflowId || agent.currentTaskId?.startsWith(gate.workflowId + '/'))?.agentName
    if (owner && !approvals.has(owner.toLowerCase())) approvals.set(owner.toLowerCase(), gate)
  }
  return {
    offline: agents.length - provisioned.length,
    agents: ordered.map((agent) => {
      const key = agent.agentName.toLowerCase()
      const gate = approvals.get(key)
      const turn = active.get(key)
      // Only link provisioned peers, never a chat sender or arbitrary card text.
      let handoff: string | undefined
      if (turn && (turn.origin === 'workflow' || turn.origin === 'relay' || turn.origin === 'consultation')) {
        handoff = peers.get(turn.sender?.toLowerCase() ?? '')
        if (!handoff && turn.runId) {
          const prior = newest.find(t => t.id < turn.id && t.runId === turn.runId &&
            t.namespace === turn.namespace && t.agent?.toLowerCase() !== key)
          handoff = peers.get(prior?.agent?.toLowerCase() ?? '')
        }
      }
      const status = agent.effectiveStatus.toLowerCase()
      const mode = status !== 'idle' && status !== 'busy' ? 'away' : turn || status === 'busy' ? 'work' : 'lounge'
      const since = completed.get(key) ?? (Date.parse(agent.registeredAt ?? '') || Date.parse(agent.containerStartedAt ?? ''))
      const minutes = mode === 'lounge' && Number.isFinite(since) ? Math.max(0, Math.floor((now - since) / 60_000)) : null
      const provider = agent.credentialProvider || agent.model || ''
      const seed = agentAccent(agent.agentName)
      const color = palette[agentAccent(provider + ':' + agent.role) % palette.length]
      const privateTurn = turn?.origin === 'chat' || turn?.origin === 'telegram'
      const matched = mode === 'work' || gate ? (privateTurn ? undefined : matchWorkflow(workflows, turn, gate, agent.currentTaskId)) : undefined
      return {
        agent, mode, gate, seed, color,
        handoff: mode === 'work' && handoff !== agent.agentName ? handoff : null,
        idleMinutes: minutes,
        idleLabel: minutes === null ? '' : 'Idle · ' + (minutes < 60 ? minutes + 'm' : Math.floor(minutes / 60) + 'h'),
        trail: trails.get(key) ?? [],
        task: mode === 'work' ? activityLabel(turn) : mode === 'away' ? 'Away from desk' : 'In the Coffee Lounge',
        workflowTitle: matched ? shortLabel(matched.title?.trim() || matched.workflowId, 34) : undefined,
      } as const
    }),
  }
}

export type Office = ReturnType<typeof officeLayout>
export type OfficeAgent = Office['agents'][number]

export async function toggleFullscreen(page: HTMLElement, active: boolean) {
  if (active) {
    if (document.fullscreenElement === page) await document.exitFullscreen()
    return false
  }
  try {
    await page.requestFullscreen?.()
  } catch {
    // Embedded dashboards may expose the API but deny the request. Use fixed positioning.
  }
  return true
}
