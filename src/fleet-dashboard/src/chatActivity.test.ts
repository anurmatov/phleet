import { test } from 'node:test'
import assert from 'node:assert/strict'
import { ChatActivityStore, SEEN_KEY, agentStanding, isUnread, readSeen, sortChatAgents, threadPreview, unreadAgents } from './chatActivity.ts'
import { PROTOCOL } from './chatProtocol.ts'

class MemoryStorage {
  values = new Map<string, string>()
  getItem = (key: string) => this.values.get(key) ?? null
  setItem = (key: string, value: string) => { this.values.set(key, value) }
}

type Reply = { status: number; body?: unknown }

function service(agents: Reply, conversations: Reply) {
  const calls: string[] = []
  const answers: Record<string, Reply> = { '/api/chat/agents': agents, '/v1/conversations': conversations }
  return {
    calls,
    answers,
    fetch: async (url: string) => {
      calls.push(url)
      const reply = answers[url]
      return new Response(reply.body === undefined ? null : JSON.stringify(reply.body), { status: reply.status })
    },
  }
}

const twoAgents = { status: 200, body: { available: true, agents: [{ agentName: 'agent1', displayName: 'Agent 1' }, { agentName: 'agent2', displayName: 'Agent 2' }] } }
const thread = (agent: string, nextSeq: number, conversationId = `c-${agent}`) =>
  ({ conversationId, agent, externalRef: 'main', nextSeq, lastActivityAt: '2026-11-14T10:00:00+00:00' })
const list = (...threads: unknown[]) => ({ status: 200, body: { protocol: PROTOCOL, conversations: threads } })

test('a browser that never kept positions takes every thread as read where it stands', async () => {
  const storage = new MemoryStorage()
  const s = service(twoAgents, list(thread('agent1', 41), thread('agent2', 7)))
  const store = new ChatActivityStore({ fetch: s.fetch, storage })
  await store.refresh()

  assert.deepEqual(unreadAgents(store.snapshot()), [])
  assert.deepEqual(JSON.parse(storage.values.get(SEEN_KEY)!), { agent1: 40, agent2: 6 })

  // Something arrives for one of them.
  s.answers['/v1/conversations'] = list(thread('agent1', 44), thread('agent2', 7))
  await store.refresh()
  assert.deepEqual(unreadAgents(store.snapshot()), ['agent1'])

  store.markSeen('agent1', 43)
  assert.deepEqual(unreadAgents(store.snapshot()), [])
  assert.equal(readSeen(storage)?.agent1, 43)
})

test('with positions kept, a thread first seen later is news; an agent with chat off is not counted', async () => {
  const storage = new MemoryStorage()
  storage.setItem(SEEN_KEY, JSON.stringify({ agent1: 40 }))
  const s = service(
    { status: 200, body: { available: true, agents: [{ agentName: 'agent1' }, { agentName: 'agent2' }] } },
    list(thread('agent1', 41), thread('agent2', 3), thread('retired', 90)),
  )
  const store = new ChatActivityStore({ fetch: s.fetch, storage })
  await store.refresh()
  assert.deepEqual(unreadAgents(store.snapshot()), ['agent2'])
})

test('a position never moves back, and another tab’s further position is taken', () => {
  const storage = new MemoryStorage()
  storage.setItem(SEEN_KEY, JSON.stringify({ agent1: 40 }))
  const store = new ChatActivityStore({ fetch: async () => new Response(null, { status: 500 }), storage })
  store.markSeen('agent1', 12)
  assert.equal(store.snapshot().seen.agent1, 40)

  // Another tab read further in one thread and this tab in another: both are kept.
  storage.setItem(SEEN_KEY, JSON.stringify({ agent1: 55, agent2: 9 }))
  store.markSeen('writer', 3)
  assert.deepEqual(readSeen(storage), { agent1: 55, agent2: 9, writer: 3 })
  store.reloadSeen()
  assert.deepEqual(store.snapshot().seen, { agent1: 55, agent2: 9, writer: 3 })
})

test('the thread on screen can be ahead of the list, and the list does not pull it back', async () => {
  const storage = new MemoryStorage()
  storage.setItem(SEEN_KEY, JSON.stringify({ agent1: 40 }))
  const s = service(twoAgents, list(thread('agent1', 41)))
  const store = new ChatActivityStore({ fetch: s.fetch, storage })
  store.noteThread('agent1', 'c-agent1', 50, 1234)
  await store.refresh()
  assert.equal(store.snapshot().threads.agent1.nextSeq, 51)
  assert.deepEqual(unreadAgents(store.snapshot()), ['agent1'])

  // A conversation opened again from nothing has a new id: its position is what the list says.
  s.answers['/v1/conversations'] = list(thread('agent1', 2, 'c-new'))
  await store.refresh()
  assert.equal(store.snapshot().threads.agent1.nextSeq, 2)
})

test('a deployment without chat is known as such; an orchestrator that fails says nothing', async () => {
  const none = new ChatActivityStore({ fetch: service({ status: 404 }, list()).fetch, storage: null })
  await none.refresh()
  assert.equal(none.snapshot().available, false)

  const s = service({ status: 503 }, list())
  const failing = new ChatActivityStore({ fetch: s.fetch, storage: null })
  await failing.refresh()
  assert.equal(failing.snapshot().available, null)
  assert.deepEqual(s.calls, ['/api/chat/agents'])

  // A chat service that cannot list keeps the agents and marks nothing.
  const partial = new ChatActivityStore({ fetch: service(twoAgents, { status: 503 }).fetch, storage: null })
  await partial.refresh()
  assert.equal(partial.snapshot().agents.length, 2)
  assert.deepEqual(unreadAgents(partial.snapshot()), [])
})

test('storage that is blocked or holds something else never breaks the page', () => {
  const blocked = { getItem: () => { throw new Error('denied') }, setItem: () => { throw new Error('denied') } }
  assert.equal(readSeen(blocked), null)
  const store = new ChatActivityStore({ fetch: async () => new Response(null, { status: 500 }), storage: blocked })
  store.markSeen('agent1', 4)
  assert.equal(store.snapshot().seen.agent1, 4)

  const odd = new MemoryStorage()
  odd.setItem(SEEN_KEY, '{"agent1":"x","agent2":-1,"ok":3}')
  assert.deepEqual(readSeen(odd), { ok: 3 })
  odd.setItem(SEEN_KEY, 'not json')
  assert.deepEqual(readSeen(odd), {})
})

test('unread is "moved on past what was shown", and nothing else', () => {
  const t = { conversationId: 'c', agent: 'a', nextSeq: 10, lastActivityAt: null }
  assert.equal(isUnread(t, 9), false)
  assert.equal(isUnread(t, 8), true)
  assert.equal(isUnread(t, undefined), true)
  assert.equal(isUnread(undefined, 0), false)
  assert.equal(isUnread({ ...t, nextSeq: 1 }, undefined), false)
})

test('how an agent is doing: offline first, then its task, then stale, then idle', () => {
  assert.equal(agentStanding(undefined), null)
  assert.deepEqual(agentStanding({ effectiveStatus: 'dead', currentTask: 'left over' }), { dot: 'red', text: 'Offline', down: true })
  assert.equal(agentStanding({ effectiveStatus: 'stale', currentTask: 'Reviewing #12\nsecond line' })?.text, 'Working: Reviewing #12')
  assert.equal(agentStanding({ effectiveStatus: 'stale', currentTask: null })?.dot, 'yellow')
  assert.equal(agentStanding({ effectiveStatus: 'idle', currentTask: '  ' })?.text, 'Idle')
  assert.equal(agentStanding({ effectiveStatus: 'busy', currentTask: 'x'.repeat(200) })?.text.length, 'Working: '.length + 91)
})

test('a thread’s line in the list: its newest message, marked when it is the person’s own', async () => {
  const s = service(twoAgents, list(
    { ...thread('agent1', 5), lastMessage: { from: 'agent', text: 'Three issues\n are   open.' } },
    { ...thread('agent2', 3), lastMessage: { from: 'user', text: '' } },
  ))
  const store = new ChatActivityStore({ fetch: s.fetch, storage: null })
  await store.refresh()
  const threads = store.snapshot().threads

  assert.equal(threadPreview(threads.agent1), 'Three issues are open.')
  assert.equal(threadPreview(threads.agent2), 'You: Sent a file')
  assert.equal(threadPreview(undefined), null)
  assert.equal(threadPreview({ conversationId: 'c', agent: 'a', nextSeq: 1, lastActivityAt: null }), null)
  assert.equal(threadPreview({ conversationId: 'c', agent: 'a', nextSeq: 1, lastActivityAt: null, lastMessage: { fromUser: false, text: 'x'.repeat(400) } })!.length, 161)

  // The thread on screen moves on: its line follows what was just said, and a move with nothing
  // said (progress) keeps the line it had.
  store.noteThread('agent1', 'c-agent1', 9, null, { fromUser: true, text: 'thanks' })
  assert.equal(threadPreview(store.snapshot().threads.agent1), 'You: thanks')
  store.noteThread('agent1', 'c-agent1', 12, null)
  assert.equal(threadPreview(store.snapshot().threads.agent1), 'You: thanks')
  // The one message it had was deleted (#986): the line goes with it.
  store.noteThread('agent1', 'c-agent1', 13, null, null)
  assert.equal(threadPreview(store.snapshot().threads.agent1), null)
})

test('sortChatAgents orders by most recent lastActivityAt descending with case-insensitive alphabetical fallback', () => {
  const agents = [
    { agentName: 'zeta', displayName: 'Zeta' },
    { agentName: 'beta', displayName: 'beta' },
    { agentName: 'alpha', displayName: 'Alpha' },
    { agentName: 'delta', displayName: 'Delta' },
    { agentName: 'gamma', displayName: 'gamma' },
  ]
  const threads = {
    zeta: { conversationId: 'c-zeta', agent: 'zeta', nextSeq: 3, lastActivityAt: 3000 },
    beta: { conversationId: 'c-beta', agent: 'beta', nextSeq: 2, lastActivityAt: 1000 },
    gamma: { conversationId: 'c-gamma', agent: 'gamma', nextSeq: 1, lastActivityAt: null },
  }

  // Active threads newest-first (zeta 3000, beta 1000), then inactive (alpha, Delta, gamma) alphabetically.
  assert.deepEqual(
    sortChatAgents(agents, threads).map(a => a.agentName),
    ['zeta', 'beta', 'alpha', 'delta', 'gamma'],
  )
  // Does not mutate the caller's array.
  assert.deepEqual(agents.map(a => a.agentName), ['zeta', 'beta', 'alpha', 'delta', 'gamma'])
})

test('sortChatAgents breaks equal timestamps case-insensitively by displayName then agentName', () => {
  const agents = [
    { agentName: 'z-agent', displayName: 'charlie' },
    { agentName: 'b-agent', displayName: 'Bravo' },
    { agentName: 'a-agent', displayName: 'Bravo' },
    { agentName: 'd-agent', displayName: 'alpha' },
  ]
  const threads = {
    'z-agent': { conversationId: 'c1', agent: 'z-agent', nextSeq: 2, lastActivityAt: 5000 },
    'b-agent': { conversationId: 'c2', agent: 'b-agent', nextSeq: 2, lastActivityAt: 5000 },
    'a-agent': { conversationId: 'c3', agent: 'a-agent', nextSeq: 2, lastActivityAt: 5000 },
    'd-agent': { conversationId: 'c4', agent: 'd-agent', nextSeq: 2, lastActivityAt: 5000 },
  }

  assert.deepEqual(
    sortChatAgents(agents, threads).map(a => a.agentName),
    ['d-agent', 'a-agent', 'b-agent', 'z-agent'],
  )
})

test('live activity via noteThread promotes an agent to the top without moving timestamps backwards', async () => {
  const agents = [
    { agentName: 'agent1', displayName: 'Agent 1' },
    { agentName: 'agent2', displayName: 'Agent 2' },
    { agentName: 'agent3', displayName: 'Agent 3' },
  ]
  const s = service(
    { status: 200, body: { available: true, agents } },
    list(
      { ...thread('agent1', 5), lastActivityAt: '2026-11-14T10:00:00+00:00' },
      { ...thread('agent2', 5), lastActivityAt: '2026-11-14T10:05:00+00:00' },
    ),
  )
  const store = new ChatActivityStore({ fetch: s.fetch, storage: null })
  await store.refresh()

  assert.deepEqual(
    sortChatAgents(store.snapshot().agents, store.snapshot().threads).map(a => a.agentName),
    ['agent2', 'agent1', 'agent3'],
  )

  // A live message on agent3 promotes it to the top.
  const newer = Date.parse('2026-11-14T10:10:00+00:00')
  store.noteThread('agent3', 'c-agent3', 1, newer, { fromUser: true, text: 'hi' })
  assert.deepEqual(
    sortChatAgents(store.snapshot().agents, store.snapshot().threads).map(a => a.agentName),
    ['agent3', 'agent2', 'agent1'],
  )

  // Progress advancing seq with an older entry timestamp never pulls lastActivityAt backwards.
  store.noteThread('agent3', 'c-agent3', 2, Date.parse('2026-11-14T10:01:00+00:00'))
  assert.equal(store.snapshot().threads.agent3.lastActivityAt, newer)
  assert.deepEqual(
    sortChatAgents(store.snapshot().agents, store.snapshot().threads).map(a => a.agentName),
    ['agent3', 'agent2', 'agent1'],
  )
})
