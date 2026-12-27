import type { ActivityItem, AgentState, WorkflowSummary } from '../types'

export type Point = { x: number; y: number }
type Agent = Pick<AgentState, 'agentName' | 'displayName' | 'model' | 'role' | 'currentTaskId' | 'effectiveStatus'>
export type Turn = Pick<ActivityItem, 'id' | 'kind' | 'agent' | 'sender' | 'status' | 'origin' | 'lastStep' | 'namespace' | 'runId'>
export type Gate = Pick<WorkflowSummary, 'workflowId' | 'runId' | 'namespace'>
export const OFFICE_WIDTH = 288
export const DESK_COLUMNS = 4
// Leave room for a full sprite and an approval badge at the top of its bounce.
const LOUNGE_ROW_GAP = 52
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

export function officeLayout(agents: readonly Agent[], turns: readonly Turn[], gates: readonly Gate[]) {
  const ordered = [...agents].sort((a, b) => a.agentName < b.agentName ? -1 : a.agentName === b.agentName ? 0 : 1)
  const loungeRows = Math.max(1, Math.ceil(ordered.length / 8))
  const deskTop = 133 + LOUNGE_ROW_GAP * (loungeRows - 1)
  const newest = [...turns].filter(turn => turn.kind === 'turn' && turn.agent).sort((a, b) => b.id - a.id)
  const active = new Map<string, Turn>()
  for (const turn of newest) {
    const name = turn.agent!.toLowerCase()
    if (turn.status === 'running' && !active.has(name)) active.set(name, turn)
  }
  const known = new Map(ordered.map(agent => [agent.agentName.toLowerCase(), agent.agentName]))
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
    width: OFFICE_WIDTH,
    height: deskTop + Math.max(1, Math.ceil(ordered.length / DESK_COLUMNS)) * 68 + 7,
    deskTop,
    agents: ordered.map((agent, index) => {
      const key = agent.agentName.toLowerCase()
      const gate = approvals.get(key)
      const turn = active.get(key)
      const status = agent.effectiveStatus.toLowerCase()
      const mode = status !== 'idle' && status !== 'busy' ? 'away' : turn || status === 'busy' ? 'work' : 'lounge'
      const desk = { x: 36 + index % DESK_COLUMNS * 72, y: deskTop + Math.floor(index / DESK_COLUMNS) * 68 }
      const lounge = { x: 29 + index % 8 * 23, y: 92 + Math.floor(index / 8) * LOUNGE_ROW_GAP }
      const seed = agentAccent(agent.agentName)
      return {
        agent, mode, gate, desk, lounge, seed, color: palette[seed % palette.length],
        target: mode === 'lounge' ? lounge : desk,
        task: mode === 'work' ? activityLabel(turn) : mode === 'away' ? 'Away from desk' : 'In the Coffee Lounge',
      } as const
    }),
  }
}

export type Office = ReturnType<typeof officeLayout>
export type OfficeAgent = Office['agents'][number]

/** A new turn can be linked to a known active sender or to an active peer on the same run. */
export function delegationPulses(previous: readonly Turn[], current: readonly Turn[]) {
  const seen = new Set(previous.map(turn => turn.id))
  return current.flatMap(turn => {
    if (turn.kind !== 'turn' || turn.status !== 'running' || !turn.agent || seen.has(turn.id)) return []
    const to = turn.agent.toLowerCase()
    const peers = current.filter(p => p.kind === 'turn' && p.status === 'running' && p.agent && p.agent.toLowerCase() !== to)
    const from = peers.find(p => p.agent!.toLowerCase() === turn.sender?.toLowerCase())
      ?? peers.find(p => turn.runId && turn.namespace && p.runId === turn.runId && p.namespace === turn.namespace)
    return from ? [{ from: from.agent!.toLowerCase(), to }] : []
  })
}

export interface OfficeHit {
  x: number
  y: number
  width: number
  height: number
  name: string
  gate?: Gate
}

export function hitTest(hits: readonly OfficeHit[], { x, y }: Point): OfficeHit | undefined {
  for (let i = hits.length - 1; i >= 0; i--) {
    const hit = hits[i]
    if (x >= hit.x && x < hit.x + hit.width && y >= hit.y && y < hit.y + hit.height) return hit
  }
}
