import { test } from 'node:test'
import assert from 'node:assert/strict'
import { ActivityFeed, matchesQuery, runOf, type ActivityDeps, type ActivityQuery } from './activityFeed.ts'
import { ApiError } from './apiClient.ts'
import type { ActivityItem, ActivityStep, WorkflowSummary } from './types'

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
  async retry() { const [timer] = this.timers.splice(0, 1); timer.fn(); this.socket().open(); await drain() }
}

async function follow(server: Server, query: ActivityQuery = { filter: 'all', agent: '' }) {
  const feed = new ActivityFeed(query, server.deps)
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
