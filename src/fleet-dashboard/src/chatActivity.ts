// Which chat threads have moved on since this browser last showed them.
//
// "Moved on" is all it claims, the same as the phone app: the newest event may be the agent's
// answer, a message sent from the phone, or progress on a turn still running. The page says there
// is something to look at, never what it is and never how many.
//
// How far each thread was shown is kept in this browser only. The first time a browser reads the
// list it takes every thread as read up to where it stands, so a new browser does not open with
// every old conversation marked.
//
// Free of JSX and of `window`, so `node --test` can run it; the hook that gives it the browser's
// fetch and storage is hooks/useChatActivity.ts.

import { readChatAgents, readThreads } from './chatProtocol.ts'
import { roomsOf } from './chatRooms.ts'
import type { ChatAgent, ThreadSummary } from './chatProtocol'

/** Where the seq each thread was shown up to is kept, by agent name (a room by its `roomRef`). */
export const SEEN_KEY = 'fleet.chat.seen'

export function seenKeyFor(principalId?: string): string {
  return principalId ? `fleet.chat.${principalId}.seen` : SEEN_KEY
}

type SeenStorage = Pick<Storage, 'getItem' | 'setItem'> | null

/** The kept positions, or null when this browser has never kept any (or cannot). */
export function readSeen(storage: SeenStorage, key = SEEN_KEY): Record<string, number> | null {
  let raw: string | null
  try { raw = storage?.getItem(key) ?? null } catch { return null }
  if (raw === null) return null
  try {
    const value: unknown = JSON.parse(raw)
    if (!value || typeof value !== 'object' || Array.isArray(value)) return {}
    const seen: Record<string, number> = {}
    for (const [agent, seq] of Object.entries(value)) {
      if (typeof seq === 'number' && Number.isSafeInteger(seq) && seq >= 0) seen[agent] = seq
    }
    return seen
  } catch {
    return {}
  }
}

export function writeSeen(storage: SeenStorage, seen: Record<string, number>, key = SEEN_KEY): void {
  try { storage?.setItem(key, JSON.stringify(seen)) } catch { /* kept for this page only */ }
}

/** Whether a thread holds something this browser has not shown. */
export function isUnread(thread: ThreadSummary | undefined, seen: number | undefined): boolean {
  return thread !== undefined && thread.nextSeq - 1 > (seen ?? 0)
}

export interface ChatActivity {
  /** Whether this deployment has chat. Null until the orchestrator has said. */
  available: boolean | null
  agents: ChatAgent[]
  /** By agent name; a room (#877) by its `roomRef`. */
  threads: Record<string, ThreadSummary>
  /** The list of threads has been read: a room that is not in it is closed, or not the person's. */
  listed: boolean
  /** The seq each thread was shown up to, by agent name. */
  seen: Record<string, number>
}

/** The agents, of those that can be chatted with, whose thread has moved on. */
export function unreadAgents(activity: ChatActivity): string[] {
  return activity.agents
    .map(a => a.agentName)
    .filter(name => isUnread(activity.threads[name], activity.seen[name]))
}

/** The rooms that have moved on, leaving out those the person muted. */
export function unreadRooms(activity: ChatActivity): string[] {
  return roomsOf(activity.threads)
    .filter(thread => !thread.room.muted && isUnread(thread, activity.seen[thread.agent]))
    .map(thread => thread.agent)
}

export interface ActivityDeps {
  fetch(url: string, init?: RequestInit): Promise<Response>
  storage: SeenStorage
  principalId?: string
}

export class ChatActivityStore {
  private state: ChatActivity = { available: null, agents: [], threads: {}, listed: false, seen: {} }
  private listeners = new Set<() => void>()
  /** Whether this browser had positions kept before this page. False until the first list is read. */
  private baselined: boolean
  private refreshing: Promise<void> | null = null
  /** Counts the rooms put in or taken out here, so a list asked for before one does not undo it. */
  private roomEdits = 0
  private readonly deps: ActivityDeps
  private readonly seenKey: string

  constructor(deps: ActivityDeps) {
    this.deps = deps
    this.seenKey = seenKeyFor(deps.principalId)
    const kept = readSeen(deps.storage, this.seenKey)
    this.baselined = kept !== null
    if (kept) this.state = { ...this.state, seen: kept }
  }

  subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener)
    return () => { this.listeners.delete(listener) }
  }

  snapshot = (): ChatActivity => this.state

  /** Read who can be chatted with and where each thread stands. One read at a time. */
  refresh(): Promise<void> {
    this.refreshing ??= this.read().finally(() => { this.refreshing = null })
    return this.refreshing
  }

  private async read(): Promise<void> {
    const edits = this.roomEdits
    const agents = await this.json('/api/chat/agents')
    if (!agents) return
    const answer = readChatAgents(agents.status, agents.body)
    // An orchestrator that could not answer says nothing about chat: what was read before stands.
    if (answer.status !== 'ok') return
    if (!answer.available) {
      this.set({ available: false, agents: [] })
      return
    }
    this.set({ available: true, agents: answer.agents })

    const list = await this.json('/v1/conversations')
    const fetched = list?.status === 200 ? readThreads(list.body) : null
    if (!fetched || edits !== this.roomEdits) return

    // A thread this page is showing live can be ahead of what the list just said.
    const threads: Record<string, ThreadSummary> = { ...fetched }
    for (const [agent, held] of Object.entries(this.state.threads)) {
      const read = threads[agent]
      if (read && read.conversationId === held.conversationId && held.nextSeq > read.nextSeq) {
        threads[agent] = { ...held, ...(read.room ? { room: read.room } : {}) }
      }
    }

    if (!this.baselined) {
      this.baselined = true
      const seen: Record<string, number> = { ...this.state.seen }
      for (const thread of Object.values(threads)) seen[thread.agent] = Math.max(seen[thread.agent] ?? 0, thread.nextSeq - 1)
      writeSeen(this.deps.storage, seen, this.seenKey)
      this.set({ threads, seen, listed: true })
      return
    }
    this.set({ threads, listed: true })
  }

  /**
   * The thread this page shows live has reached `lastSeq`, and this is its newest message: null for
   * none, absent when this page cannot say.
   */
  noteThread(
    agent: string, conversationId: string, lastSeq: number, at: number | null, lastMessage?: ThreadSummary['lastMessage'] | null,
  ): void {
    const held = this.state.threads[agent]
    if (held && held.conversationId === conversationId && held.nextSeq > lastSeq) return
    const sameConversation = held?.conversationId === conversationId
    const newest = lastMessage === undefined && sameConversation ? held.lastMessage : lastMessage
    const prevAt = sameConversation ? held.lastActivityAt : null
    const nextAt = at !== null && prevAt !== null ? Math.max(at, prevAt) : (at ?? prevAt)
    this.set({
      threads: {
        ...this.state.threads,
        [agent]: {
          conversationId, agent, nextSeq: lastSeq + 1, lastActivityAt: nextAt,
          ...(newest ? { lastMessage: newest } : {}),
          ...(sameConversation && held.room ? { room: held.room } : {}),
        },
      },
    })
  }

  /** A room as the chat service just answered it was made, or changed. */
  putRoom(room: ThreadSummary): void {
    this.roomEdits++
    this.set({ threads: { ...this.state.threads, [room.agent]: room } })
  }

  /** A room the person is no longer in, or that is closed. */
  dropRoom(ref: string): void {
    this.roomEdits++
    const threads = { ...this.state.threads }
    delete threads[ref]
    this.set({ threads, listed: true })
  }

  /** The thread has been shown up to `seq`. Never moves a position back. */
  markSeen(agent: string, seq: number): void {
    if (seq <= (this.state.seen[agent] ?? 0)) return
    // Another tab may have moved other threads on since this one read the positions.
    const seen: Record<string, number> = { ...this.state.seen, [agent]: seq }
    for (const [name, kept] of Object.entries(readSeen(this.deps.storage, this.seenKey) ?? {})) {
      if (kept > (seen[name] ?? 0)) seen[name] = kept
    }
    this.baselined = true
    writeSeen(this.deps.storage, seen, this.seenKey)
    this.set({ seen })
  }

  /** Another tab changed the kept positions: take the further of each. */
  reloadSeen(): void {
    const kept = readSeen(this.deps.storage, this.seenKey)
    if (!kept) return
    const seen: Record<string, number> = { ...this.state.seen }
    let changed = false
    for (const [agent, seq] of Object.entries(kept)) {
      if (seq > (seen[agent] ?? 0)) { seen[agent] = seq; changed = true }
    }
    if (changed) this.set({ seen })
  }

  private async json(url: string): Promise<{ status: number; body: unknown } | null> {
    try {
      const response = await this.deps.fetch(url)
      let body: unknown = null
      try { body = await response.json() } catch { /* the status decides */ }
      return { status: response.status, body }
    } catch {
      return null
    }
  }

  private set(patch: Partial<ChatActivity>): void {
    this.state = { ...this.state, ...patch }
    for (const listener of this.listeners) listener()
  }
}

// ── how an agent is doing, beside its name ──────────────────────────────────

/** What the chat list needs of an agent as the fleet reports it. */
export interface AgentStanding {
  /** A dot colour: `green`, `yellow`, `red` or `grey`. */
  dot: 'green' | 'yellow' | 'red' | 'grey'
  text: string
  /** Whether a message sent now will sit unanswered until someone starts the agent. */
  down: boolean
}

/**
 * How an agent is doing, in a few words: an agent that is down will not answer, and that is worth
 * knowing before writing to it. Null where the fleet does not list the agent.
 */
export function agentStanding(agent: { effectiveStatus: string; currentTask: string | null } | undefined): AgentStanding | null {
  if (!agent) return null
  if (agent.effectiveStatus === 'dead') return { dot: 'red', text: 'Offline', down: true }
  const task = (agent.currentTask ?? '').trim().split('\n')[0]
  if (task) return { dot: 'green', text: `Working: ${task.length > 90 ? `${task.slice(0, 90)}…` : task}`, down: false }
  if (agent.effectiveStatus === 'stale') return { dot: 'yellow', text: 'Not heard from lately', down: false }
  return { dot: 'green', text: 'Idle', down: false }
}

/** How much of a message a list shows. The chat service sends no more than this either. */
const PREVIEW_CHARS = 160

/**
 * A thread's newest message as one line for a list: the person's own messages are marked as
 * theirs, and a message that was files only is said to be that. Null when the thread has none.
 */
export function threadPreview(thread: ThreadSummary | undefined): string | null {
  const last = thread?.lastMessage
  if (!last) return null
  const line = last.text.replace(/\s+/g, ' ').trim()
  const words = line === '' ? 'Sent a file' : line.length > PREVIEW_CHARS ? `${line.slice(0, PREVIEW_CHARS)}…` : line
  return last.fromUser ? `You: ${words}` : words
}

function activityTime(thread: ThreadSummary | undefined): number | null {
  const at = thread?.lastActivityAt
  return typeof at === 'number' && Number.isFinite(at) ? at : null
}

function compareNames(a: string, b: string): number {
  const lowerA = a.toLowerCase()
  const lowerB = b.toLowerCase()
  if (lowerA !== lowerB) return lowerA < lowerB ? -1 : 1
  if (a !== b) return a < b ? -1 : 1
  return 0
}

/**
 * Orders chat agents by most recent thread activity first (`lastActivityAt` descending).
 * Agents without a conversation or `lastActivityAt` appear after active ones; ties break
 * case-insensitively by display name, then agent name.
 */
export function sortChatAgents(
  agents: readonly ChatAgent[],
  threads: Readonly<Record<string, ThreadSummary>>,
): ChatAgent[] {
  return [...agents].sort((a, b) => {
    const aAt = activityTime(threads[a.agentName])
    const bAt = activityTime(threads[b.agentName])
    if (aAt !== bAt) {
      if (aAt === null) return 1
      if (bAt === null) return -1
      return bAt - aAt
    }
    const labelDiff = compareNames(a.displayName || a.agentName, b.displayName || b.agentName)
    if (labelDiff !== 0) return labelDiff
    return compareNames(a.agentName, b.agentName)
  })
}
