import { test } from 'node:test'
import assert from 'node:assert/strict'
import { ActivityFeed, MAX_STEPS, matchesQuery, runOf, stepKey, workingAgents, type ActivityDeps, type ActivityLayout, type ActivityQuery } from './activityFeed.ts'
import { ApiError } from './apiClient.ts'
import type { ActivityItem, ActivityStep, ActivityStreamEntry, AgentState, WorkflowSummary } from './types'

const AT = '2026-11-12T12:00:00Z'

function card(id: number, over: Partial<ActivityItem> = {}): ActivityItem {
  return {
    id, kind: 'turn', origin: 'relay', agent: 'agent1', sender: 'agent2', title: `Card ${id}`, status: 'done', lastStep: null, stepCount: 0,
    rev: 1, namespace: null, workflowId: null, runId: null, startedAt: AT, updatedAt: AT, endedAt: AT, ...over,
  }
}
const running = (id: number, over: Partial<ActivityItem> = {}) => card(id, { status: 'running', endedAt: null, ...over })
const step = (seq: number, text = `step ${seq}`): ActivityStep => ({ seq, kind: 'message', text, truncated: false, at: AT })
const drain = async () => { for (let i = 0; i < 40; i++) await new Promise<void>(resolve => setImmediate(resolve)) }

/** A tool call at a second of the day, as the server writes a time. */
const toolAt = (seq: number, second: number, over: Partial<ActivityStep> = {}): ActivityStep => ({
  seq, kind: 'tool', text: `tool ${seq}`, truncated: false, at: new Date(Date.UTC(2026, 10, 12) + second * 1000).toISOString().replace(/\.000Z$/, '+00:00'), ...over,
})
function streamed(card: ActivityItem, step: ActivityStep): ActivityStreamEntry {
  const { agent, origin, status, title, namespace, workflowId, runId } = card
  return { itemId: card.id, itemKind: card.kind, ...step, kind: step.kind as 'tool', agent, origin, status, title, namespace, workflowId, runId }
}
/** The server's order, as one text: its cursor too. */
const order = (s: ActivityStreamEntry) => `${s.at}|${String(s.itemId).padStart(6, '0')}|${String(s.seq).padStart(6, '0')}`

/** The orchestrator's side: cards and steps as stored, one socket, and timers that run on demand. */
class Server {
  cards: ActivityItem[] = []
  steps: Record<number, ActivityStep[]> = {}
  calls: string[] = []
  sockets: { open(): void; message(data: string): void; close(): void; closed: boolean }[] = []
  timers: { fn: () => void; ms: number }[] = []
  failing: unknown = null
  /** Runs before a read is answered: what changes while the page reads. */
  onRead: (url: string) => void = () => {}

  deps: ActivityDeps = {
    get: async <T,>(url: string): Promise<T> => {
      this.calls.push(url)
      this.onRead(url)
      if (this.failing) throw this.failing
      return structuredClone(this.answer(new URL(url, 'http://x'))) as T
    },
    openSocket: handlers => {
      const socket = { ...handlers, closed: false }
      this.sockets.push(socket)
      return () => { socket.closed = true }
    },
    schedule: (fn, ms) => {
      const timer = { fn, ms }
      this.timers.push(timer)
      return () => { this.timers = this.timers.filter(t => t !== timer) }
    },
    now: () => 0,
    random: () => 1,
  }

  private answer(url: URL): unknown {
    const steps = url.pathname.match(/^\/api\/activity\/(\d+)\/steps$/)
    if (steps) {
      const id = Number(steps[1])
      const item = this.cards.find(c => c.id === id)!
      const all = (this.steps[id] ?? []).filter(s => s.seq > Number(url.searchParams.get('after')))
      const page = all.slice(0, 200)
      return { item, steps: page, nextAfter: all.length > page.length ? page.at(-1)!.seq : null,
        turns: this.cards.filter(c => item.kind === 'run' && c.kind === 'turn' && c.runId === item.runId) }
    }
    if (url.pathname === '/api/activity/stream') {
      const { filter, agent } = Object.fromEntries(url.searchParams) as unknown as ActivityQuery
      const all = this.cards.flatMap(c => (this.steps[c.id] ?? []).map(s => streamed(c, s)))
        .filter(s => matchesQuery(s, { filter, agent: agent ?? '' })).sort((a, b) => (order(a) < order(b) ? 1 : -1))
      const before = url.searchParams.get('before')
      const below = before === null ? all : all.filter(s => order(s) < before)
      const entries = below.slice(0, Number(url.searchParams.get('limit')))
      return { entries, nextBefore: below.length > entries.length ? order(entries.at(-1)!) : null }
    }
    const query: ActivityQuery = { filter: url.searchParams.get('filter') as ActivityQuery['filter'], agent: url.searchParams.get('agent') ?? '' }
    const before = Number(url.searchParams.get('before') ?? Infinity)
    const all = this.cards.filter(c => c.id < before && matchesQuery(c, query)).sort((a, b) => b.id - a.id)
    const items = all.slice(0, Number(url.searchParams.get('limit')))
    return { items, nextBefore: all.length > items.length ? items.at(-1)!.id : null }
  }

  change(id: number, over: Partial<ActivityItem>): ActivityItem {
    const next = { ...this.cards.find(c => c.id === id)!, ...over }
    next.rev++
    this.cards = [...this.cards.filter(c => c.id !== id), next]
    return next
  }

  socket() { return this.sockets.at(-1)! }
  frame(item: ActivityItem) { this.socket().message(JSON.stringify({ type: 'item', item })) }
  stepFrame(id: number, step: ActivityStep) {
    this.socket().message(JSON.stringify({ type: 'step', step: streamed(this.cards.find(c => c.id === id)!, step) }))
  }
  /** What the orchestrator does with a step: stores it, then says so. */
  tool(id: number, step: ActivityStep) {
    (this.steps[id] ??= []).push(step)
    this.stepFrame(id, step)
  }
  async retry() { const [timer] = this.timers.splice(0, 1); timer.fn(); this.socket().open(); await drain() }
}

async function follow(server: Server, query: ActivityQuery = { filter: 'all', agent: '' }, layout?: ActivityLayout) {
  const feed = new ActivityFeed(query, server.deps, layout)
  feed.open()
  server.socket().open()
  await drain()
  return feed
}
const ids = (cards: ActivityItem[]) => cards.map(c => c.id)

test('open cards are pinned, the ended ones follow, and older ones are read on request', async () => {
  const server = new Server()
  server.cards = [running(1), ...Array.from({ length: 149 }, (_, i) => card(i + 2)), running(151)]
  const feed = await follow(server)

  assert.deepEqual(ids(feed.snapshot().pinned), [151, 1])
  assert.equal(feed.snapshot().feed.length, 99)
  assert.equal(feed.snapshot().more, true)
  await feed.loadMore()
  assert.equal(feed.snapshot().feed.length, 149)
  assert.equal(feed.snapshot().more, false)
})

test('AC8: a pinned card that ended while the page was offline is not pinned any more, and shows its final state', async () => {
  const server = new Server()
  server.cards = [running(1), ...Array.from({ length: 150 }, (_, i) => card(i + 2))]
  server.steps[1] = [step(0), step(1)]
  const feed = await follow(server)
  await feed.loadMore()
  feed.toggle(1)
  await drain()
  assert.deepEqual(ids(feed.snapshot().pinned), [1])

  server.socket().close()
  assert.equal(feed.snapshot().live, false)
  assert.deepEqual(ids(feed.snapshot().pinned), [1])
  server.change(1, { status: 'done', endedAt: AT })
  server.steps[1].push(step(2, 'the result'))
  await server.retry()

  const { pinned, feed: ended, details, live } = feed.snapshot()
  assert.equal(live, true)
  assert.deepEqual(ids(pinned), [])
  assert.equal(ended.at(-1)!.id, 1)
  assert.equal(ended.at(-1)!.status, 'done')
  assert.deepEqual(details.get(1)!.steps.map(s => s.seq), [0, 1, 2])
  assert.ok(server.calls.includes('/api/activity/1/steps?after=1&limit=200'))
})

test('a reconnect reads at most 500 cards of the feed again, and older ones return on paging', async () => {
  const server = new Server()
  server.cards = Array.from({ length: 900 }, (_, i) => card(i + 1))
  const feed = await follow(server)
  for (let i = 0; i < 6; i++) await feed.loadMore()
  assert.equal(feed.snapshot().feed.length, 700)

  server.socket().close()
  await server.retry()
  assert.equal(feed.snapshot().feed.length, 500)
  await feed.loadMore()
  assert.equal(feed.snapshot().feed.length, 600)
  assert.equal(new Set(ids(feed.snapshot().feed)).size, 600)
})

test('what changes while the page reads is not lost, and an older frame changes nothing', async () => {
  const server = new Server()
  server.cards = [running(1), running(2)]
  const stale = structuredClone(server.cards[1])
  server.onRead = () => {
    server.onRead = () => {}
    // Card 1 ends after the active cards were read; its frame arrives before the reads are over.
    queueMicrotask(() => server.frame(server.change(1, { status: 'failed' })))
    server.frame(server.change(2, { status: 'waiting' }))
    server.frame(stale)
  }
  const feed = await follow(server)

  assert.deepEqual(feed.snapshot().pinned.map(c => [c.id, c.status]), [[2, 'waiting']])
  assert.deepEqual(feed.snapshot().feed.map(c => [c.id, c.status]), [[1, 'failed']])
})

test('a frame adds, moves and removes a card by the filter the page shows', async () => {
  const server = new Server()
  server.cards = [running(1)]
  const all = await follow(server)
  server.frame(card(2, { rev: 1, status: 'idle' }))
  server.frame(card(3))
  assert.deepEqual([ids(all.snapshot().pinned), ids(all.snapshot().feed)], [[1], [3]])

  const active = await follow(server, { filter: 'active', agent: '' })
  assert.deepEqual(ids(active.snapshot().pinned), [1])
  server.frame(server.change(1, { status: 'done' }))
  assert.deepEqual([ids(active.snapshot().pinned), ids(active.snapshot().feed)], [[], []])

  assert.equal(matchesQuery(card(1, { status: 'idle' }), { filter: 'all', agent: 'Agent1' }), true)
  assert.equal(matchesQuery(card(1, { agent: 'agent3' }), { filter: 'all', agent: 'agent1' }), false)
})

test('an open card reads its steps in pages, then only what came after them, one read at a time', async () => {
  const server = new Server()
  server.cards = [running(1)]
  server.steps[1] = Array.from({ length: 450 }, (_, i) => step(i))
  const feed = await follow(server)
  server.calls = []
  feed.toggle(1)
  await drain()
  assert.equal(feed.snapshot().details.get(1)!.steps.length, 450)
  assert.deepEqual(server.calls.map(c => c.match(/after=(-?\d+)/)![1]), ['-1', '199', '399'])

  server.calls = []
  server.steps[1].push(step(450))
  server.frame(server.change(1, {}))
  server.steps[1].push(step(451))
  server.frame(server.change(1, {}))
  await drain()
  assert.deepEqual(feed.snapshot().details.get(1)!.steps.map(s => s.seq), Array.from({ length: 452 }, (_, i) => i))
  assert.ok(server.calls.length <= 2)

  feed.toggle(1)
  server.calls = []
  server.frame(server.change(1, {}))
  await drain()
  assert.deepEqual([feed.snapshot().details.size, server.calls], [0, []])
})

test('a steps read that fails only after the reconnect does not lose the read the reconnect asked for', async () => {
  const server = new Server()
  server.cards = [running(1)]
  server.steps[1] = [step(0), step(1)]
  const feed = await follow(server)
  feed.toggle(1)
  await drain()

  // The read of step 1's successor hangs with the connection.
  let fail = (_: Error) => {}
  const { get } = server.deps
  server.deps.get = <T,>(url: string) => {
    if (!url.includes('/steps')) return get<T>(url)
    server.deps.get = get
    return new Promise<T>((_, reject) => { fail = reject })
  }
  server.frame(server.change(1, { stepCount: 2 }))
  server.socket().close()
  server.change(1, { status: 'done', endedAt: AT })
  server.steps[1].push(step(2, 'the result'))
  await server.retry()
  assert.deepEqual(feed.snapshot().details.get(1)!.steps.map(s => s.seq), [0, 1])

  fail(new Error('network'))
  await drain()
  const detail = feed.snapshot().details.get(1)!
  assert.deepEqual([detail.steps.map(s => s.seq), detail.loading, detail.error], [[0, 1, 2], false, null])
})

test('an open run gets its new turns, and not those of another run', async () => {
  const run = { namespace: 'ns1', workflowId: 'wf-1', runId: 'run-1', origin: 'workflow' } as const
  const server = new Server()
  server.cards = [running(1, { ...run, kind: 'run', agent: null }), card(2, run)]
  const feed = await follow(server)
  feed.toggle(1)
  await drain()
  server.frame(running(3, run))
  server.frame(running(4, { ...run, namespace: 'ns2' }))
  server.frame(running(5, { ...run, runId: 'run-2' }))
  server.frame(card(3, { ...run, rev: 2 }))
  assert.deepEqual(feed.snapshot().details.get(1)!.turns.map(t => [t.id, t.status]), [[2, 'done'], [3, 'done']])
})

test('a refused socket still reads the feed and says why; a failed read is tried again', async () => {
  const server = new Server()
  server.failing = new ApiError(503, { error: 'activity_unavailable' })
  const feed = new ActivityFeed({ filter: 'all', agent: '' }, server.deps)
  feed.open()
  server.socket().close()
  await drain()
  assert.deepEqual([feed.snapshot().error, feed.snapshot().loading, server.timers.length], ['activity_unavailable', false, 1])

  await server.retry()
  assert.equal(server.socket().closed, true)
  assert.equal(server.timers.length, 1)

  server.failing = null
  server.cards = [card(1)]
  await server.retry()
  assert.deepEqual([feed.snapshot().error, feed.snapshot().live, ids(feed.snapshot().feed)], [null, true, [1]])
})

test('a closed feed keeps no socket and no timer, and can be opened again', async () => {
  const server = new Server()
  server.cards = [card(1)]
  const feed = await follow(server)
  feed.close()
  assert.equal(server.socket().closed, true)
  feed.open()
  server.socket().close()
  feed.close()
  await drain()
  assert.equal(server.timers.length, 0)
})

test('a card opens its run with what the page knows of it, matched by run and namespace', () => {
  const known = { workflowId: 'wf-1', runId: 'run-1', namespace: 'ns1', workflowType: 'ExampleWorkflow' } as WorkflowSummary
  const turn = card(1, { namespace: 'ns1', workflowId: 'wf-1', runId: 'run-1' })
  assert.equal(runOf(turn, [{ ...known, namespace: 'ns2', workflowType: 'Other' }, known]), known)
  const other = runOf({ ...turn, runId: 'run-2' }, [known])
  assert.deepEqual([other.runId, other.workflowId, other.namespace, other.status], ['run-2', 'wf-1', 'ns1', 'unknown'])
})

// ── The stream (#889) ───────────────────────────────────────────────────────────────────────────

const ALL: ActivityQuery = { filter: 'all', agent: '' }
const keys = (feed: ActivityFeed) => feed.snapshot().steps.map(stepKey)

test('the stream reads the steps of all cards, oldest first, and older ones on request, across steps of one instant', async () => {
  const server = new Server()
  server.cards = [card(1), card(2)]
  // Both cards take a step in every second, so the first page ends between two of one instant.
  for (const id of [1, 2]) server.steps[id] = Array.from({ length: 80 }, (_, i) => toolAt(i, Math.floor(i / 3)))
  const feed = await follow(server, ALL, 'stream')

  assert.deepEqual([feed.snapshot().steps.length, feed.snapshot().more, feed.snapshot().loading], [100, true, false])
  await feed.loadMore()
  const { steps, more } = feed.snapshot()
  assert.deepEqual([steps.length, new Set(steps.map(stepKey)).size, more], [160, 160, false])
  assert.deepEqual(steps.map(order), steps.map(order).sort())
  assert.deepEqual([feed.snapshot().pinned, feed.snapshot().feed], [[], []])
})

test('a step that arrives while the stream is read, twice, or late is listed once and in its place', async () => {
  const server = new Server()
  server.cards = [running(1), running(2)]
  server.steps[1] = [toolAt(1, 10), toolAt(2, 20)]
  let read = false
  server.onRead = url => {
    if (read || !url.includes('stream')) return
    read = true
    server.tool(1, toolAt(3, 30)) // in the page that is about to be answered, too
    server.stepFrame(1, toolAt(1, 10))
  }
  const feed = await follow(server, ALL, 'stream')
  assert.deepEqual(keys(feed), ['1-1', '1-2', '1-3'])

  server.tool(2, toolAt(1, 25))
  server.stepFrame(2, toolAt(1, 25))
  server.tool(2, toolAt(2, 30, { at: '2026-11-12T00:00:30.5+00:00', kind: 'result' }))
  assert.deepEqual(keys(feed), ['1-1', '1-2', '2-1', '1-3', '2-2'])
})

test('a step from below what was read waits for its page', async () => {
  const server = new Server()
  server.cards = [running(1), running(2)]
  server.steps[1] = Array.from({ length: 150 }, (_, i) => toolAt(i, i))
  const feed = await follow(server, ALL, 'stream')
  server.tool(2, toolAt(1, 20))
  assert.equal(keys(feed)[0], '1-50')
  await feed.loadMore()
  assert.deepEqual([keys(feed).length, keys(feed).indexOf('2-1')], [151, 21])
  server.tool(2, toolAt(2, -10)) // with nothing left to read below, it is the first
  assert.equal(keys(feed)[0], '2-2')
})

test('a late step inside the page that is being read is listed, and new ones do not wait for that page', async () => {
  const server = new Server()
  server.cards = [running(1), running(2)]
  server.steps[1] = Array.from({ length: 150 }, (_, i) => toolAt(i, i))
  const feed = await follow(server, ALL, 'stream')

  const reading = feed.loadMore() // answered from before both steps
  server.tool(2, toolAt(1, 20, { kind: 'result' }))
  server.tool(1, toolAt(150, 150))
  assert.deepEqual([keys(feed)[0], keys(feed).at(-1)], ['1-50', '1-150'])
  await reading
  assert.deepEqual([keys(feed).length, keys(feed).indexOf('2-1'), feed.snapshot().more], [152, 21, false])
})

test('a turn that ends while an older page is read leaves none of its steps under Active', async () => {
  const server = new Server()
  server.cards = [running(1), running(2, { agent: 'agent2' })]
  server.steps[1] = Array.from({ length: 80 }, (_, i) => toolAt(i, i))
  server.steps[2] = Array.from({ length: 80 }, (_, i) => toolAt(i, i))
  const feed = await follow(server, { filter: 'active', agent: '' }, 'stream')

  const reading = feed.loadMore() // answered while both still ran
  server.frame(server.change(1, { status: 'done' }))
  await reading
  assert.deepEqual([keys(feed).length, keys(feed).filter(key => key.startsWith('1-'))], [80, []])
})

test('a reconnect reads the stream as far down as it was, and nothing is missing or listed twice', async () => {
  const server = new Server()
  server.cards = [running(1), running(2)]
  server.steps[1] = Array.from({ length: 250 }, (_, i) => toolAt(i, i))
  const feed = await follow(server, ALL, 'stream')
  await feed.loadMore()
  assert.deepEqual([keys(feed).length, keys(feed)[0]], [200, '1-50'])

  server.socket().close()
  assert.equal(feed.snapshot().live, false)
  assert.equal(keys(feed).length, 200)
  server.steps[2] = [toolAt(1, 245), toolAt(2, 300)] // while nobody listened
  let read = false
  server.onRead = url => { if (!read && url.includes('stream')) { read = true; server.tool(2, toolAt(3, 301)) } }
  await server.retry()

  assert.deepEqual([keys(feed).length, new Set(keys(feed)).size], [253, 253])
  assert.deepEqual(keys(feed).slice(-3), ['1-249', '2-2', '2-3'])
})

test('a step is listed by the filter and the agent, and goes when its card no longer fits', async () => {
  const server = new Server()
  server.cards = [running(1), running(2, { agent: 'agent2', origin: 'workflow' }), running(3, { agent: 'agent3', origin: 'check_in' })]
  const all = await follow(server, ALL, 'stream')
  for (const id of [1, 2, 3]) server.tool(id, toolAt(1, id))
  assert.deepEqual(keys(all), ['1-1', '2-1', '3-1'])
  // A check-in that had nothing to say is no news.
  server.frame(server.change(3, { status: 'idle' }))
  assert.deepEqual(keys(all), ['1-1', '2-1'])

  const own = await follow(server, { filter: 'all', agent: 'Agent2' }, 'stream')
  assert.deepEqual(keys(own), ['2-1'])
  server.tool(1, toolAt(2, 4))
  server.tool(2, toolAt(2, 5))
  assert.deepEqual(keys(own), ['2-1', '2-2'])

  const active = await follow(server, { filter: 'active', agent: '' }, 'stream')
  server.frame(server.change(1, { status: 'done' }))
  assert.deepEqual(keys(active), ['2-1', '2-2'])
})

test('under Errors a turn that fails brings along what it did before', async () => {
  const server = new Server()
  server.cards = [running(1), running(2)]
  server.steps[1] = [toolAt(1, 1), toolAt(2, 2)]
  const feed = await follow(server, { filter: 'errors', agent: '' }, 'stream')
  assert.deepEqual(keys(feed), [])

  const result = toolAt(3, 3, { kind: 'result' })
  server.steps[1].push(result)
  server.frame(server.change(1, { status: 'failed' }))
  server.stepFrame(1, result)
  await drain()
  assert.deepEqual(keys(feed), ['1-1', '1-2', '1-3'])
})

test('a page left open lets go of old steps, and still reaches them by paging', async () => {
  const server = new Server()
  server.cards = [running(1)]
  const feed = await follow(server, ALL, 'stream')
  for (let i = 0; i <= MAX_STEPS; i++) server.tool(1, toolAt(i, i))
  assert.equal(keys(feed).length, MAX_STEPS + 1)

  feed.trim()
  server.tool(1, toolAt(MAX_STEPS + 1, MAX_STEPS + 1))
  await drain()
  const held = keys(feed)
  assert.ok(held.length < 300)
  assert.equal(held.at(-1), `1-${MAX_STEPS + 1}`)
  await feed.loadMore()
  const seqs = feed.snapshot().steps.map(s => s.seq)
  assert.equal(seqs.length, held.length + 100)
  assert.deepEqual(seqs, seqs.map((_, i) => seqs[0] + i))
})

test('as cards, the page neither asks for the stream nor redraws for its frames', async () => {
  const server = new Server()
  server.cards = [running(1)]
  const feed = await follow(server)
  const before = feed.snapshot()
  server.tool(1, toolAt(1, 1))
  assert.equal(feed.snapshot(), before)
  assert.ok(!server.calls.some(url => url.includes('stream')))
})

test('the turns at work are known under every filter', async () => {
  for (const [layout, query] of [['cards', ALL], ['cards', { filter: 'errors', agent: 'agent9' }], ['stream', ALL]] as const) {
    const server = new Server()
    server.cards = [running(1), running(2, { agent: 'agent2' }), running(3, { kind: 'run', agent: null }), card(4)]
    const feed = await follow(server, query, layout)
    assert.deepEqual(ids([...feed.snapshot().working]), [1, 2])
    server.frame(server.change(2, { lastStep: 'Read' }))
    server.frame(server.change(1, { status: 'done' }))
    server.frame(running(5, { agent: 'agent5' }))
    assert.deepEqual(feed.snapshot().working.map(c => [c.id, c.lastStep]), [[2, 'Read'], [5, null]])
  }
})

test('an agent at work is named once, whether its turn or its heartbeat says so', () => {
  const agent = (agentName: string, effectiveStatus: string, currentTask: string | null = null) =>
    ({ agentName, effectiveStatus, currentTask, avatarVersion: agentName === 'Agent1' ? 'v1' : undefined }) as AgentState
  const working = workingAgents(
    [running(1, { agent: 'agent1', lastStep: 'Read' }), running(2, { agent: 'gone' })],
    [agent('Agent1', 'busy', 'a task'), agent('agent3', 'busy', 'Review #12\nand more'), agent('agent2', 'idle'), agent('agent4', 'busy')])
  assert.deepEqual(working, [
    { name: 'Agent1', avatarVersion: 'v1', doing: 'Read', since: AT },
    { name: 'agent3', avatarVersion: null, doing: 'Review #12', since: null },
    { name: 'agent4', avatarVersion: null, doing: 'Working', since: null },
    { name: 'gone', avatarVersion: null, doing: 'Working', since: AT },
  ])
})
