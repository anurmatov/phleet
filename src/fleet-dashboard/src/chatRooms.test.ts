import { test } from 'node:test'
import assert from 'node:assert/strict'
import { ChatActivityStore, unreadAgents, unreadRooms } from './chatActivity.ts'
import { PROTOCOL, cancelBody, parseFrame, readRoom, readThreads, roomIdOf, roomRef } from './chatProtocol.ts'
import type { Actor, RoomInfo, WireEvent } from './chatProtocol'
import {
  composerPlaceholder, mayStop, mentionAt, mentionMatches, roomChange, roomParticipants, roomProblem, roomsOf,
} from './chatRooms.ts'
import {
  applyEvents, cardHolding, cardId, emptyTranscript, linesOf, openTurns, prependEvents, quotedBy, runningTurns, tailTranscript,
  waitingAgents, type Transcript,
} from './chatTranscript.ts'

const owner: Actor = { kind: 'user', id: 'owner', name: 'Owner' }
const member: Actor = { kind: 'user', id: 'u_1', name: 'Member One' }
const agent1: Actor = { kind: 'agent', id: 'agent1', name: 'agent1' }
const agent2: Actor = { kind: 'agent', id: 'agent2', name: 'agent2' }

const ev = (seq: number, actor: Actor, kind: string, submissionId: string, payload: Record<string, unknown> = {}): WireEvent => ({
  eventId: `e${seq}`, seq, kind, emittedAt: Date.UTC(2026, 10, 12, 12, 0, seq), identity: { submissionId }, payload, actor,
})
const tool = (seq: number, actor: Actor, submissionId: string, toolName: string) =>
  ev(seq, actor, 'turn.progress', submissionId, { activity: 'tool', toolName })
const fold = (...events: WireEvent[]) => applyEvents(emptyTranscript(), events)
const cards = (t: Transcript) => runningTurns(t).map(c =>
  [c.agent?.id, c.submissionId, c.tool, c.steps.map(s => (s.type === 'tool' ? s.tool : s.text)).join(' ')])
const shapes = (t: Transcript) => t.entries.map(e =>
  `${(e.type === 'turn' ? e.turn.agent : e.from)?.id}/${e.type}${e.type === 'turn' ? `:${e.turn.steps.length}` : `:${e.text}`}`)

// ── the wire ────────────────────────────────────────────────────────────────

const roomItem = {
  conversationId: 'R1', agent: '', externalRef: 'R1', nextSeq: 8, retainedFloorSeq: 1, lastActivityAt: '2026-11-14T10:00:00Z',
  kind: 'room', title: 'Release', agents: ['agent1', 'agent2'], members: ['owner', 'u_1'], muted: true,
  lastMessage: { from: 'user', text: 'hello' },
}

test('the list gives rooms beside the direct threads, each under its own reference', () => {
  const threads = readThreads({ conversations: [
    { conversationId: 'C1', agent: 'agent1', externalRef: 'main', nextSeq: 3, lastActivityAt: null },
    roomItem,
    { ...roomItem, conversationId: '' },
    { conversationId: 'C2', agent: 'agent2', externalRef: 'other client', nextSeq: 3 },
  ] })!
  assert.deepEqual(Object.keys(threads), ['agent1', 'room:R1'])
  assert.equal(threads.agent1.room, undefined)
  assert.deepEqual(threads['room:R1'].room, { title: 'Release', agents: ['agent1', 'agent2'], members: ['owner', 'u_1'], muted: true })
  assert.deepEqual([roomIdOf(roomRef('R1')), roomIdOf('agent1')], ['R1', null])
  assert.equal(readRoom({ room: roomItem })?.agent, 'room:R1')
  assert.equal(readRoom({ room: { ...roomItem, kind: undefined } }), null)
})

test('a room says which participants have a picture; one that lists none has no pictures', () => {
  const room = (participants: unknown) => readRoom({ room: { ...roomItem, participants } })?.room
  assert.deepEqual(room([
    { kind: 'user', id: 'owner', avatarVersion: 'aaaaaaaaaaaa' }, { kind: 'user', id: 'u_1' },
    { kind: 'agent', id: 'owner', avatarVersion: 'bbbbbbbbbbbb' }, { kind: 'agent', id: 'agent1', avatarVersion: null },
    { kind: 'robot', id: 'x', avatarVersion: 'cccccccccccc' }, { kind: 'user', avatarVersion: 'dddddddddddd' }, 'junk',
  ])?.avatars, { 'user:owner': 'aaaaaaaaaaaa', 'agent:owner': 'bbbbbbbbbbbb' })
  for (const none of [undefined, 'junk', [], [{ kind: 'user', id: 'owner' }]]) assert.equal('avatars' in room(none)!, false)
})

test('an event keeps who wrote it; an actor that cannot be read is none', () => {
  const frame = (actor: unknown) => parseFrame(JSON.stringify({ eventId: 'e1', seq: 1, kind: 'turn.started', identity: { submissionId: 'S' }, actor }))
  assert.deepEqual(frame({ kind: 'agent', id: 'agent1', name: 'agent1' }), {
    type: 'event', event: { eventId: 'e1', seq: 1, kind: 'turn.started', emittedAt: null, identity: { submissionId: 'S' }, payload: {}, actor: agent1 },
  })
  for (const bad of [null, { kind: 'agent' }, { kind: 'robot', id: 'x', name: 'x' }]) {
    const read = frame(bad)
    assert.ok(read.type === 'event' && !('actor' in read.event))
  }
})

test('a Stop in a room names the agent and the turn', () => {
  assert.deepEqual(cancelBody({ agent: 'agent1', submissionId: 'S1' }),
    { protocol: PROTOCOL, scope: 'current', agent: 'agent1', targetSubmissionId: 'S1' })
})

test('a change to a room sends only what changed, because a list replaces the whole list', () => {
  const room: RoomInfo = { title: 'Release', agents: ['agent1'], members: ['owner', 'u_1'], muted: false }
  const next = { title: 'Release', agents: ['agent1'], members: ['u_1', 'owner'] }
  assert.deepEqual(roomChange(room, next), { protocol: PROTOCOL })
  assert.deepEqual(roomChange(room, { ...next, title: 'Launch' }), { protocol: PROTOCOL, title: 'Launch' })
  assert.deepEqual(roomChange(room, { ...next, agents: [] }), { protocol: PROTOCOL, agentNames: [] })
  assert.deepEqual(roomChange(room, { ...next, members: ['owner', 'u_2'] }), { protocol: PROTOCOL, memberIds: ['owner', 'u_2'] })
  assert.deepEqual(roomChange(null, next), { protocol: PROTOCOL, title: 'Release', memberIds: ['u_1', 'owner'], agentNames: ['agent1'] })
})

test('a refusal is said in words', () => {
  assert.match(roomProblem(409, { code: 'member_unavailable' }), /no longer has access/)
  assert.match(roomProblem(409, { code: 'agent_unavailable' }), /chat turned off/)
  assert.match(roomProblem(404, { code: 'conversation_not_found' }), /closed/)
  assert.match(roomProblem(404, null), /has no rooms yet/)
  assert.match(roomProblem(403, { code: 'unauthorized' }), /Only the owner/)
  assert.match(roomProblem(503, null), /not available/)
  assert.match(roomProblem(0, null), /did not answer/)
})

// ── the list ────────────────────────────────────────────────────────────────

test('rooms are listed by last activity, with who is in them, and a muted one is not counted as news', async () => {
  const list: Record<string, unknown>[] = [
    { ...roomItem, conversationId: 'R1', title: 'Quiet', muted: true, lastActivityAt: '2026-11-14T10:00:00Z' },
    { ...roomItem, conversationId: 'R2', title: 'Busy', muted: false, lastActivityAt: '2026-11-14T11:00:00Z' },
    { conversationId: 'C1', agent: 'agent1', externalRef: 'main', nextSeq: 2, lastActivityAt: null },
  ]
  const kept = new Map([['fleet.chat.owner.seen', '{"agent1":1}']])
  const store = new ChatActivityStore({
    principalId: 'owner',
    storage: { getItem: key => kept.get(key) ?? null, setItem: (key, value) => { kept.set(key, value) } },
    fetch: async url => Response.json(url === '/v1/conversations' ? { conversations: list } : { available: true, agents: [{ agentName: 'agent1' }] }),
  })
  assert.equal(store.snapshot().listed, false)
  await store.refresh()
  assert.equal(store.snapshot().listed, true)
  assert.deepEqual(roomsOf(store.snapshot().threads).map(r => r.room.title), ['Busy', 'Quiet'])
  assert.deepEqual([unreadAgents(store.snapshot()), unreadRooms(store.snapshot())], [[], ['room:R2']])

  // What the page shows live goes on ahead of the list, and the room keeps what the list says of it.
  store.noteThread('room:R2', 'R2', 20, 1)
  list[1] = { ...list[1], title: 'Renamed' }
  await store.refresh()
  const held = store.snapshot().threads['room:R2']
  assert.deepEqual([held.nextSeq, held.room?.title], [21, 'Renamed'])

  // A room left while the list was on its way does not come back with it.
  const reading = store.refresh()
  store.dropRoom('room:R2')
  await reading
  assert.equal(store.snapshot().threads['room:R2'], undefined)
})

test('who is in a room, in a line', () => {
  assert.equal(roomParticipants({ title: '', agents: ['agent1', 'agent2'], members: ['owner', 'u_1'], muted: false }), 'agent1, agent2 · 2 people')
  assert.equal(roomParticipants({ title: '', agents: [], members: ['owner'], muted: false }), '1 person')
})

// ── two agents at once ──────────────────────────────────────────────────────

test('two agents’ turns run beside each other, each with its own card, and end apart (AC10)', () => {
  let t = fold(
    ev(1, owner, 'submission.text', 'M1', { text: '@agent1 @agent2 go' }),
    ev(2, agent1, 'turn.started', 'S1'),
    ev(3, agent2, 'turn.started', 'S2'),
    tool(4, agent1, 'S1', 'Read'),
    tool(5, agent2, 'S2', 'Bash'),
    ev(6, agent1, 'turn.message', 'S1', { text: 'Looking.' }),
    tool(7, agent1, 'S1', 'Grep'),
  )
  assert.deepEqual(cards(t), [['agent1', 'S1', 'Grep', 'Read Looking. Grep'], ['agent2', 'S2', 'Bash', 'Bash']])
  assert.deepEqual(openTurns(t).map(c => cardId(c, true)), ['live:S1:agent1', 'live:S2:agent2'])
  assert.equal(cardHolding(t, 'e6')?.agent?.id, 'agent1')

  t = applyEvents(t, [ev(8, agent2, 'turn.final', 'S2', { text: 'two done', completion: 'completed' }), tool(9, agent1, 'S1', 'Edit')])
  assert.deepEqual(cards(t), [['agent1', 'S1', 'Edit', 'Read Looking. Grep Edit']])
  assert.deepEqual(shapes(t), ['owner/you:@agent1 @agent2 go', 'agent2/turn:1', 'agent2/agent:two done'])

  t = applyEvents(t, [ev(10, agent1, 'turn.canceled', 'S1', { reason: 'user' })])
  assert.deepEqual(cards(t), [])
  assert.deepEqual(shapes(t).slice(3), ['agent1/turn:4', 'agent1/system:Stopped.'])
})

test('turns are told apart by agent even under one id, and by the turn’s own id where it is given', () => {
  let t = fold(ev(1, agent1, 'turn.started', 'S'), ev(2, agent2, 'turn.started', 'S'), tool(3, agent1, 'S', 'Read'), tool(4, agent2, 'S', 'Bash'))
  assert.deepEqual(openTurns(t).map(c => cardId(c, true)), ['live:S:agent1', 'live:S:agent2'])
  t = applyEvents(t, [ev(5, agent1, 'turn.final', 'S', { text: 'done' })])
  assert.deepEqual(cards(t), [['agent2', 'S', 'Bash', 'Bash']])

  const named = (seq: number, turnId: string): WireEvent => ({ ...tool(seq, agent1, 'S', 'Read'), identity: { submissionId: 'S', turnId } })
  t = fold(named(1, 'T1'), named(2, 'T1'), named(3, 'T2'))
  assert.deepEqual([shapes(t), openTurns(t).map(c => cardId(c, true))], [['agent1/turn:2'], ['live:T2:agent1']])
})

test('what one agent queues, folds in or is asked to stop says nothing of the other', () => {
  const t = fold(
    ev(1, agent1, 'turn.started', 'S1'),
    ev(2, agent2, 'submission.accepted', 'S2', { disposition: 'queued' }),
    ev(3, agent1, 'submission.accepted', 'S3', { disposition: 'injected' }),
    ev(4, agent2, 'control.ack', 'X', { target: 'cancel', accepted: true, hadRunningTask: false }),
    ev(5, agent2, 'submission.accepted', 'S4', { disposition: 'queue_full' }),
    // Every Stop is reported as one of these: it is not a message that went unanswered.
    ev(6, agent2, 'submission.accepted', 'X', { disposition: 'dropped' }),
  )
  assert.deepEqual(cards(t), [['agent1', 'S1', null, '']])
  assert.deepEqual(t.agents.get('agent1')?.attached, { S1: ['S3'] })
  assert.deepEqual([t.agents.get('agent1')?.lastAckSeq, t.agents.get('agent2')?.lastAckSeq, t.lastAckSeq], [0, 4, 0])
  assert.deepEqual(waitingAgents(t).map(a => a.id), ['agent2'])
  assert.deepEqual(shapes(t), ['agent2/system:Nothing was stopped.', 'agent2/system:Not run — the agent’s queue was full'])

  const after = applyEvents(t, [ev(7, agent1, 'turn.final', 'S1', { text: 'both' }), ev(8, agent2, 'turn.started', 'S2')])
  assert.equal(after.agents.get('agent1')?.status.S3, 'answered')
  assert.deepEqual([cards(after).map(c => c[0]), waitingAgents(after)], [['agent2'], []])
})

test('an older page in front gives each agent the turn it would have read from the start', () => {
  const events = [
    ev(1, member, 'submission.text', 'M1', { text: 'go' }), ev(2, agent1, 'turn.started', 'S1'), ev(3, agent2, 'turn.started', 'S2'),
    tool(4, agent1, 'S1', 'Read'), tool(5, agent2, 'S2', 'Bash'), tool(6, agent1, 'S1', 'Edit'), tool(7, agent2, 'S2', 'Grep'),
  ]
  const tail = tailTranscript(events.slice(5), true)
  assert.deepEqual(openTurns(tail).map(c => [c.agent?.id, c.partial]), [['agent1', true], ['agent2', true]])
  const whole = prependEvents(tail, events.slice(0, 5), false)
  assert.deepEqual(whole, applyEvents(emptyTranscript(), events))
  // Applying to a copy never touches the transcript it came from.
  applyEvents(tail, [tool(8, agent1, 'S1', 'Write')])
  assert.equal(openTurns(tail)[0].steps.length, 1)
})

// Both are names an agent can have, and properties every plain object has.
for (const name of ['constructor', '__proto__']) {
  test(`an agent named ${name} has its turns like any other, live and read back`, () => {
    const named: Actor = { kind: 'agent', id: name, name }
    const events = [
      ev(1, member, 'submission.text', 'M1', { text: `@${name} @agent2 go` }),
      ev(2, named, 'turn.started', 'S1'), ev(3, agent2, 'turn.started', 'S2'),
      tool(4, named, 'S1', 'Read'), tool(5, agent2, 'S2', 'Bash'),
    ]
    const live = events.reduce((t, event) => applyEvents(t, [event]), emptyTranscript())
    assert.deepEqual(cards(live), [[name, 'S1', 'Read', 'Read'], ['agent2', 'S2', 'Bash', 'Bash']])
    assert.deepEqual(tailTranscript(events, false), live)
    assert.deepEqual(prependEvents(tailTranscript(events.slice(3), true), events.slice(0, 3), false), live)

    const ended = applyEvents(live, [ev(6, named, 'turn.final', 'S1', { text: 'done' })])
    assert.deepEqual(cards(ended).map(c => c[0]), ['agent2'])
    assert.deepEqual(shapes(ended).slice(1), [`${name}/turn:1`, `${name}/agent:done`])
  })
}

test('a reply in a room says whose message it answers', () => {
  const t = fold(
    ev(1, member, 'submission.text', 'M1', { text: 'is it ready?' }),
    ev(2, owner, 'submission.text', 'M2', { text: 'nearly', replyToEventId: 'e1' }),
    ev(3, agent1, 'turn.final', 'S1', { text: 'done', replyToEventId: 'e1' }),
  )
  assert.deepEqual(quotedBy(t.entries[2], new Map(linesOf(t).map(l => [l.key, l]))), { key: 'e1', who: 'you', text: 'is it ready?', from: member })
  assert.deepEqual(quotedBy(t.entries[1], new Map(linesOf(t).map(l => [l.key, l]))), { key: 'e1', who: 'you', text: 'is it ready?', from: member })
})

// ── who a message is for ────────────────────────────────────────────────────

test('the @name being typed, up to the caret', () => {
  assert.deepEqual(mentionAt('hi @ag', 6), { at: 3, typed: 'ag' })
  assert.deepEqual(mentionAt('@', 1), { at: 0, typed: '' })
  assert.deepEqual(mentionAt('(@agent1 and more', 4), { at: 1, typed: 'ag' })
  for (const [text, caret] of [['me@example', 10], ['hi @ag', 2], ['@agent1 ', 8], ['a/@b', 4], ['hi @ag', -1]] as const) {
    assert.equal(mentionAt(text, caret), null, `${text} at ${caret}`)
  }
  assert.deepEqual(mentionMatches('AG', ['agent1', 'agent2', 'writer']), ['agent1', 'agent2'])
  assert.deepEqual(mentionMatches('', ['agent1', 'writer']), ['agent1', 'writer'])
  // Typed in full: Enter sends the message instead of completing it. Unless there is a longer name.
  assert.deepEqual(mentionMatches('agent1', ['agent1', 'writer']), [])
  assert.deepEqual(mentionMatches('agent1', ['agent1', 'agent10']), ['agent1', 'agent10'])
})

test('composer placeholder hints @name/@all only in multi-agent rooms (#902)', () => {
  assert.equal(composerPlaceholder('agent1'), 'Message agent1')
  assert.equal(composerPlaceholder('Notes', { agents: [] }), 'Message Notes')
  assert.equal(composerPlaceholder('Solo', { agents: ['agent1'] }), 'Message Solo')
  assert.equal(
    composerPlaceholder('Release', { agents: ['agent1', 'agent2'] }),
    'Message Release — @name or @all to wake agents',
  )
})

test('Stop: the owner on any turn, a member on one the chat service says answers only them (#887)', () => {
  const by = (...authorPrincipalIds: string[]) => ({ authorPrincipalIds })
  const t = fold(
    // Its words are for nobody in particular: whose turn it is comes from the service alone.
    ev(1, owner, 'submission.text', 'M1', { text: '@agent1 @agent2 go' }),
    ev(2, agent1, 'turn.started', 'S1', by('u_1')),
    ev(3, agent1, 'submission.accepted', 'S1', { disposition: 'ran', ...by('u_1') }),
    ev(4, agent2, 'turn.started', 'S2', by('owner')),
  )
  const offered = (at: Transcript, id: string, isOwner = false) => runningTurns(at).filter(c => mayStop(at, c, id, isOwner)).map(c => c.agent!.id)
  assert.deepEqual(offered(t, 'owner', true), ['agent1', 'agent2'])
  assert.deepEqual(offered(t, 'u_1'), ['agent1'])
  assert.deepEqual(offered(t, 'u_2'), [])

  // Someone else's message folded into the member's turn: it answers both of them now, before the
  // turn's next event says so as well as after.
  const joined = applyEvents(t, [ev(5, agent1, 'submission.accepted', 'S3', { disposition: 'injected', ...by('owner') })])
  assert.deepEqual(offered(joined, 'u_1'), [])
  assert.deepEqual(offered(joined, 'owner', true), ['agent1', 'agent2'])
  const own = applyEvents(t, [ev(5, agent1, 'submission.accepted', 'S3', { disposition: 'injected', ...by('u_1') })])
  assert.deepEqual(offered(own, 'u_1'), ['agent1'])

  // Messages that waited together are one turn, and the first one's own `accepted` does not narrow it.
  const together = fold(
    ev(1, agent1, 'turn.started', 'S1', by('owner', 'u_1')),
    ev(2, agent1, 'submission.accepted', 'S1', { disposition: 'ran', ...by('u_1') }),
  )
  assert.deepEqual(offered(together, 'u_1'), [])

  // A page opened in the middle of a turn: its next event says it. One that does not, offers nothing.
  assert.deepEqual(offered(fold(ev(40, agent1, 'turn.progress', 'S9', { activity: 'tool', toolName: 'Read', ...by('u_1') })), 'u_1'), ['agent1'])
  const untold = fold(tool(40, agent1, 'S9', 'Read'))
  assert.deepEqual(offered(untold, 'u_1'), [])
  assert.deepEqual(offered(untold, 'owner', true), ['agent1'])
})
