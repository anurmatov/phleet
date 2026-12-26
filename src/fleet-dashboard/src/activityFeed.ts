// The owner's activity feed (#876), kept current: read, follow the socket, read again after a drop.
//
// The socket says what changed and replays nothing, so every connection is the same cycle: open it
// and hold its frames, read the cards again in place of the ones held so far, then apply the frames
// that are newer (`rev`). A card that ended while nobody listened is therefore never left "running".
//
// As cards or as a stream (#889) it is the same cycle. The stream reads the steps of all cards in
// order of time, and takes the socket's steps instead of its cards.
//
// Everything outside the page's own logic is passed in, so `node --test` drives it with fakes.

import { errorMessage } from './apiClient.ts'
import { afterClose } from './reconnect.ts'
import type { ActivityItem, ActivityStep, ActivityStreamEntry, AgentState, WorkflowSummary } from './types'

export const ACTIVITY_FILTERS = [
  { id: 'all', label: 'All' },
  { id: 'active', label: 'Active' },
  { id: 'workflows', label: 'Workflows' },
  { id: 'relays', label: 'Relays' },
  { id: 'errors', label: 'Errors' },
] as const

export type ActivityFilter = (typeof ACTIVITY_FILTERS)[number]['id']

/** How the page shows it: a card per turn and run, or their steps in order of time. */
export type ActivityLayout = 'cards' | 'stream'

/** What the page shows; `agent` is a name or empty. */
export interface ActivityQuery { filter: ActivityFilter; agent: string }

/** What an open card shows. `turns` are the agent turns of a workflow run. */
export interface ActivityDetail {
  rev: number
  steps: ActivityStep[]
  turns: ActivityItem[]
  loading: boolean
  error: string | null
}

export interface ActivityState {
  /** Running and waiting cards, newest first. */
  pinned: ActivityItem[]
  /** The cards that ended, newest first, as far down as was read. */
  feed: ActivityItem[]
  /** The stream's steps, oldest first, as far back as was read. */
  steps: ActivityStreamEntry[]
  /** The turns running now, whatever the page is filtered by. The same array until one changes. */
  working: readonly ActivityItem[]
  more: boolean
  loadingMore: boolean
  /** By card id: the open cards. */
  details: ReadonlyMap<number, ActivityDetail>
  loading: boolean
  live: boolean
  error: string | null
}

export interface ActivityDeps {
  /** A read that throws on anything but a 2xx (`apiGet`). */
  get<T>(url: string): Promise<T>
  /** Opens `/ws/activity`. The returned function closes it, and no handler runs after that. */
  openSocket(handlers: { open(): void; message(data: string): void; close(): void }): () => void
  /** Runs `fn` after `ms`; the returned function cancels it. */
  schedule(fn: () => void, ms: number): () => void
  now(): number
  random(): number
}

interface Page { items: ActivityItem[]; nextBefore: number | null }
interface StreamPage { entries: ActivityStreamEntry[]; nextBefore: string | null }
interface StepsPage { item: ActivityItem; steps: ActivityStep[]; turns: ActivityItem[]; nextAfter: number | null }

const PAGE = 100
/** How much of the feed is read again after a drop. Older rows return on paging. */
export const REFRESH_CARDS = 500

/** How many steps a page that is left open holds before it lets go of the oldest. */
export const MAX_STEPS = 1000

export const isActive = (card: Pick<ActivityItem, 'status'>): boolean => card.status === 'running' || card.status === 'waiting'

/** The server's filters, for a card or a step that arrives on the socket. */
export function matchesQuery(card: Pick<ActivityItem, 'agent' | 'origin' | 'status'>, { filter, agent }: ActivityQuery): boolean {
  if (agent ? card.agent !== agent.toLowerCase() : card.status === 'idle') return false
  switch (filter) {
    case 'active': return isActive(card)
    case 'workflows': return card.origin === 'workflow'
    case 'relays': return card.origin === 'relay'
    case 'errors': return card.status === 'failed' || card.status === 'unknown'
    default: return true
  }
}

/** The run of a card as the history panel takes it: from the lists the page holds, else what the card knows. */
export function runOf(
  card: Pick<ActivityItem, 'kind' | 'title' | 'status' | 'namespace' | 'workflowId' | 'runId' | 'startedAt' | 'endedAt'>,
  runs: readonly WorkflowSummary[],
): WorkflowSummary {
  return runs.find(run => run.namespace === card.namespace && run.runId === card.runId) ?? {
    workflowId: card.workflowId ?? '', runId: card.runId ?? '', namespace: card.namespace ?? '',
    workflowType: 'Workflow run', title: card.kind === 'run' ? card.title : null,
    status: card.kind === 'run' ? card.status : 'unknown',
    startTime: card.startedAt, closeTime: card.endedAt,
    taskQueue: null, issueNumber: null, prNumber: null, repo: null, docPrs: null, phase: null, gateRef: null,
  }
}

/** A turn that runs now: what makes its agent one at work. */
const isWorking = (card: ActivityItem): boolean => card.kind === 'turn' && card.agent !== null && card.status === 'running'

function pageParams(filter: ActivityFilter, agent: string, before: number | string | null): URLSearchParams {
  const params = new URLSearchParams({ filter, limit: String(PAGE) })
  if (agent) params.set('agent', agent)
  if (before !== null) params.set('before', String(before))
  return params
}

/** `next` over `known`, a card at a time: the higher revision stays. */
function merged(known: readonly ActivityItem[], next: readonly ActivityItem[]): ActivityItem[] {
  const cards = new Map(known.map(card => [card.id, card]))
  for (const card of next) if (card.rev >= (cards.get(card.id)?.rev ?? 0)) cards.set(card.id, card)
  return [...cards.values()].sort((a, b) => a.id - b.id)
}

export const stepKey = ({ itemId, seq }: ActivityStreamEntry): string => `${itemId}-${seq}`

/** `held` with those of `more` that are not in it, oldest first: the order of the server's pages, turned round. */
function withSteps(held: readonly ActivityStreamEntry[], more: readonly ActivityStreamEntry[]): ActivityStreamEntry[] {
  const steps = new Map([...more, ...held].map(step => [stepKey(step), step]))
  return [...steps.values()].sort((a, b) => (a.at < b.at ? -1 : a.at > b.at ? 1 : a.itemId - b.itemId || a.seq - b.seq))
}

/** An agent at work: what it does, in a word, and since when, where its turn has a card. */
export interface WorkingAgent {
  name: string
  avatarVersion: string | null
  doing: string
  since: string | null
}

/**
 * Every agent at work, once, by name: those with a running turn, and those that say they are busy,
 * such as one that does not report its turns yet.
 */
export function workingAgents(turns: readonly ActivityItem[], agents: readonly AgentState[]): WorkingAgent[] {
  const known = new Map(agents.map(agent => [agent.agentName.toLowerCase(), agent]))
  const running = new Map(turns.map(turn => [turn.agent!.toLowerCase(), turn]))
  const busy = agents.filter(agent => agent.effectiveStatus === 'busy').map(agent => agent.agentName.toLowerCase())
  return [...new Set([...running.keys(), ...busy])].map(id => {
    const agent = known.get(id)
    const turn = running.get(id)
    const task = agent?.currentTask?.trim().split('\n')[0]
    return {
      name: agent?.agentName ?? id, avatarVersion: agent?.avatarVersion ?? null,
      doing: turn?.lastStep || task || 'Working', since: turn?.startedAt ?? null,
    }
  }).sort((a, b) => a.name.localeCompare(b.name))
}

export class ActivityFeed {
  private readonly query: ActivityQuery
  private readonly deps: ActivityDeps
  private readonly layout: ActivityLayout
  private readonly listeners = new Set<() => void>()

  private cards = new Map<number, ActivityItem>()
  /** The feed was read down to this id; 0 when that is all of it, null before the first read. */
  private floor: number | null = null
  private details: ReadonlyMap<number, ActivityDetail> = new Map()
  /** The stream's steps, oldest first, and where the server goes on below them; null when that is all. */
  private steps: ActivityStreamEntry[] = []
  private older: string | null = null
  /** The time of the last step that was read there. Empty before the first read. */
  private oldest = ''
  private working: readonly ActivityItem[] = []
  /** Cards whose steps are being read, and whether to read again after that. */
  private readonly reading = new Map<number, boolean>()

  /** What arrived while the feed was being read. Null when frames apply as they come. */
  private held: (() => void)[] | null = null
  /** What arrived while an older page of the stream was being read. Null while none is. */
  private meanwhile: (() => void)[] | null = null
  private closeSocket = () => {}
  private cancelRetry = () => {}
  /** Both only grow. What belongs to an earlier connection or an earlier read is ignored. */
  private connection = 0
  private reads = 0
  private failures = 0
  private live = false
  private loadingMore = false
  private error: string | null = null
  private state: ActivityState = {
    pinned: [], feed: [], steps: [], working: [], more: false, loadingMore: false, details: this.details, loading: true, live: false,
    error: null,
  }

  constructor(query: ActivityQuery, deps: ActivityDeps, layout: ActivityLayout = 'cards') {
    this.query = query
    this.deps = deps
    this.layout = layout
  }

  readonly subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener)
    return () => { this.listeners.delete(listener) }
  }

  readonly snapshot = (): ActivityState => this.state

  open(): void { this.connect() }

  close(): void {
    this.connection++
    this.reads++
    this.closeSocket()
    this.cancelRetry()
  }

  /** Opens a card and reads its steps, or closes it. */
  readonly toggle = (id: number): void => {
    if (this.details.has(id)) {
      const details = new Map(this.details)
      details.delete(id)
      this.details = details
      this.emit()
      return
    }
    this.setDetail(id, { rev: 0, steps: [], turns: [], loading: true, error: null })
    void this.readSteps(id)
  }

  /** Lets go of all but the newest steps once there are too many. For a page that shows its end. */
  readonly trim = (): void => {
    if (this.steps.length > MAX_STEPS && !this.held) this.readAgain(this.steps.at(-PAGE)!.at)
  }

  /** Reads the next page of older cards or steps. */
  readonly loadMore = async (): Promise<void> => {
    if (this.loadingMore || !this.state.more) return
    const read = this.reads
    const { floor, older } = this
    this.loadingMore = true
    this.emit()
    try {
      if (this.layout === 'stream') {
        const meanwhile: (() => void)[] = this.meanwhile = []
        const page = await this.streamPage(older)
        // Read again meanwhile: the stream goes on from somewhere else.
        if (read !== this.reads || older !== this.older) return
        this.steps = withSteps(this.steps, page.entries)
        this.older = page.nextBefore
        this.oldest = page.entries.at(-1)?.at ?? this.oldest
        // Once more, now with the page: it can be from before a turn ended or a late step was stored.
        for (const change of meanwhile) change()
      } else {
        const page = await this.page(this.query.filter, floor)
        if (read !== this.reads) return
        for (const card of page.items) this.put(card)
        this.floor = page.nextBefore ?? 0
      }
      this.error = null
    } catch (e) {
      if (read === this.reads) this.error = errorMessage(e)
    } finally {
      this.meanwhile = null
      this.loadingMore = false
      this.emit()
    }
  }

  // ── the connection ─────────────────────────────────────────────────────────────────────────────

  private connect(): void {
    const connection = ++this.connection
    let openedAt: number | null = null
    this.closeSocket = this.deps.openSocket({
      open: () => {
        openedAt = this.deps.now()
        this.live = true
        this.held = []
        void this.refresh().then(read => { if (!read) this.lost(connection, openedAt) })
      },
      message: data => {
        try {
          const { type, item, step } = JSON.parse(data) as { type?: string; item?: ActivityItem; step?: ActivityStreamEntry }
          if (type === 'item' && item) this.receive(() => this.apply(item))
          else if (type === 'step' && step && this.layout === 'stream') this.receive(() => this.applyStep(step))
        } catch { /* ignore malformed */ }
      },
      close: () => {
        // A refused handshake looks like any other close. An ordinary read says why: a lapsed
        // session reaches the sign-in gate, and a feed that is unavailable says so.
        if (openedAt === null) void this.refresh()
        this.lost(connection, openedAt)
      },
    })
  }

  private lost(connection: number, openedAt: number | null): void {
    if (connection !== this.connection) return
    this.connection++
    this.closeSocket()
    this.live = false
    const next = afterClose(this.failures, openedAt, this.deps.now(), this.deps.random())
    this.failures = next.failures
    this.cancelRetry = this.deps.schedule(() => this.connect(), next.delayMs)
    this.emit()
  }

  /** Reads the feed again over the connection there is, as after a new one. */
  private readAgain(downTo?: string): void {
    const connection = this.connection
    this.held = []
    void this.refresh(downTo).then(read => { if (!read) this.lost(connection, null) })
  }

  /**
   * Reads the active cards and the feed as far down as it was, the stream down to a time, in place of
   * what was held. False when that failed.
   */
  private async refresh(downTo = this.oldest): Promise<boolean> {
    const read = ++this.reads
    const current = () => read === this.reads
    try {
      const cards: ActivityItem[] = []
      let before: number | null = null
      do {
        const page: Page = await this.page('active', before, '')
        if (!current()) return true
        cards.push(...page.items)
        before = page.nextBefore
      } while (before !== null)
      const working = cards.filter(isWorking).reverse()

      let floor = 0
      const steps: ActivityStreamEntry[] = []
      let older: string | null = null
      if (this.layout === 'stream') {
        do {
          const page: StreamPage = await this.streamPage(older)
          if (!current()) return true
          steps.push(...page.entries)
          older = page.nextBefore
        } while (older !== null && downTo && steps.at(-1)!.at > downTo && steps.length < REFRESH_CARDS)
      } else if (this.query.filter !== 'active') {
        let count = 0
        do {
          const page: Page = await this.page(this.query.filter, floor || null)
          if (!current()) return true
          cards.push(...page.items)
          count += page.items.length
          floor = page.nextBefore ?? 0
        } while (floor > 0 && this.floor !== null && floor > this.floor && count < REFRESH_CARDS)
      }

      this.cards = new Map()
      if (this.layout === 'cards') for (const card of cards) if (matchesQuery(card, this.query)) this.put(card)
      this.working = working
      this.steps = withSteps([], steps)
      this.older = older
      this.oldest = steps.at(-1)?.at ?? ''
      this.floor = floor
      this.error = null
      const held = this.held ?? []
      this.held = null
      for (const change of held) this.receive(change)
      for (const id of this.details.keys()) void this.readSteps(id)
      this.emit()
      return true
    } catch (e) {
      if (!current()) return true
      this.error = errorMessage(e, 'Could not read the activity feed.')
      this.emit()
      return false
    }
  }

  private page(filter: ActivityFilter, before: number | null, agent = this.query.agent): Promise<Page> {
    return this.deps.get<Page>(`/api/activity?${pageParams(filter, agent, before)}`)
  }

  private streamPage(before: string | null): Promise<StreamPage> {
    return this.deps.get<StreamPage>(`/api/activity/stream?${pageParams(this.query.filter, this.query.agent, before)}`)
  }

  // ── cards ──────────────────────────────────────────────────────────────────────────────────────

  private put(card: ActivityItem): void {
    if (card.rev >= (this.cards.get(card.id)?.rev ?? 0)) this.cards.set(card.id, card)
  }

  private receive(change: () => void): void {
    this.meanwhile?.push(change)
    if (this.held) { this.held.push(change); return }
    change()
    this.emit()
  }

  private applyStep(step: ActivityStreamEntry): void {
    // One that comes late, from below what was read, has its place on a page that is still to come.
    if (this.older !== null && step.at < this.oldest) return
    if (matchesQuery(step, this.query)) this.steps = withSteps(this.steps, [step])
  }

  private apply(card: ActivityItem): void {
    const known = this.working.find(turn => turn.id === card.id)
    if (known ? card.rev > known.rev : isWorking(card))
      this.working = [...this.working.filter(turn => turn !== known), ...(isWorking(card) ? [card] : [])]
    if (this.layout === 'stream') {
      // The server filters steps by how their card is now, so a card that changes takes its steps along.
      const listed = this.steps.some(step => step.itemId === card.id)
      const fits = matchesQuery(card, this.query)
      if (listed && !fits) this.steps = this.steps.filter(step => step.itemId !== card.id)
      // What it did before it failed was not listed while it ran.
      if (!listed && fits && this.query.filter === 'errors') this.readAgain()
      return
    }
    if (card.rev > (this.cards.get(card.id)?.rev ?? 0)) {
      if (matchesQuery(card, this.query)) this.cards.set(card.id, card)
      else this.cards.delete(card.id)
    }

    const own = this.details.get(card.id)
    if (own && card.rev > own.rev) void this.readSteps(card.id)
    if (card.kind !== 'turn' || !card.runId) return
    // A turn of a run whose card is open.
    for (const [id, detail] of this.details) {
      const run = this.cards.get(id)
      if (run?.kind === 'run' && run.runId === card.runId && run.namespace === card.namespace)
        this.setDetail(id, { ...detail, turns: merged(detail.turns, [card]) })
    }
  }

  // ── an open card ───────────────────────────────────────────────────────────────────────────────

  private setDetail(id: number, detail: ActivityDetail): void {
    this.details = new Map(this.details).set(id, detail)
    this.emit()
  }

  /** Reads the steps after the last one held. One read per card at a time. */
  private async readSteps(id: number): Promise<void> {
    if (this.reading.has(id)) { this.reading.set(id, true); return }
    this.reading.set(id, false)
    try {
      for (;;) {
        const after = this.details.get(id)?.steps.at(-1)?.seq ?? -1
        const page = await this.deps.get<StepsPage>(`/api/activity/${id}/steps?after=${after}&limit=200`)
        const detail = this.details.get(id)
        if (!detail) return
        const more = page.nextAfter !== null
        const last = detail.steps.at(-1)?.seq ?? -1
        this.setDetail(id, {
          rev: page.item.rev, steps: [...detail.steps, ...page.steps.filter(step => step.seq > last)],
          turns: merged(detail.turns, page.turns), loading: more, error: null,
        })
        this.receive(() => this.apply(page.item))
        if (more) continue
        if (!this.reading.get(id)) return
        this.reading.set(id, false)
      }
    } catch (e) {
      const detail = this.details.get(id)
      if (detail && !this.reading.get(id))
        this.setDetail(id, { ...detail, loading: false, error: errorMessage(e, 'Could not read the steps.') })
    } finally {
      // Asked for again while this read was failing, as after a reconnect: that read still has to happen.
      const again = this.reading.get(id) && this.details.has(id)
      this.reading.delete(id)
      if (again) void this.readSteps(id)
    }
  }

  private emit(): void {
    const floor = this.floor ?? 0
    const cards = [...this.cards.values()].sort((a, b) => b.id - a.id)
    this.state = {
      pinned: cards.filter(isActive),
      feed: cards.filter(card => !isActive(card) && card.id >= floor),
      steps: this.steps,
      working: this.working,
      more: this.layout === 'stream' ? this.older !== null : floor > 0,
      loadingMore: this.loadingMore,
      details: this.details,
      loading: this.floor === null && this.error === null,
      live: this.live,
      error: this.error,
    }
    for (const listener of this.listeners) listener()
  }
}
