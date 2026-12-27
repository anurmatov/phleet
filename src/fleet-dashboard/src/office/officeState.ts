import type { ActivityItem, AgentState, WorkflowSummary } from '../types'

export type Point = { x: number; y: number }
type Agent = Pick<AgentState, 'agentName' | 'displayName' | 'model' | 'role' | 'currentTaskId' | 'effectiveStatus'> & { credentialProvider?: string | null }
export type Turn = Pick<ActivityItem, 'id' | 'kind' | 'agent' | 'sender' | 'status' | 'origin' | 'lastStep' | 'namespace' | 'runId'>
export type Gate = Pick<WorkflowSummary, 'workflowId' | 'runId' | 'namespace'>
// A step along either aisle has the same depth. Screen y is proportional to ix + iy.
export function project(ix: number, iy: number, rows: number): Point {
  return { x: 12 + (rows + ix - iy) * 66, y: 84 + (ix + iy) * 40 }
}

export function fitRoom(room: { width: number; height: number }, width: number, height: number) {
  const scale = Math.min(width / room.width, height / room.height)
  return { scale, x: (width-room.width*scale)/2, y: (height-room.height*scale)/2 }
}

export function monitorTail(lines: readonly string[]) {
  return lines.slice(-20).join('\n').trimEnd().split(/\r?\n/).slice(-20).join('\n')
}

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

export function officeLayout(agents: readonly Agent[], turns: readonly Turn[], gates: readonly Gate[], showOffline = false) {
  const provisioned = agents.filter(a => a.effectiveStatus.toLowerCase() !== 'not_provisioned')
  const ordered = (showOffline ? [...agents] : provisioned).sort((a, b) => a.agentName < b.agentName ? -1 : a.agentName === b.agentName ? 0 : 1)
  const columns = Math.max(2, Math.ceil(Math.sqrt(ordered.length)))
  const rows = Math.max(3, Math.ceil(ordered.length / columns))
  const seatsAcross = Math.max(2, Math.ceil(ordered.length / (rows * 2)))
  const loungeWidth = 1 + seatsAcross * 0.36
  const span = columns + loungeWidth + rows
  const newest = [...turns].filter(turn => turn.kind === 'turn' && turn.agent).sort((a, b) => b.id - a.id)
  const active = new Map<string, Turn>()
  const trails = new Map<string, string[]>()
  const seen = new Set<number>()
  for (const turn of newest) {
    // Running turns can appear in both working and pinned.
    if (seen.has(turn.id)) continue
    seen.add(turn.id)
    const name = turn.agent!.toLowerCase()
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
    width: span * 66 + 24, height: span * 40 + 110,
    rows, loungeWidth, columns, offline: agents.length - provisioned.length,
    agents: ordered.map((agent, index) => {
      const key = agent.agentName.toLowerCase()
      const gate = approvals.get(key)
      const turn = active.get(key)
      const status = agent.effectiveStatus.toLowerCase()
      const mode = status !== 'idle' && status !== 'busy' ? 'away' : turn || status === 'busy' ? 'work' : 'lounge'
      const row = Math.floor(index / columns)
      const desk = project(loungeWidth + index % columns + 0.5, row + 0.5, rows)
      const seatRow = Math.floor(index / seatsAcross)
      const lounge = project(0.82 + index % seatsAcross * 0.36, 0.66 + seatRow * 0.4, rows)
      const aisle = project(loungeWidth, row + 0.95, rows)
      const chair = { x: desk.x - 18, y: desk.y + 5 }
      const provider = agent.credentialProvider || agent.model || ''
      const seed = agentAccent(agent.agentName)
      const color = palette[agentAccent(provider + ':' + agent.role) % palette.length]
      return {
        agent, mode, gate, desk, lounge, seed, color, aisle, chair,
        trail: trails.get(key) ?? [],
        target: mode === 'lounge' ? lounge : chair,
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
  kind?: 'desk' | 'sprite' | 'plate' | 'bubble' | 'monitor'
  // Sloping top edge of a monitor, or the two half-axes of the desktop.
  slope?: number
  diamond?: boolean
}

export function hitTest(hits: readonly OfficeHit[], { x, y }: Point): OfficeHit | undefined {
  for (let i = hits.length - 1; i >= 0; i--) {
    const hit = hits[i]
    const dx = x - hit.x, dy = y - hit.y - dx * (hit.slope ?? 0)
    if (dx < 0 || dx >= hit.width || dy < 0 || dy >= hit.height) continue
    if (hit.diamond && Math.abs(dx/hit.width - 0.5) + Math.abs(dy/hit.height - 0.5) > 0.5) continue
    return hit
  }
}

export function overlaps(a: OfficeHit, b: OfficeHit) {
  return a.x < b.x+b.width && b.x < a.x+a.width && a.y < b.y+b.height && b.y < a.y+a.height
}

// Reserve the full bounce, not just this frame. Never cover a moving sprite.
export function bubbleSlot(a: OfficeAgent, occupied: OfficeHit[]): OfficeHit | undefined {
  const width = a.gate ? 20 : 52
  for (const [dx, dy] of [[0,-47], [-18,-47], [18,-47], [39,-24], [-39,-24]]) {
    const slot: OfficeHit = { name: a.agent.agentName, gate: a.gate, kind: 'bubble',
      x: a.desk.x + dx - width/2, y: a.desk.y + dy, width, height: 15 }
    if (!occupied.some(b => overlaps(slot, b))) return slot
  }
}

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
