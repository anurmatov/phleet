import { test } from 'node:test'
import assert from 'node:assert/strict'
import { LIVENESS_TIMEOUT_MS, PONG_FRAME, PROTOCOL } from './chatProtocol.ts'
import {
  ChatConnection, STOP_WAIT_MS, pendingToShow, type ChatState, type OutgoingFile, type PendingSend, type RoomTarget, type StreamHandlers,
} from './chatConnection.ts'
import { reactionsOn } from './chatReactions.ts'
import { sha256Hex } from './sha256.ts'
import { GAP_TEXT, emptyTranscript as emptyTranscriptForTest } from './chatTranscript.ts'

// ── fakes ───────────────────────────────────────────────────────────────────

interface Call { method: string; url: string; body: unknown; headers: Record<string, string> }
type Reply = { status: number; body?: unknown } | 'network-error'
type Route = (call: Call) => Reply | Promise<Reply>

/** The chat service, as fetch sees it. Routes are tried newest first; a route returning undefined passes. */
class FakeServer {
  calls: Call[] = []
  private routes: Array<{ method: string; match: RegExp; reply: Route }> = []

  on(method: string, match: RegExp, reply: Route | Reply): this {
    this.routes.unshift({ method, match, reply: typeof reply === 'function' ? reply : () => reply })
    return this
  }

  fetch = async (url: string, init?: RequestInit): Promise<Response> => {
    const method = init?.method ?? 'GET'
    // A JSON body is read; a file's bytes are kept as they were sent.
    const body = typeof init?.body === 'string' ? JSON.parse(init.body) : init?.body ?? null
    const call = { method, url, body, headers: Object.fromEntries(new Headers(init?.headers).entries()) }
    this.calls.push(call)
    const route = this.routes.find(r => r.method === method && r.match.test(url))
    if (!route) throw new Error(`no route for ${method} ${url}`)
    const reply = await route.reply(call)
    if (reply === 'network-error') throw new TypeError('Failed to fetch')
    return new Response(reply.body === undefined ? null : JSON.stringify(reply.body), { status: reply.status })
  }

  callsTo(method: string, match: RegExp): Call[] {
    return this.calls.filter(c => c.method === method && match.test(c.url))
  }
}

class FakeStream {
  sent: string[] = []
  closed = false
  readonly url: string
  readonly handlers: StreamHandlers
  constructor(url: string, handlers: StreamHandlers) { this.url = url; this.handlers = handlers }
  deliver(frame: unknown) { this.handlers.message(typeof frame === 'string' ? frame : JSON.stringify(frame)) }
  hello() { this.deliver({ protocol: PROTOCOL, kind: 'hello', conversationId: 'C1', nextSeq: 1, retainedFloorSeq: 1 }) }
  serverClose(code: number, reason = '') { this.handlers.close(code, reason) }
}

/** Timers in virtual time. */
class Clock {
  now = 0
  private tasks: Array<{ at: number; fn: () => void; live: boolean; ms: number }> = []
  schedule = (fn: () => void, ms: number) => {
    const task = { at: this.now + ms, fn, live: true, ms }
    this.tasks.push(task)
    return () => { task.live = false }
  }
  /** Delays of the timers still waiting, other than the stream watchdog. */
  pending(): number[] { return this.tasks.filter(t => t.live && t.ms !== LIVENESS_TIMEOUT_MS).map(t => t.ms) }
  advance(ms: number) {
    const until = this.now + ms
    for (;;) {
      const due = this.tasks.filter(t => t.live && t.at <= until).sort((a, b) => a.at - b.at)[0]
      if (!due) break
      due.live = false
      this.now = due.at
      due.fn()
    }
    this.now = until
  }
}

/** Let every awaited fetch and JSON read settle. */
const settle = () => new Promise(resolve => setTimeout(resolve, 5))

function event(seq: number, kind: string, submissionId = '', payload: Record<string, unknown> = {}) {
  return {
    protocol: PROTOCOL, eventId: `e${seq}`, seq, emittedAt: '2026-11-13T00:00:00Z', kind,
    identity: { principalId: 'owner', role: 'owner', channelId: 'client', conversationId: 'C1', submissionId, attempt: 1 },
    payload,
  }
}

function catchUp(events: unknown[], hasMore = false) {
  return { status: 200, body: { protocol: PROTOCOL, events, nextAfterSeq: 0, hasMore } }
}

/** A chat service with one conversation, C1, holding `history`. */
function chatService(history: unknown[] = []) {
  return new FakeServer()
    .on('GET', /^\/v1\/session$/, { status: 200, body: { protocol: PROTOCOL, principalId: 'owner', limits: { inboundTextBytes: 64, catchUpLimitDefault: 200, catchUpLimitMax: 1000, identifierMaxLength: 128, outboundBufferEvents: 256 }, speech: { stt: true, tts: false } } })
    .on('POST', /^\/v1\/conversations$/, { status: 200, body: { protocol: PROTOCOL, conversationId: 'C1', agent: 'cto', nextSeq: history.length + 1, retainedFloorSeq: 1 } })
    .on('GET', /^\/v1\/conversations\/C1\/events/, call => eventsAnswer(history, call.url))
}

/** What the chat service answers a catch-up read of `history` with, forward or backward. */
function eventsAnswer(history: unknown[], url: string) {
  const query = new URL(url, 'http://x').searchParams
  const seqOf = (e: unknown) => (e as { seq: number }).seq
  // A window around one seq (#833) or event (#978): half the limit below it, the rest from it.
  const eventId = query.get('aroundEventId')
  if (eventId !== null && !history.some(e => (e as { eventId: string }).eventId === eventId)) {
    return { status: 404, body: { protocol: PROTOCOL, code: 'event_not_found' } }
  }
  if (eventId !== null || query.has('aroundSeq')) {
    const around = Number(eventId?.slice(1) ?? query.get('aroundSeq'))
    const limit = Number(query.get('limit'))
    const below = history.filter(e => seqOf(e) < around)
    const from = history.filter(e => seqOf(e) >= around)
    const older = below.slice(below.length - Math.min(below.length, Math.floor(limit / 2)))
    const newer = from.slice(0, limit - Math.floor(limit / 2))
    const window = [...older, ...newer]
    return { status: 200, body: {
      protocol: PROTOCOL, events: window, nextAfterSeq: window.length ? seqOf(window[window.length - 1]) : around - 1,
      hasMore: from.length > newer.length, hasOlder: below.length > older.length, hasNewer: from.length > newer.length,
    } }
  }
  // Backwards (#832), as the chat service reads: the newest page below beforeSeq, oldest first.
  if (query.has('beforeSeq')) {
    const before = Number(query.get('beforeSeq'))
    const below = history.filter(e => seqOf(e) < before)
    const page = below.slice(-Number(query.get('limit')))
    return { status: 200, body: { protocol: PROTOCOL, events: page, nextAfterSeq: before - 1, hasMore: below.length > page.length } }
  }
  const after = Number(query.get('afterSeq'))
  const rest = history.filter(e => seqOf(e) > after)
  const page = rest.slice(0, Number(query.get('limit')) || rest.length)
  return catchUp(page, rest.length > page.length)
}

function connect(server: FakeServer, options: { ids?: string[]; retained?: ChatState; room?: RoomTarget } = {}) {
  const clock = new Clock()
  const streams: FakeStream[] = []
  const states: ChatState[] = []
  const ids = [...(options.ids ?? ['sub-1', 'sub-2', 'sub-3'])]
  const chat = new ChatConnection(options.room ?? 'cto', {
    fetch: server.fetch,
    openStream: (url, handlers) => {
      const stream = new FakeStream(url, handlers)
      streams.push(stream)
      return { send: data => { stream.sent.push(data) }, close: () => { stream.closed = true } }
    },
    schedule: clock.schedule,
    random: () => 1,
    now: () => clock.now,
    wsBase: 'wss://fleet.example',
    clientInstanceId: 'browser-1',
    newId: () => ids.shift() ?? 'sub-x',
  }, state => states.push(state), options.retained)
  return { chat, clock, streams, states, last: () => chat.current, stream: () => streams[streams.length - 1] }
}

// ── connecting ──────────────────────────────────────────────────────────────

test('first connection: limits, the "main" thread with this agent, catch-up from 0, then the stream at the cursor', async () => {
  const server = chatService([
    event(1, 'submission.text', 'S1', { text: 'hello' }),
    event(2, 'turn.final', 'S1', { text: 'hi there', completion: 'completed' }),
  ])
  const { chat, stream, last } = connect(server)
  chat.start()
  await settle()

  // The thread opens at its end (#832), then reads forward from there for anything appended since.
  assert.deepEqual(server.calls.map(c => `${c.method} ${c.url}`), [
    'GET /v1/session',
    'POST /v1/conversations',
    'GET /v1/conversations/C1/events?beforeSeq=3&limit=100',
    'GET /v1/conversations/C1/events?afterSeq=2&limit=1000',
  ])
  assert.deepEqual(server.calls[1].body, { protocol: PROTOCOL, externalRef: 'main', agent: 'cto', clientInstanceId: 'browser-1' })
  assert.equal(stream().url, 'wss://fleet.example/v1/conversations/C1/stream?clientInstanceId=browser-1&afterSeq=2')
  assert.equal(last().phase, 'connecting')
  assert.equal(last().connectedOnce, false)
  assert.equal(last().limits.inboundTextBytes, 64)
  assert.deepEqual(last().speech, { stt: true, tts: false })
  assert.deepEqual(last().transcript.entries.map(e => e.type), ['you', 'agent'])

  stream().hello()
  assert.equal(last().phase, 'live')
  assert.equal(last().connectedOnce, true)

  stream().deliver(event(3, 'submission.text', 'S2', { text: 'again' }))
  assert.equal(last().transcript.lastSeq, 3)
  assert.equal(last().transcript.entries.length, 3)
  chat.dispose()
})

test('catch-up reads every page before the stream attaches', async () => {
  const server = chatService()
  server.on('GET', /^\/v1\/conversations\/C1\/events/, call => {
    const after = Number(new URL(call.url, 'http://x').searchParams.get('afterSeq'))
    return after === 0
      ? catchUp([event(1, 'submission.text', 'S1', { text: 'a' }), event(2, 'turn.started', 'S1')], true)
      : catchUp([event(3, 'turn.final', 'S1', { text: 'b', completion: 'completed' })], false)
  })
  const { chat, stream } = connect(server)
  chat.start()
  await settle()
  assert.deepEqual(server.callsTo('GET', /events/).map(c => c.url), [
    '/v1/conversations/C1/events?afterSeq=0&limit=1000',
    '/v1/conversations/C1/events?afterSeq=2&limit=1000',
  ])
  assert.match(stream().url, /afterSeq=3$/)
  chat.dispose()
})

test('a ping is answered with a pong, and that is the only thing the page ever sends on the stream', async () => {
  const { chat, stream } = connect(chatService())
  chat.start()
  await settle()
  stream().hello()
  stream().deliver({ kind: 'ping' })
  stream().deliver({ kind: 'ping' })
  assert.deepEqual(stream().sent, [PONG_FRAME, PONG_FRAME])
  chat.dispose()
})

test('a lost stream reconnects after a backoff and catches up from the cursor, without opening the thread again', async () => {
  const history = [event(1, 'submission.text', 'S1', { text: 'hello' })]
  const server = chatService(history)
  const { chat, clock, streams, stream, last } = connect(server)
  chat.start()
  await settle()
  stream().hello()

  // Something lands while the network is down.
  history.push(event(2, 'turn.final', 'S1', { text: 'answer', completion: 'completed' }))
  stream().serverClose(1006)
  assert.equal(last().phase, 'waiting')
  assert.deepEqual(clock.pending(), [1000])

  clock.advance(1000)
  assert.equal(last().phase, 'connecting')
  assert.equal(last().connectedOnce, true, 'a reconnect, not a first connection')
  await settle()
  assert.equal(server.callsTo('GET', /\/v1\/session/).length, 1)
  assert.equal(server.callsTo('POST', /^\/v1\/conversations$/).length, 1)
  assert.equal(server.callsTo('GET', /events/).at(-1)!.url, '/v1/conversations/C1/events?afterSeq=1&limit=1000')
  assert.equal(streams.length, 2)
  assert.match(stream().url, /afterSeq=2$/)
  assert.deepEqual(last().transcript.entries.map(e => e.type), ['you', 'agent'])
  chat.dispose()
})

test('the backoff grows while reconnects keep failing, and resets after a connection that stayed up a minute', async () => {
  const server = chatService()
  const { chat, clock, stream, last } = connect(server)
  chat.start()
  await settle()
  stream().hello()

  server.on('GET', /\/events/, 'network-error')
  stream().serverClose(1006)
  assert.deepEqual(clock.pending(), [1000])
  clock.advance(1000); await settle()
  assert.deepEqual(clock.pending(), [2000])
  clock.advance(2000); await settle()
  assert.deepEqual(clock.pending(), [4000])
  assert.equal(last().phase, 'waiting')
  assert.equal(last().problem, 'The chat service did not answer.')

  // The service comes back; the connection stays up for a minute, then drops.
  server.on('GET', /\/events/, catchUp([]))
  clock.advance(4000); await settle()
  stream().hello()
  clock.advance(30_000); stream().deliver({ kind: 'ping' })
  clock.advance(30_000); stream().deliver({ kind: 'ping' })
  stream().serverClose(1006)
  assert.deepEqual(clock.pending(), [1000])
  chat.dispose()
})

test('a stream that goes quiet is replaced: no frame for 45 s means it is dead', async () => {
  const { chat, clock, streams, stream, last } = connect(chatService())
  chat.start()
  await settle()
  stream().hello()
  clock.advance(LIVENESS_TIMEOUT_MS - 1)
  stream().deliver({ kind: 'ping' })
  clock.advance(LIVENESS_TIMEOUT_MS - 1)
  assert.equal(last().phase, 'live')

  clock.advance(1)
  assert.equal(streams[0].closed, true)
  assert.equal(last().phase, 'waiting')
  assert.equal(last().problem, 'The connection to the chat service went quiet.')
  clock.advance(1000); await settle()
  assert.equal(streams.length, 2)
  chat.dispose()
})

test('superseded by another tab: stays closed, no timer, until the person asks for it here', async () => {
  const server = chatService()
  const { chat, clock, streams, stream, last } = connect(server)
  chat.start()
  await settle()
  stream().hello()
  stream().serverClose(4409, 'superseded')
  assert.equal(last().phase, 'stopped')
  assert.equal(last().stopReason, 'superseded')
  assert.deepEqual(clock.pending(), [])

  chat.reconnectNow()
  await settle()
  assert.equal(streams.length, 2)
  assert.equal(last().phase, 'connecting')
  chat.dispose()
})

test('a rate-limited stream waits exactly as long as the chat service said', async () => {
  const { chat, clock, stream } = connect(chatService())
  chat.start()
  await settle()
  stream().serverClose(4429, '7')
  assert.deepEqual(clock.pending(), [7000])
  chat.dispose()
})

test('chat switched off for the agent: stopped with the sentence that says where to turn it on', async () => {
  const server = chatService()
    .on('POST', /^\/v1\/conversations$/, { status: 409, body: { protocol: PROTOCOL, code: 'agent_unavailable', message: 'This agent does not accept chat.' } })
  const { chat, clock, streams, last } = connect(server)
  chat.start()
  await settle()
  assert.equal(last().phase, 'stopped')
  assert.equal(last().stopReason, 'agent-unavailable')
  assert.equal(last().problem, 'Chat is off for this agent. Turn it on in the agent’s settings (Config → General → Chat).')
  assert.equal(streams.length, 0)
  assert.deepEqual(clock.pending(), [])
  assert.equal(chat.canSend(), false)
  chat.dispose()
})

test('signed out at the chat service: stopped, not retried in a loop', async () => {
  const server = chatService().on('GET', /^\/v1\/session$/, { status: 401, body: { protocol: PROTOCOL, code: 'unauthorized', message: 'x' } })
  const { chat, clock, last } = connect(server)
  chat.start()
  await settle()
  assert.equal(last().stopReason, 'signed-out')
  assert.deepEqual(clock.pending(), [])
  chat.dispose()
})

test('no conversation routes: chat is not set up, said once and not retried', async () => {
  const server = chatService().on('POST', /^\/v1\/conversations$/, { status: 404 })
  const { chat, clock, last } = connect(server)
  chat.start()
  await settle()
  assert.equal(last().stopReason, 'not-set-up')
  assert.match(last().problem!, /Chat isn’t set up/)
  assert.deepEqual(clock.pending(), [])
  chat.dispose()
})

test('a chat service that is not reachable yet is retried, and the reason is shown', async () => {
  const server = chatService().on('GET', /^\/v1\/session$/, { status: 502 })
  const { chat, clock, streams, last } = connect(server)
  chat.start()
  await settle()
  assert.equal(last().phase, 'waiting')
  assert.equal(last().problem, 'The chat service is not available (HTTP 502).')

  server.on('GET', /^\/v1\/session$/, { status: 200, body: { limits: {} } })
  clock.advance(1000); await settle()
  assert.equal(streams.length, 1)
  chat.dispose()
})

test('a cursor the conversation does not have: read it again from the start, once', async () => {
  const server = chatService()
  let refused = 0
  server.on('GET', /\/events/, call => {
    if (call.url.includes('afterSeq=5')) { refused++; return { status: 400, body: { code: 'invalid_cursor' } } }
    return catchUp([event(1, 'submission.text', 'S1', { text: 'restored' })])
  })
  const { chat, clock, stream, last } = connect(server)
  // Pretend this page had read further than the restored database holds.
  chat.start()
  await settle()
  stream().hello()
  for (const seq of [2, 3, 4, 5]) stream().deliver(event(seq, 'turn.progress', 'S1', { activity: 'typing' }))
  stream().serverClose(1006)
  clock.advance(1000); await settle()

  assert.equal(refused, 1)
  assert.deepEqual(server.callsTo('GET', /events/).map(c => c.url).slice(-2), [
    '/v1/conversations/C1/events?afterSeq=5&limit=1000',
    '/v1/conversations/C1/events?afterSeq=0&limit=1000',
  ])
  assert.equal(last().transcript.lastSeq, 1)
  assert.match(stream().url, /afterSeq=1$/)
  chat.dispose()
})

test('a conversation that is gone is opened again from nothing', async () => {
  const server = chatService([event(1, 'submission.text', 'S1', { text: 'old' })])
  const { chat, clock, stream, last } = connect(server)
  chat.start()
  await settle()
  stream().serverClose(1006)
  server.on('GET', /\/v1\/conversations\/C1\/events/, { status: 404, body: { code: 'conversation_not_found' } })
  server.on('POST', /^\/v1\/conversations$/, { status: 200, body: { conversationId: 'C2', nextSeq: 1, retainedFloorSeq: 1 } })
  server.on('GET', /\/v1\/conversations\/C2\/events/, catchUp([]))

  clock.advance(1000); await settle()
  assert.equal(last().phase, 'waiting')
  assert.equal(last().conversationId, null)
  assert.equal(last().transcript.entries.length, 0)

  clock.advance(clock.pending()[0]); await settle()
  assert.equal(last().conversationId, 'C2')
  assert.match(stream().url, /\/C2\/stream/)
  chat.dispose()
})

// ── sending ─────────────────────────────────────────────────────────────────

// ── opening at the end, and paging up (#832) ────────────────────────────────

/** A long thread: 250 messages, one event each. */
const longHistory = () => Array.from({ length: 250 }, (_, i) => event(i + 1, 'submission.text', `S${i + 1}`, { text: `m${i + 1}` }))

test('a long thread opens at its last page, attaches the stream at the end, and pages up to its start', async () => {
  const server = chatService(longHistory())
  const { chat, stream, last } = connect(server)
  chat.start()
  await settle()

  const events = () => server.callsTo('GET', /\/events/).map(c => c.url.split('?')[1])
  assert.deepEqual(events(), ['beforeSeq=251&limit=100', 'afterSeq=250&limit=1000'])
  assert.equal(stream().url, 'wss://fleet.example/v1/conversations/C1/stream?clientInstanceId=browser-1&afterSeq=250')
  assert.equal(last().transcript.entries.length, 100)
  assert.equal(last().transcript.firstSeq, 151)
  assert.equal(last().transcript.hasOlder, true)
  stream().hello()

  await chat.loadOlder()
  assert.equal(events()[2], 'beforeSeq=151&limit=100')
  assert.equal(last().transcript.firstSeq, 51)
  assert.equal(last().transcript.entries.length, 200)
  assert.equal(last().older, 'idle')

  // A message arriving live while the page above is read lands at the end, once.
  stream().deliver(event(251, 'submission.text', 'S251', { text: 'm251' }))
  await chat.loadOlder()
  const texts = last().transcript.entries.map(e => (e.type === 'you' ? e.text : ''))
  assert.equal(texts.length, 251)
  assert.deepEqual([texts[0], texts[249], texts[250]], ['m1', 'm250', 'm251'])
  assert.equal(new Set(texts).size, 251)
  assert.equal(last().transcript.hasOlder, false)

  // Nothing further up: no request.
  await chat.loadOlder()
  assert.equal(events().length, 4)
  chat.dispose()
})

test('a newest page that could not be read is asked for again, not replaced by the whole history', async () => {
  const history = longHistory()
  let tries = 0
  const server = chatService(history).on('GET', /^\/v1\/conversations\/C1\/events/, call =>
    call.url.includes('beforeSeq') && tries++ === 0 ? { status: 503 } : eventsAnswer(history, call.url))
  const { chat, stream, last } = connect(server)
  chat.start()
  await settle()
  assert.equal(last().phase, 'waiting')
  assert.equal(last().pendingTail, 251)

  chat.reconnectNow()
  await settle()
  const reads = server.callsTo('GET', /\/events/).map(c => c.url.split('?')[1])
  assert.deepEqual(reads, ['beforeSeq=251&limit=100', 'beforeSeq=251&limit=100', 'afterSeq=250&limit=1000'])
  assert.equal(last().transcript.entries.length, 100)
  assert.equal(last().pendingTail, null)
  assert.equal(stream().url, 'wss://fleet.example/v1/conversations/C1/stream?clientInstanceId=browser-1&afterSeq=250')
  chat.dispose()
})

test('a thread left while its newest page was on its way reads that page again when it is opened again', async () => {
  const history = longHistory()
  let held = true
  const server = chatService(history).on('GET', /^\/v1\/conversations\/C1\/events/, call =>
    held && call.url.includes('beforeSeq') ? new Promise<Reply>(() => {}) : eventsAnswer(history, call.url))
  const first = connect(server)
  first.chat.start()
  await settle()
  // Another thread was picked: this connection goes, its state is kept for the way back.
  first.chat.dispose()
  const retained = first.last()
  assert.equal(retained.conversationId, 'C1')
  assert.equal(retained.pendingTail, 251)

  held = false
  const again = connect(server, { retained })
  again.chat.start()
  await settle()
  const reads = server.callsTo('GET', /\/events/).map(c => c.url.split('?')[1])
  assert.deepEqual(reads, ['beforeSeq=251&limit=100', 'beforeSeq=251&limit=100', 'afterSeq=250&limit=1000'])
  assert.equal(server.callsTo('POST', /^\/v1\/conversations$/).length, 1)
  assert.equal(again.last().transcript.entries.length, 100)
  assert.equal(again.stream().url, 'wss://fleet.example/v1/conversations/C1/stream?clientInstanceId=browser-1&afterSeq=250')
  again.chat.dispose()
})

test('an older chat service\'s first page keeps its expired-history line', async () => {
  // Retention has moved the floor to 10. A service from before #832 ignores beforeSeq and answers
  // from the start: the gap first, then its first page — two events, so its cursor is plainly not
  // beforeSeq - 1.
  const history = Array.from({ length: 5 }, (_, i) => event(i + 10, 'submission.text', `S${i}`, { text: `m${i}` }))
  const server = chatService(history)
    .on('POST', /^\/v1\/conversations$/, { status: 200, body: { protocol: PROTOCOL, conversationId: 'C1', agent: 'cto', nextSeq: 15, retainedFloorSeq: 10 } })
    .on('GET', /^\/v1\/conversations\/C1\/events/, call => {
      const query = new URL(call.url, 'http://x').searchParams
      const after = Number(query.get('afterSeq'))
      const rest = history.filter(e => e.seq > after)
      const page = query.has('beforeSeq') ? rest.slice(0, 2) : rest
      return {
        status: 200, body: {
          protocol: PROTOCOL, events: page, nextAfterSeq: page[page.length - 1]?.seq ?? after, hasMore: page.length < rest.length,
          ...(after < 9 ? { gap: { fromSeq: after + 1, toSeq: 9, retainedFloorSeq: 10 } } : {}),
        },
      }
    })
  const { chat, last } = connect(server)
  chat.start()
  await settle()

  const shown = last().transcript.entries.map(e => 'text' in e && e.text)
  assert.deepEqual(shown, [GAP_TEXT, 'm0', 'm1', 'm2', 'm3', 'm4'])
  assert.equal(last().transcript.hasOlder, false)
  chat.dispose()
})

test('a chat service from before beforeSeq answers the first page; the thread is then read forward from the start', async () => {
  const history = longHistory()
  const server = chatService(history).on('GET', /^\/v1\/conversations\/C1\/events/, call => {
    const after = Number(new URL(call.url, 'http://x').searchParams.get('afterSeq'))
    const rest = history.filter(e => e.seq > after)
    const page = rest.slice(0, 100)
    return { status: 200, body: { protocol: PROTOCOL, events: page, nextAfterSeq: page[page.length - 1]?.seq ?? after, hasMore: rest.length > 100 } }
  })
  const { chat, last } = connect(server)
  chat.start()
  await settle()

  assert.equal(last().transcript.entries.length, 250)
  assert.equal(last().transcript.firstSeq, 1)
  assert.equal(last().transcript.hasOlder, false)
  chat.dispose()
})

test('a page above that cannot be read says so and changes nothing', async () => {
  const server = chatService(longHistory())
  const { chat, stream, last } = connect(server)
  chat.start()
  await settle()
  stream().hello()
  const before = last().transcript

  server.on('GET', /beforeSeq=151/, { status: 503 })
  await chat.loadOlder()
  assert.equal(last().older, 'failed')
  assert.equal(last().transcript, before)
  chat.dispose()
})

// ── search and jumping to a message (#833) ──────────────────────────────────

test('search asks for the trimmed words, newest first, and pages below the last match', async () => {
  const server = chatService(longHistory())
    .on('GET', /^\/v1\/conversations\/C1\/search/, { status: 200, body: { protocol: PROTOCOL, matches: [
      { seq: 200, eventId: 'e200', kind: 'submission.text', emittedAt: '2026-11-13T00:00:00Z', snippet: 'm200' },
      { seq: 20, eventId: 'e20', kind: 'submission.text', emittedAt: 'nope', snippet: 'm20' },
      { seq: 0, eventId: 'bad' },
    ], hasMore: true } })
  const { chat } = connect(server)
  chat.start()
  await settle()

  const page = await chat.search('  m20 ')
  assert.deepEqual(page?.matches.map(m => [m.seq, m.eventId, m.emittedAt === null]), [[200, 'e200', false], [20, 'e20', true]])
  assert.equal(page?.hasMore, true)
  await chat.search('m20', 20)
  assert.deepEqual(server.callsTo('GET', /\/search/).map(c => c.url.split('?')[1]), ['q=m20&limit=20', 'q=m20&limit=20&beforeSeq=20'])
  assert.equal(await chat.search('   '), null)
  chat.dispose()
})

test('a match the page holds is shown where it is; an older one is read as a window beside the live end', async () => {
  const server = chatService(longHistory())
  const { chat, stream, last } = connect(server)
  chat.start()
  await settle()
  stream().hello()

  assert.equal(await chat.jumpTo(200), 'shown')
  assert.equal(last().jump, null)
  assert.equal(server.callsTo('GET', /aroundSeq/).length, 0)

  assert.equal(await chat.jumpTo(40), 'shown')
  assert.equal(server.callsTo('GET', /aroundSeq/)[0].url.split('?')[1], 'aroundSeq=40&limit=100')
  const jump = last().jump!
  assert.deepEqual([jump.transcript.firstSeq, jump.transcript.lastSeq, jump.transcript.hasOlder, jump.hasNewer], [1, 89, false, true])
  // The live end still holds its own page and keeps following the stream underneath.
  assert.equal(last().transcript.firstSeq, 151)
  stream().deliver(event(251, 'submission.text', 'S251', { text: 'm251' }))
  assert.equal(last().transcript.lastSeq, 251)
  assert.equal(last().jump!.transcript.lastSeq, 89)

  // A match inside the stretch needs nothing read.
  assert.equal(await chat.jumpTo(60), 'shown')
  assert.equal(server.callsTo('GET', /aroundSeq/).length, 1)

  chat.leaveJump()
  assert.equal(last().jump, null)
  chat.dispose()
})

test('paging down from a stretch joins it to the live end, once, with nothing missing or twice', async () => {
  const server = chatService(longHistory())
  const { chat, stream, last } = connect(server)
  chat.start()
  await settle()
  stream().hello()
  await chat.jumpTo(40)

  // 90 to 189 reaches what the live end holds (151 on): one transcript again.
  await chat.loadNewer()
  assert.deepEqual(server.callsTo('GET', /afterSeq=89/).map(c => c.url.split('?')[1]), ['afterSeq=89&limit=100'])
  assert.equal(last().jump, null)
  const texts = last().transcript.entries.map(e => 'text' in e && e.text)
  assert.equal(texts.length, 250)
  assert.equal(new Set(texts).size, 250)
  assert.deepEqual([texts[0], texts[249]], ['m1', 'm250'])
  assert.equal(last().transcript.hasOlder, false)
  chat.dispose()
})

test('a stretch far from the live end pages down one page at a time until it reaches it', async () => {
  const history = Array.from({ length: 450 }, (_, i) => event(i + 1, 'submission.text', `S${i + 1}`, { text: `m${i + 1}` }))
  const server = chatService(history)
  const { chat, stream, last } = connect(server)
  chat.start()
  await settle()
  stream().hello()
  await chat.jumpTo(40)

  await chat.loadNewer()
  assert.equal(last().jump?.transcript.lastSeq, 189)
  assert.equal(last().jump?.hasNewer, true)
  await chat.loadNewer()
  assert.equal(last().jump?.transcript.lastSeq, 289)
  // 290 to 389 reaches the live end's page (351 on).
  await chat.loadNewer()
  assert.equal(last().jump, null)
  assert.equal(last().transcript.entries.length, 450)
  chat.dispose()
})

test('a window that already reaches the live end is folded into it at once', async () => {
  const server = chatService(longHistory())
  const { chat, stream, last } = connect(server)
  chat.start()
  await settle()
  stream().hello()

  assert.equal(await chat.jumpTo(140), 'shown')
  assert.equal(last().jump, null)
  assert.equal(last().transcript.firstSeq, 90)
  assert.equal(last().transcript.hasOlder, true)
  assert.equal(last().transcript.entries.length, 161)
  chat.dispose()
})

test('a slow window for a stretch already left, or for an earlier jump, is dropped when it arrives', async () => {
  const history = longHistory()
  const held: Array<{ url: string; answer: (reply: Reply) => void }> = []
  const server = chatService(history).on('GET', /aroundSeq/, call =>
    new Promise<Reply>(resolve => { held.push({ url: call.url, answer: resolve }) }))
  const { chat, stream, last } = connect(server)
  chat.start()
  await settle()
  stream().hello()
  const release = (i: number) => held[i].answer(eventsAnswer(history, held[i].url) as Reply)

  // Jump to latest while the window is on its way: the window must not pull the page back.
  const left = chat.jumpTo(40)
  await settle()
  chat.leaveJump()
  release(0)
  assert.equal(await left, 'superseded')
  assert.equal(last().jump, null)

  // A newer match on the live page while an older one is on its way: the newer choice stands.
  const older = chat.jumpTo(40)
  await settle()
  assert.equal(await chat.jumpTo(200), 'shown')
  release(1)
  assert.equal(await older, 'superseded')
  assert.equal(last().jump, null)

  // Two old matches, answered in the wrong order: the later choice is what is shown.
  const first = chat.jumpTo(20)
  await settle()
  const second = chat.jumpTo(60)
  await settle()
  release(3)
  assert.equal(await second, 'shown')
  release(2)
  assert.equal(await first, 'superseded')
  const shown = last().jump!.transcript
  assert.equal(shown.firstSeq <= 60 && shown.lastSeq >= 60, true)
  assert.equal(shown.firstSeq, 10)
  chat.dispose()
})

test('cancelling drops a window still on its way and keeps a stretch already shown', async () => {
  const history = longHistory()
  const held: Array<{ url: string; answer: (reply: Reply) => void }> = []
  const server = chatService(history).on('GET', /aroundSeq/, call =>
    held.length === 0 ? eventsAnswer(history, call.url) : new Promise<Reply>(resolve => { held.push({ url: call.url, answer: resolve }) }))
  const { chat, stream, last } = connect(server)
  chat.start()
  await settle()
  stream().hello()

  held.push({ url: '', answer: () => {} })
  const pending = chat.jumpTo(40)
  await settle()
  chat.cancelJump()
  held[1].answer(eventsAnswer(history, held[1].url) as Reply)
  assert.equal(await pending, 'superseded')
  assert.equal(last().jump, null)

  // A stretch on screen is the person's; cancelling what is on its way leaves it.
  held.length = 0
  assert.equal(await chat.jumpTo(40), 'shown')
  chat.cancelJump()
  assert.equal(last().jump?.transcript.firstSeq, 1)
  chat.dispose()
})

test('a window that cannot be read changes nothing and says so', async () => {
  const server = chatService(longHistory()).on('GET', /aroundSeq/, { status: 503 })
  const { chat, stream, last } = connect(server)
  chat.start()
  await settle()
  stream().hello()
  const before = last().transcript

  assert.equal(await chat.jumpTo(40), 'failed')
  assert.equal(last().jump, null)
  assert.equal(last().transcript, before)
  chat.dispose()
})

test('#978: a linked message the page holds is shown where it is; an older one is read as a window by its id', async () => {
  const server = chatService(longHistory())
  const { chat, last } = await live(server)

  assert.equal(await chat.openMessage('e200'), true)
  assert.equal(last().jump, null)
  assert.equal(server.callsTo('GET', /around/).length, 0)

  assert.equal(await chat.openMessage('e40'), true)
  assert.deepEqual(server.callsTo('GET', /around/).map(c => c.url.split('?')[1]), ['aroundEventId=e40&limit=100'])
  const jump = last().jump!
  assert.deepEqual([jump.transcript.firstSeq, jump.transcript.lastSeq, jump.hasNewer], [1, 89, true])

  // In the stretch shown: nothing read. Back in the live end: the stretch is left.
  assert.equal(await chat.openMessage('e60'), true)
  assert.equal(await chat.openMessage('e250'), true)
  assert.equal(server.callsTo('GET', /around/).length, 1)
  assert.equal(last().jump, null)
  assert.equal(last().notice, null)
  chat.dispose()
})

test('#978: a linked message the thread does not have leaves it as it is, with a notice the next link clears', async () => {
  // e40 is a turn starting: an event of the thread, and no message of it.
  const history = longHistory().map((e, i) => (i === 39 ? event(40, 'turn.started', 'S40') : e))
  const server = chatService(history)
  const { chat, last } = await live(server)
  const before = last().transcript

  for (const gone of ['e999', 'e40']) {
    assert.equal(await chat.openMessage(gone), false)
    assert.equal(last().notice, 'Message not found in this thread.')
    assert.equal(last().jump, null)
    assert.equal(last().transcript, before)
    assert.equal(last().phase, 'live')
    chat.dismissNotice()
  }
  // What the link names is no event id.
  server.on('GET', /aroundEventId/, { status: 400, body: { code: 'invalid_cursor' } })
  assert.equal(await chat.openMessage('not an id'), false)
  assert.equal(last().notice, 'Message not found in this thread.')
  assert.equal(await chat.openMessage('e200'), true)
  assert.equal(last().notice, null)
  chat.dispose()
})

test('#978: a linked message that could not be read, or a chat service that cannot look one up, says so', async () => {
  const server = chatService(longHistory())
  const { chat, last } = await live(server)
  // From before aroundEventId: the parameter is ignored, and the first page is the answer.
  for (const answer of [{ status: 503 }, catchUp(longHistory().slice(0, 100), true)]) {
    server.on('GET', /aroundEventId/, answer)
    assert.equal(await chat.openMessage('e40'), false)
    assert.match(last().notice!, /could not be loaded/)
    assert.equal(last().jump, null)
    assert.equal(last().transcript.firstSeq, 151)
  }
  chat.dispose()
})

test('#978: a linked message on its way is dropped, without a notice, when the person goes elsewhere', async () => {
  let release: (reply: Reply) => void = () => {}
  const server = chatService(longHistory()).on('GET', /aroundEventId/, () => new Promise<Reply>(resolve => { release = resolve }))
  const { chat, last } = await live(server)

  const opening = chat.openMessage('e40')
  await settle()
  chat.leaveJump()
  release({ status: 404, body: { code: 'event_not_found' } })
  assert.equal(await opening, false)
  assert.equal(last().jump, null)
  assert.equal(last().notice, null)
  chat.dispose()
})

async function live(server = chatService()) {
  const harness = connect(server)
  harness.chat.start()
  await settle()
  harness.stream().hello()
  return harness
}

test('sending: a create with the same id as idempotency key, shown as sending, then sent, then replaced by the transcript', async () => {
  const server = chatService()
  let release: (reply: Reply) => void = () => {}
  server.on('POST', /\/submissions$/, () => new Promise<Reply>(resolve => { release = resolve }))
  const { chat, stream, last } = await live(server)

  assert.equal(chat.send('hello *there*'), null)
  assert.deepEqual(last().pending.map(p => [p.text, p.status]), [['hello *there*', 'sending']])
  await settle()
  const post = server.callsTo('POST', /\/submissions$/)[0]
  assert.equal(post.url, '/v1/conversations/C1/submissions')
  assert.deepEqual(post.body, { protocol: PROTOCOL, type: 'create', submissionId: 'sub-1', idempotencyKey: 'sub-1', text: 'hello *there*' })

  release({ status: 201, body: { protocol: PROTOCOL, submissionId: 'sub-1', acceptedSeq: 1 } })
  await settle()
  assert.deepEqual(last().pending.map(p => [p.status, p.acceptedSeq]), [['sent', 1]])

  stream().deliver(event(1, 'submission.text', 'INTERNAL-1', { text: 'hello *there*' }))
  assert.deepEqual(last().pending, [])
  assert.deepEqual(last().transcript.entries.map(e => e.type), ['you'])
  chat.dispose()
})

test('when the stream shows the message before the answer arrives, it is not shown twice', async () => {
  const server = chatService()
  let release: (reply: Reply) => void = () => {}
  server.on('POST', /\/submissions$/, () => new Promise<Reply>(resolve => { release = resolve }))
  const { chat, stream, last } = await live(server)
  chat.send('quick')
  await settle()
  stream().deliver(event(1, 'submission.text', 'INTERNAL-1', { text: 'quick' }))
  release({ status: 201, body: { submissionId: 'sub-1', acceptedSeq: 1 } })
  await settle()
  assert.deepEqual(last().pending, [])
  chat.dispose()
})

test('a send whose answer was lost can be retried, with the same ids, so it cannot run twice', async () => {
  const server = chatService().on('POST', /\/submissions$/, 'network-error')
  const { chat, last } = await live(server)
  chat.send('important')
  await settle()
  const failed = last().pending[0]
  assert.equal(failed.status, 'failed')
  assert.equal(failed.canRetry, true)
  assert.match(failed.problem!, /cannot start a second turn/)

  server.on('POST', /\/submissions$/, { status: 201, body: { submissionId: 'sub-1', acceptedSeq: 4 } })
  chat.retry('sub-1')
  assert.equal(last().pending[0].status, 'sending')
  await settle()
  const posts = server.callsTo('POST', /\/submissions$/)
  assert.equal(posts.length, 2)
  assert.deepEqual(posts[1].body, posts[0].body)
  assert.equal(last().pending[0].status, 'sent')
  chat.dispose()
})

test('a dictated message is sent as transcribed, and a retry sends exactly the same body', async () => {
  const server = chatService().on('POST', /\/submissions$/, 'network-error')
  const { chat, last } = await live(server)
  assert.equal(chat.send('open the logs', [], null, true), null)
  await settle()
  assert.equal(last().pending[0].transcribed, true)

  server.on('POST', /\/submissions$/, { status: 201, body: { submissionId: 'sub-1', acceptedSeq: 4 } })
  chat.retry('sub-1')
  await settle()
  const posts = server.callsTo('POST', /\/submissions$/)
  assert.equal(posts.length, 2)
  assert.equal((posts[0].body as { transcribed?: boolean }).transcribed, true)
  assert.deepEqual(posts[1].body, posts[0].body)

  // The next, typed message carries no such field.
  chat.send('thanks')
  await settle()
  assert.equal('transcribed' in (server.callsTo('POST', /\/submissions$/)[2].body as object), false)
  chat.dispose()
})

test('a retry of a message that was already durable (202) leaves it to the transcript', async () => {
  const server = chatService().on('POST', /\/submissions$/, 'network-error')
  const { chat, last } = await live(server)
  chat.send('maybe sent')
  await settle()
  server.on('POST', /\/submissions$/, { status: 202, body: { submissionId: 'sub-1' } })
  chat.retry('sub-1')
  await settle()
  assert.deepEqual(last().pending, [])
  chat.dispose()
})

test('chat switched off while sending: the message says how to turn it on, and can be retried after', async () => {
  const server = chatService().on('POST', /\/submissions$/, { status: 409, body: { code: 'agent_unavailable' } })
  const { chat, last } = await live(server)
  chat.send('hi')
  await settle()
  assert.deepEqual(
    [last().pending[0].status, last().pending[0].problem, last().pending[0].canRetry],
    ['failed', 'Chat is off for this agent. Turn it on in the agent’s settings (Config → General → Chat). Then retry.', true])
  chat.dispose()
})

test('too long for the chat service: refused before any request, and a 413 is not offered a retry', async () => {
  const server = chatService().on('POST', /\/submissions$/, { status: 413, body: { code: 'payload_too_large' } })
  const { chat, last } = await live(server)
  // The fake session allows 64 bytes; 33 two-byte characters are 66.
  assert.equal(chat.send('é'.repeat(33)), 'This message is too long to send.')
  assert.equal(chat.send('   '), 'Type a message first.')
  assert.equal(server.callsTo('POST', /\/submissions$/).length, 0)
  assert.deepEqual(last().pending, [])

  chat.send('fits')
  await settle()
  assert.equal(last().pending[0].canRetry, false)
  chat.retry('sub-1')
  assert.equal(server.callsTo('POST', /\/submissions$/).length, 1)
  chat.discard('sub-1')
  assert.deepEqual(last().pending, [])
  chat.dispose()
})

test('nothing can be sent before the thread is open', async () => {
  const server = chatService().on('POST', /^\/v1\/conversations$/, () => new Promise<Reply>(() => {}))
  const { chat } = connect(server)
  chat.start()
  await settle()
  assert.equal(chat.canSend(), false)
  assert.equal(chat.send('early'), 'Not connected yet.')
  chat.dispose()
})

// ── stop ────────────────────────────────────────────────────────────────────

test('Stop cancels the current turn and shows stopping until the turn ends', async () => {
  const server = chatService().on('POST', /:cancel$/, { status: 200, body: { protocol: PROTOCOL, accepted: true } })
  const { chat, stream, last } = await live(server)
  stream().deliver(event(1, 'turn.started', 'S1'))

  await chat.stopTurn()
  const cancel = server.callsTo('POST', /:cancel$/)
  assert.equal(cancel[0].url, '/v1/conversations/C1:cancel')
  assert.deepEqual(cancel[0].body, { protocol: PROTOCOL, scope: 'current' })
  assert.equal(last().stopping, true)

  stream().deliver(event(2, 'control.ack', 'X', { target: 'cancel', accepted: true, hadRunningTask: true }))
  assert.equal(last().stopping, false)
  stream().deliver(event(3, 'turn.canceled', 'S1', { reason: 'user', mergedSubmissionIds: ['S1'] }))
  assert.equal(last().transcript.status.S1, 'canceled')
  chat.dispose()
})

test('Stop also clears when the turn ends before any acknowledgement', async () => {
  const server = chatService().on('POST', /:cancel$/, { status: 200, body: {} })
  const { chat, stream, last } = await live(server)
  stream().deliver(event(1, 'turn.started', 'S1'))
  await chat.stopTurn()
  stream().deliver(event(2, 'turn.final', 'S1', { text: 'done anyway', completion: 'completed' }))
  assert.equal(last().stopping, false)
  chat.dispose()
})

test('a Stop still waiting when the transcript is read again from the start does not outlive it', async () => {
  const server = chatService().on('POST', /:cancel$/, { status: 200, body: {} })
  const { chat, clock, stream, last } = await live(server)
  stream().deliver(event(1, 'turn.started', 'S1'))
  await chat.stopTurn()
  assert.equal(last().stopping, true)

  server.on('GET', /\/events/, call => (call.url.includes('afterSeq=1&')
    ? { status: 400, body: { code: 'invalid_cursor' } }
    : catchUp([])))
  stream().serverClose(1006)
  clock.advance(1000); await settle()
  assert.equal(last().transcript.lastSeq, 0)
  assert.equal(last().stopping, false)
  chat.dispose()
})

test('a conversation that is gone takes its accepted sends with it; a failed one stays to be retried', async () => {
  const server = chatService()
  let calls = 0
  server.on('POST', /\/submissions$/, () => (++calls === 1 ? { status: 201, body: { acceptedSeq: 7 } } : 'network-error'))
  const { chat, clock, stream, last } = await live(server)
  chat.send('accepted, not yet shown')
  chat.send('never confirmed')
  await settle()
  assert.deepEqual(last().pending.map(p => p.status), ['sent', 'failed'])

  server.on('GET', /\/v1\/conversations\/C1\/events/, { status: 404, body: { code: 'conversation_not_found' } })
  stream().serverClose(1006)
  clock.advance(1000); await settle()
  assert.equal(last().conversationId, null)
  assert.deepEqual(last().pending.map(p => p.text), ['never confirmed'])
  chat.dispose()
})

test('a Stop that is refused says why and can be pressed again', async () => {
  const server = chatService().on('POST', /:cancel$/, { status: 409, body: { code: 'agent_unavailable' } })
  const { chat, stream, last } = await live(server)
  stream().deliver(event(1, 'turn.started', 'S1'))
  await chat.stopTurn()
  assert.equal(last().stopping, false)
  assert.equal(last().notice, 'Chat is off for this agent. Turn it on in the agent’s settings (Config → General → Chat).')
  chat.dismissNotice()
  assert.equal(last().notice, null)
  chat.dispose()
})

// ── lifetime ────────────────────────────────────────────────────────────────

test('after dispose nothing changes: the stream is closed, timers are dead, late answers are ignored', async () => {
  const server = chatService()
  let release: (reply: Reply) => void = () => {}
  server.on('POST', /\/submissions$/, () => new Promise<Reply>(resolve => { release = resolve }))
  const { chat, clock, streams, stream, states } = await live(server)
  chat.send('bye')
  await settle()
  chat.dispose()
  assert.equal(stream().closed, true)

  const seen = states.length
  release({ status: 201, body: { acceptedSeq: 1 } })
  await settle()
  stream().deliver(event(1, 'submission.text', 'S', { text: 'late' }))
  stream().serverClose(1006)
  clock.advance(60_000)
  await settle()
  assert.equal(states.length, seen)
  assert.equal(streams.length, 1)
})

test('frames and closes from a stream that was replaced are ignored', async () => {
  const { chat, clock, streams, last } = await live()
  const first = streams[0]
  first.serverClose(1006)
  clock.advance(1000); await settle()
  assert.equal(streams.length, 2)

  // The old socket's late frames and close must not touch the new connection.
  first.deliver(event(9, 'submission.text', 'S9', { text: 'ghost' }))
  first.serverClose(4409)
  assert.equal(last().transcript.entries.length, 0)
  assert.equal(last().phase, 'connecting')
  chat.dispose()
})

test('navigation retains an unconfirmed send and retries only with its original id', async () => {
  let release!: (value: Reply) => void
  const server = chatService().on('POST', /\/submissions$/, () => new Promise<Reply>(resolve => { release = resolve }))
  const first = connect(server, { ids: ['original-id'] })
  first.chat.start()
  await settle()
  first.stream().hello()
  assert.equal(first.chat.send('do not lose this'), null)
  await settle()
  first.chat.dispose()
  const retained = first.chat.current
  release('network-error')
  await settle()
  const resumed = new ChatConnection('cto', {
    fetch: server.fetch,
    openStream: () => ({ send() {}, close() {} }),
    schedule: first.clock.schedule, random: () => 1, now: () => first.clock.now,
    wsBase: 'wss://example.invalid', clientInstanceId: 'browser-1', newId: () => 'WRONG-new-id',
  }, () => {}, retained)
  resumed.start()
  await settle()
  assert.equal(resumed.current.pending[0].text, 'do not lose this')
  assert.equal(resumed.current.pending[0].submissionId, 'original-id')
  assert.equal(resumed.current.pending[0].status, 'failed')
  assert.equal(server.callsTo('POST', /\/submissions$/).length, 1, 'returning never resends automatically')
  server.on('POST', /\/submissions$/, { status: 202 })
  resumed.retry('original-id')
  await settle()
  const calls = server.callsTo('POST', /\/submissions$/)
  assert.deepEqual(calls[1].body, calls[0].body)
  resumed.dispose()
})

// ── files ───────────────────────────────────────────────────────────────────

function picture(id: string, bytes: number[]): OutgoingFile {
  return { id, fileName: `${id}.png`, kind: 'image', contentType: 'image/png', bytes: new Uint8Array(bytes), previewUrl: null, attachmentId: null }
}

/** A chat service that takes files: each reservation gets the next id, `A1`, `A2`, … */
function fileService() {
  let next = 0
  return chatService()
    .on('POST', /\/attachments$/, () => {
      const id = `A${++next}`
      return { status: 201, body: { protocol: PROTOCOL, attachmentId: id, uploadUrl: `/v1/attachments/${id}/content`, uploadToken: `tok-${id}`, maxBytes: 8388608 } }
    })
    .on('PUT', /^\/v1\/attachments\/[^/]+\/content$/, call => ({ status: 201, body: { protocol: PROTOCOL, attachmentId: call.url.split('/')[3], state: 'sealed' } }))
    .on('POST', /\/submissions$/, { status: 201, body: { protocol: PROTOCOL, submissionId: 'sub-1', acceptedSeq: 1 } })
}

test('a message with pictures: each is reserved, sent up with its own token, then named by the message', async () => {
  const server = fileService()
  const c = await live(server)

  assert.equal(c.chat.send('look', [picture('one', [1, 2, 3]), picture('two', [4, 5])]), null)
  await settle()

  const reservations = server.callsTo('POST', /\/attachments$/)
  assert.deepEqual(reservations.map(r => r.body), [
    { protocol: PROTOCOL, kind: 'image', contentType: 'image/png', byteSize: 3, sha256: sha256Hex(new Uint8Array([1, 2, 3])), fileName: 'one.png' },
    { protocol: PROTOCOL, kind: 'image', contentType: 'image/png', byteSize: 2, sha256: sha256Hex(new Uint8Array([4, 5])), fileName: 'two.png' },
  ])

  const uploads = server.callsTo('PUT', /content$/)
  assert.deepEqual(uploads.map(u => [u.url, u.headers.authorization, u.headers['content-type']]), [
    ['/v1/attachments/A1/content', 'Bearer tok-A1', 'image/png'],
    ['/v1/attachments/A2/content', 'Bearer tok-A2', 'image/png'],
  ])
  assert.deepEqual(uploads[0].body, new Uint8Array([1, 2, 3]))

  const submission = server.callsTo('POST', /\/submissions$/)
  assert.equal(submission.length, 1)
  assert.deepEqual(submission[0].body, {
    protocol: PROTOCOL, type: 'create', submissionId: 'sub-1', idempotencyKey: 'sub-1', text: 'look',
    attachments: [{ attachmentId: 'A1', kind: 'image' }, { attachmentId: 'A2', kind: 'image' }],
  })
  assert.equal(c.last().pending[0].status, 'sent')
})

test('pictures alone are a message; more than four are not', async () => {
  const server = fileService()
  const c = await live(server)
  assert.equal(c.chat.send('', [picture('one', [1])]), null)
  await settle()
  assert.equal((server.callsTo('POST', /\/submissions$/)[0].body as { text: string }).text, '')

  const five = ['a', 'b', 'c', 'd', 'e'].map(id => picture(id, [1]))
  assert.match(c.chat.send('too many', five) ?? '', /at most 4/)
  assert.equal(c.chat.send('', []), 'Type a message first.')
})

test('a picture that did not go up fails the message; a retry sends only what is missing', async () => {
  let failSecond = true
  const server = fileService()
    .on('PUT', /A2\/content$/, () => (failSecond ? { status: 503 } : undefined as never))
  const c = await live(server)

  c.chat.send('look', [picture('one', [1]), picture('two', [2])])
  await settle()
  let pending = c.last().pending[0]
  assert.equal(pending.status, 'failed')
  assert.equal(pending.canRetry, true)
  assert.deepEqual(pending.files.map(f => f.attachmentId), ['A1', null])
  // The words were not sent without the picture.
  assert.equal(server.callsTo('POST', /\/submissions$/).length, 0)

  failSecond = false
  server.on('PUT', /A3\/content$/, { status: 201, body: { protocol: PROTOCOL, attachmentId: 'A3', state: 'sealed' } })
  c.chat.retry('sub-1')
  await settle()
  pending = c.last().pending[0]
  assert.equal(pending.status, 'sent')
  // One was reserved once, two twice: three reservations, and the first file went up only once.
  assert.equal(server.callsTo('POST', /\/attachments$/).length, 3)
  assert.equal(server.callsTo('PUT', /A1\/content$/).length, 1)
  assert.deepEqual((server.callsTo('POST', /\/submissions$/)[0].body as { attachments: unknown }).attachments,
    [{ attachmentId: 'A1', kind: 'image' }, { attachmentId: 'A3', kind: 'image' }])
})

test('a chat service without the file routes: the message fails, and the composer stops offering files', async () => {
  const server = chatService().on('POST', /\/attachments$/, { status: 404 })
  const c = await live(server)
  assert.equal(c.last().filesOff, false)
  c.chat.send('look', [picture('one', [1])])
  await settle()
  assert.equal(c.last().filesOff, true)
  assert.equal(c.last().pending[0].status, 'failed')
  assert.equal(c.last().pending[0].canRetry, false)
  assert.equal(server.callsTo('POST', /\/submissions$/).length, 0)
})

test('a message naming a picture the chat service no longer holds: nothing is sent, and a retry sends the picture up again', async () => {
  let refuse = true
  const server = fileService()
    .on('POST', /\/submissions$/, () => (refuse
      ? { status: 400, body: { protocol: PROTOCOL, code: 'attachment_not_found', message: 'x' } }
      : { status: 201, body: { protocol: PROTOCOL, submissionId: 'sub-1', acceptedSeq: 1 } }))
  const c = await live(server)

  c.chat.send('look', [picture('one', [1])])
  await settle()
  assert.equal(c.last().pending[0].status, 'failed')
  assert.equal(c.last().pending[0].canRetry, true)
  assert.deepEqual(c.last().pending[0].files.map(f => f.attachmentId), [null])

  refuse = false
  c.chat.retry('sub-1')
  await settle()
  assert.equal(c.last().pending[0].status, 'sent')
  assert.equal(server.callsTo('PUT', /content$/).length, 2)
  assert.deepEqual((server.callsTo('POST', /\/submissions$/)[1].body as { attachments: unknown }).attachments, [{ attachmentId: 'A2', kind: 'image' }])
})

test('a reservation that points the upload at another host is not followed', async () => {
  const server = chatService()
    .on('POST', /\/attachments$/, { status: 201, body: { protocol: PROTOCOL, attachmentId: 'A1', uploadUrl: 'https://elsewhere.example/v1/attachments/A1/content', uploadToken: 'tok' } })
  const c = await live(server)
  c.chat.send('look', [picture('one', [1])])
  await settle()
  assert.equal(c.last().pending[0].status, 'failed')
  assert.equal(server.calls.some(call => call.method === 'PUT'), false)
})

test('a reply is sent naming the event it answers, and shown with what it quotes until the thread has it', async () => {
  const server = chatService().on('POST', /\/submissions$/, { status: 201, body: { protocol: PROTOCOL, submissionId: 'sub-1', acceptedSeq: 9 } })
  const c = await live(server)
  c.chat.send('yes, do that', [], { key: '01JEVENT', who: 'agent', text: 'Want a PR?' })
  await settle()
  assert.equal((server.callsTo('POST', /\/submissions$/)[0].body as { replyToEventId: string }).replyToEventId, '01JEVENT')
  assert.deepEqual(c.last().pending[0].replyTo, { key: '01JEVENT', who: 'agent', text: 'Want a PR?' })

  c.chat.send('plain')
  await settle()
  assert.equal('replyToEventId' in (server.callsTo('POST', /\/submissions$/)[1].body as object), false)
})

test('a reply to a message the conversation no longer holds fails for good: sending it again cannot help', async () => {
  const server = chatService().on('POST', /\/submissions$/, { status: 400, body: { protocol: PROTOCOL, code: 'reply_target_not_found', message: 'x' } })
  const c = await live(server)
  c.chat.send('yes', [], { key: '01JGONE', who: 'agent', text: 'old' })
  await settle()
  assert.equal(c.last().pending[0].status, 'failed')
  assert.equal(c.last().pending[0].canRetry, false)
})

test('a file that is not a picture is reserved and named as a file', async () => {
  const server = fileService()
  const c = await live(server)
  const notes: OutgoingFile = {
    id: 'n', fileName: 'notes.pdf', kind: 'file', contentType: 'application/pdf', bytes: new Uint8Array([1, 2]), previewUrl: null, attachmentId: null,
  }
  c.chat.send('read this', [notes])
  await settle()
  assert.equal((server.callsTo('POST', /\/attachments$/)[0].body as { kind: string }).kind, 'file')
  assert.deepEqual((server.callsTo('POST', /\/submissions$/)[0].body as { attachments: unknown }).attachments, [{ attachmentId: 'A1', kind: 'file' }])
})

// ── what is drawn while a send is unanswered ────────────────────────────────

test('a message the stream delivered before its send was answered is drawn once, not twice', async () => {
  // The chat service holds the answer until the test lets it go.
  let release: (reply: Reply) => void = () => {}
  const server = chatService().on('POST', /\/submissions$/, () => new Promise<Reply>(resolve => { release = resolve }))
  const c = await live(server)

  c.chat.send('hello')
  await settle()
  assert.equal(pendingToShow(c.last().transcript, c.last().pending).length, 1)

  // The message arrives on the stream while its send is still unanswered.
  c.stream().deliver(event(1, 'submission.text', 'server-id', { text: 'hello' }))
  assert.equal(c.last().pending.length, 1)
  assert.equal(c.last().transcript.entries.length, 1)
  assert.deepEqual(pendingToShow(c.last().transcript, c.last().pending), [])

  // The answer settles it: the send is gone and the thread's own row stands.
  release({ status: 201, body: { protocol: PROTOCOL, submissionId: 'sub-1', acceptedSeq: 1 } })
  await settle()
  assert.deepEqual(c.last().pending, [])
})

test('only a send still waiting for its answer is left out, and one message hides one send', () => {
  const send = (over: Partial<PendingSend>): PendingSend => ({
    submissionId: 'p', text: 'again', files: [], status: 'sending', acceptedSeq: null, problem: null, canRetry: false,
    sentAfterSeq: 4, ...over,
  })
  const transcriptWith = (...texts: Array<[number, string]>) => ({
    ...emptyTranscriptForTest(),
    entries: texts.map(([seq, text]) => ({ type: 'you' as const, key: `e${seq}`, seq, at: null, submissionId: `s${seq}`, text, attachments: [] })),
  })

  // The same words from before this send are another message: the send is still drawn.
  assert.equal(pendingToShow(transcriptWith([3, 'again']), [send({})]).length, 1)
  assert.equal(pendingToShow(transcriptWith([5, 'again']), [send({})]).length, 0)
  // Two identical sends, one arrival: one is still drawn.
  assert.equal(pendingToShow(transcriptWith([5, 'again']), [send({ submissionId: 'a' }), send({ submissionId: 'b' })]).length, 1)
  assert.equal(pendingToShow(transcriptWith([5, 'again'], [6, 'again']), [send({ submissionId: 'a' }), send({ submissionId: 'b' })]).length, 0)
  // A failed send is always drawn: it is the only place its Retry lives.
  assert.equal(pendingToShow(transcriptWith([5, 'again']), [send({ status: 'failed' })]).length, 1)
  assert.equal(pendingToShow(transcriptWith([5, 'other words']), [send({})]).length, 1)
})

test('a Reply refusal keeps the message and removes only the quotation on explicit recovery', async () => {
  const server = chatService().on('POST', /\/submissions$/, { status: 409,
    body: { protocol: PROTOCOL, code: 'reply_unavailable', message: 'x' } })
  const c = await live(server)
  c.chat.send('my unsent words', [], { key: '01JEVENT', who: 'agent', text: 'An earlier answer' })
  await settle()
  const pending = c.last().pending[0]
  assert.equal(pending.status, 'failed')
  assert.equal(pending.text, 'my unsent words')
  assert.equal(pending.canRetry, false)
  assert.equal(pending.canRemoveReply, true)
  assert.doesNotMatch(pending.problem!, /settings|chat is off/i)
  c.chat.removeReply(pending.submissionId)
  assert.equal(c.last().pending[0].text, 'my unsent words')
  assert.equal(c.last().pending[0].replyTo, null)
  assert.equal(c.last().pending[0].canRetry, true)
  assert.equal(server.callsTo('POST', /\/submissions$/).length, 1)
  server.on('POST', /\/submissions$/, { status: 201, body: { protocol: PROTOCOL, acceptedSeq: 1 } })
  c.chat.retry(pending.submissionId)
  await settle()
  const retried = server.callsTo('POST', /\/submissions$/)[1].body as { text: string; replyToEventId?: string; submissionId: string }
  assert.equal(retried.text, 'my unsent words')
  assert.equal(retried.replyToEventId, undefined)
  assert.equal(retried.submissionId, pending.submissionId)
})

// ── rooms (#877) ────────────────────────────────────────────────────────────

const by = (kind: 'user' | 'agent', id: string) => ({ kind, id, name: id })
const inRoom = (seq: number, actor: ReturnType<typeof by>, kind: string, submissionId = '', payload: Record<string, unknown> = {}) =>
  ({ ...event(seq, kind, submissionId, payload), actor })

/** A page live in room C1, which the list last saw holding `history`. */
async function liveInRoom(server: FakeServer, history: unknown[] = []) {
  const c = connect(server, { room: { conversationId: 'C1', nextSeq: history.length + 1 } })
  c.chat.start()
  await settle()
  c.stream().hello()
  return c
}

test('a room is read from its end by its own id and is never opened by an agent’s name', async () => {
  const history = [inRoom(1, by('user', 'u_1'), 'submission.text', 'M1', { text: 'hi' }), inRoom(2, by('user', 'owner'), 'submission.text', 'M2', { text: 'yo' })]
  const server = chatService(history)
  const c = await liveInRoom(server, history)
  assert.deepEqual(server.calls.map(call => `${call.method} ${call.url}`), [
    'GET /v1/session',
    'GET /v1/conversations/C1/events?beforeSeq=3&limit=100',
    'GET /v1/conversations/C1/events?afterSeq=2&limit=1000',
  ])
  assert.equal(c.last().phase, 'live')
  assert.deepEqual(c.last().transcript.entries.map(e => e.from?.id), ['u_1', 'owner'])
  c.chat.dispose()
})

test('4403 in a room stops for good: no retry is waiting and nothing more is asked', async () => {
  const server = chatService()
  const c = await liveInRoom(server)
  const asked = server.calls.length
  c.stream().serverClose(4403)
  await settle()
  c.clock.advance(10 * 60_000)
  await settle()
  assert.deepEqual([c.last().phase, c.last().stopReason], ['stopped', 'forbidden'])
  assert.equal(c.last().problem, 'You are no longer in this room, or it was closed.')
  assert.deepEqual([c.clock.pending(), c.streams.length, server.calls.length], [[], 1, asked])
})

test('a room found gone on a reconnect or a send is stopped, not opened again as a thread', async () => {
  const gone = { status: 404, body: { protocol: PROTOCOL, code: 'conversation_not_found' } }
  const reconnecting = chatService()
  const a = await liveInRoom(reconnecting)
  reconnecting.on('GET', /\/events/, gone)
  a.stream().serverClose(1006)
  a.clock.advance(60_000)
  await settle()
  assert.deepEqual([a.last().phase, a.last().stopReason, a.last().conversationId], ['stopped', 'forbidden', 'C1'])
  assert.equal(reconnecting.callsTo('POST', /conversations$/).length, 0)

  const sending = chatService().on('POST', /\/submissions$/, gone)
  const b = await liveInRoom(sending)
  b.chat.send('anyone?')
  await settle()
  assert.deepEqual([b.last().phase, b.last().stopReason], ['stopped', 'forbidden'])
  assert.equal(b.last().pending[0].text, 'anyone?')
})

test('Stop in a room names one agent’s turn, and only that turn’s end or answer settles it', async () => {
  const server = chatService().on('POST', /:cancel$/, { status: 200, body: { protocol: PROTOCOL } })
  const c = await liveInRoom(server)
  c.stream().deliver(inRoom(1, by('agent', 'agent1'), 'turn.started', 'S1'))
  c.stream().deliver(inRoom(2, by('agent', 'agent2'), 'turn.started', 'S2'))
  await c.chat.stopRoomTurn({ agent: 'agent1', submissionId: 'S1' })
  await c.chat.stopRoomTurn({ agent: 'agent2', submissionId: 'S2' })
  // Pressed twice, sent once.
  await c.chat.stopRoomTurn({ agent: 'agent2', submissionId: 'S2' })
  assert.deepEqual(server.callsTo('POST', /:cancel$/).map(call => call.body), [
    { protocol: PROTOCOL, scope: 'current', agent: 'agent1', targetSubmissionId: 'S1' },
    { protocol: PROTOCOL, scope: 'current', agent: 'agent2', targetSubmissionId: 'S2' },
  ])
  assert.deepEqual(c.last().stoppingTurns, ['S1', 'S2'])

  c.stream().deliver(inRoom(3, by('agent', 'agent2'), 'turn.canceled', 'S2', { reason: 'user' }))
  assert.deepEqual(c.last().stoppingTurns, ['S1'])
  c.stream().deliver(inRoom(4, by('agent', 'agent1'), 'control.ack', 'X', { target: 'cancel', accepted: true, hadRunningTask: false }))
  assert.deepEqual(c.last().stoppingTurns, [])
  assert.deepEqual(c.clock.pending(), [])
  assert.equal(c.last().notice, null)
})

test('a Stop the chat service took and did nothing with is given up in words, and can be pressed again', async () => {
  const server = chatService().on('POST', /:cancel$/, { status: 200, body: { protocol: PROTOCOL } })
  const c = await liveInRoom(server)
  c.stream().deliver(inRoom(1, by('agent', 'agent1'), 'turn.started', 'S1'))
  await c.chat.stopRoomTurn({ agent: 'agent1', submissionId: 'S1' })
  c.clock.advance(STOP_WAIT_MS)
  assert.deepEqual(c.last().stoppingTurns, [])
  assert.match(c.last().notice!, /^agent1 has not stopped yet\./)

  server.on('POST', /:cancel$/, 'network-error')
  await c.chat.stopRoomTurn({ agent: 'agent1', submissionId: 'S1' })
  assert.deepEqual([c.last().stoppingTurns, c.last().notice], [[], 'Stop was not sent: the chat service did not answer.'])
  assert.equal(server.callsTo('POST', /:cancel$/).length, 2)
})

test('in a room only the person’s own message hides their send, not the same words from someone else', () => {
  const send: PendingSend = { submissionId: 'p', text: 'ok', files: [], status: 'sending', acceptedSeq: null, problem: null, canRetry: false, sentAfterSeq: 4 }
  const said = (id: string) => ({
    ...emptyTranscriptForTest(),
    entries: [{ type: 'you' as const, key: 'e5', seq: 5, at: null, submissionId: 'M', text: 'ok', attachments: [], from: by('user', id) }],
  })
  assert.equal(pendingToShow(said('u_1'), [send], 'owner').length, 1)
  assert.equal(pendingToShow(said('owner'), [send], 'owner').length, 0)
})

// ── reactions (#878) ────────────────────────────────────────────────────────

const ME = { kind: 'user', id: 'owner', name: 'Owner' }
const ALPHA = { kind: 'agent', id: 'alpha', name: 'alpha' }
const reacted = (seq: number, targetEventId: string, action: 'add' | 'remove', actor = ME, emoji = '👍') =>
  event(seq, 'reaction.updated', '', { targetEventId, emoji, action, actor })
/** A history page as a chat service with reactions answers it. */
const withReactions = (history: unknown[], url: string, asOfSeq: number, reactions: Record<string, unknown> = {}) => {
  const answer = eventsAnswer(history, url)
  return { ...answer, body: { ...answer.body, reactions, reactionsAsOfSeq: asOfSeq } }
}
const chipsOn = (state: ChatState, eventId: string) =>
  reactionsOn(state.reactions, eventId).map(r => `${r.emoji} ${r.actors.map(a => a.id).join(' ')}`.trim())

test('reactions: a page brings them, the stream changes them, and neither starts a turn or adds a line', async () => {
  const history = [event(1, 'submission.text', 'S1', { text: 'hello' }), event(2, 'turn.final', 'S1', { text: 'hi', completion: 'completed' })]
  const server = chatService(history).on('GET', /\/events\?/, call =>
    withReactions(history, call.url, 2, { e2: [{ emoji: '👍', actors: [ME] }] }))
  const { chat, stream, last } = connect(server)
  chat.start()
  await settle()
  stream().hello()
  assert.equal(last().canReact, true)
  assert.deepEqual(chipsOn(last(), 'e2'), ['👍 owner'])

  const { entries } = last().transcript
  stream().deliver(reacted(3, 'e2', 'add', ALPHA))
  assert.deepEqual(chipsOn(last(), 'e2'), ['👍 owner alpha'])
  assert.equal(last().transcript.lastSeq, 3)
  assert.deepEqual(last().transcript.entries, entries)
  chat.dispose()
})

test('reactions: the last one taken off by someone else while this page was offline is gone after it reconnects, and an older page cannot restore it', async () => {
  const history: unknown[] = longHistory()
  let on: Record<string, unknown> = { e60: [{ emoji: '👍', actors: [ALPHA] }], e200: [{ emoji: '👍', actors: [ALPHA] }] }
  const server = chatService(history).on('GET', /\/events\?/, call => withReactions(history, call.url, history.length, on))
  const { chat, clock, stream, last } = connect(server)
  chat.start()
  await settle()
  stream().hello()
  assert.deepEqual(chipsOn(last(), 'e200'), ['👍 alpha'])

  // An older page is asked for, and its answer, read now, will come only after the reconnect.
  let release = () => {}
  const held = new Promise<void>(resolve => { release = resolve })
  const stale = withReactions(history, '/events?beforeSeq=151&limit=100', 250, on)
  server.on('GET', /beforeSeq=151/, async () => { await held; return stale })
  const older = chat.loadOlder()

  stream().serverClose(1006)
  assert.equal(last().phase, 'waiting')
  history.push(reacted(251, 'e200', 'remove', ALPHA), reacted(252, 'e60', 'remove', ALPHA))
  on = {}
  clock.advance(60_000)
  await settle()
  stream().hello()
  assert.equal(last().transcript.lastSeq, 252)
  assert.deepEqual(chipsOn(last(), 'e200'), [])

  // The older page still has the reaction taken off at 252: the page stood at 250.
  release()
  await older
  assert.equal(last().transcript.firstSeq, 51)
  assert.deepEqual(chipsOn(last(), 'e60'), [])
  // Nor does a late copy of the event that put it on.
  stream().deliver(reacted(249, 'e200', 'add', ALPHA))
  assert.deepEqual(chipsOn(last(), 'e200'), [])
  chat.dispose()
})

test('reactions: a message read again without any loses what this page still showed on it', async () => {
  const history: unknown[] = longHistory()
  let on: Record<string, unknown> = { e40: [{ emoji: '👍', actors: [ALPHA] }] }
  let asOf = 250
  const server = chatService(history).on('GET', /\/events\?/, call => withReactions(history, call.url, asOf, on))
  const { chat, stream, last } = connect(server)
  chat.start()
  await settle()
  stream().hello()
  await chat.jumpTo(40)
  assert.deepEqual(chipsOn(last(), 'e40'), ['👍 alpha'])
  chat.leaveJump()

  // The page came back with `reactions: {}`: that is an answer about every message on it.
  on = {}
  asOf = 260
  await chat.jumpTo(40)
  assert.deepEqual(chipsOn(last(), 'e40'), [])
  chat.dispose()
})

test('reactions: putting one on and taking it off, from the answer or the stream, whichever is first', async () => {
  const history = [event(1, 'submission.text', 'S1', { text: 'hello' })]
  const server = chatService(history)
    .on('GET', /\/events\?/, call => withReactions(history, call.url, 1))
    .on('PUT', /\/events\/e1\/reactions$/, { status: 200, body: { protocol: PROTOCOL, eventId: 'e1', reactions: [{ emoji: '👍', actors: [ME] }], reactionsAsOfSeq: 2 } })
    .on('DELETE', /\/events\/e1\/reactions\?emoji=/, { status: 200, body: { protocol: PROTOCOL, eventId: 'e1', reactions: [], reactionsAsOfSeq: 3 } })
  const { chat, stream, last } = connect(server)
  chat.start()
  await settle()
  stream().hello()

  await chat.react('e1', '👍', true)
  assert.deepEqual(server.callsTo('PUT', /reactions/)[0].body, { protocol: PROTOCOL, emoji: '👍' })
  assert.deepEqual(chipsOn(last(), 'e1'), ['👍 owner'])
  stream().deliver(reacted(2, 'e1', 'add'))
  assert.deepEqual(chipsOn(last(), 'e1'), ['👍 owner'])

  const gone = chat.react('e1', '👍', false)
  stream().deliver(reacted(3, 'e1', 'remove'))
  assert.deepEqual(chipsOn(last(), 'e1'), [])
  await gone
  assert.equal(server.callsTo('DELETE', /reactions/)[0].url, '/v1/conversations/C1/events/e1/reactions?emoji=%F0%9F%91%8D')
  assert.deepEqual(chipsOn(last(), 'e1'), [])
  assert.equal(last().notice, null)
  chat.dispose()
})

test('reactions: a refusal changes nothing and is said; a chat service without them offers none', async () => {
  const server = chatService([event(1, 'submission.text', 'S1', { text: 'hello' })])
    .on('PUT', /\/reactions$/, { status: 422, body: { protocol: PROTOCOL, code: 'reaction_limit', message: '' } })
  const { chat, stream, last } = connect(server)
  chat.start()
  await settle()
  stream().hello()
  assert.equal(last().canReact, false)

  await chat.react('e1', '👍', true)
  assert.match(last().notice!, /as many different reactions/)
  assert.deepEqual(chipsOn(last(), 'e1'), [])
  chat.dispose()
})

// ── deleting a message (#986) ───────────────────────────────────────────────

const deletion = (seq: number, eventId: string) =>
  event(seq, 'event.deleted', '', { conversationId: 'C1', eventId, seq: Number(eventId.slice(1)) })
const said = (state: ChatState) => state.transcript.entries.flatMap(e => (e.type === 'you' || e.type === 'agent' ? e.text : []))
const exchange = () => [
  event(1, 'submission.text', 'S1', { text: 'hello' }), event(2, 'turn.final', 'S1', { text: 'hi', completion: 'completed' }),
  event(3, 'submission.text', 'S2', { text: 'why?', replyToEventId: 'e2' }),
]

test('deleting: the message goes once the chat service has deleted it, whichever of its answer and the stream is first', async () => {
  const server = chatService(exchange()).on('DELETE', /\/events\/[^/]+$/, { status: 204 })
  const { chat, stream, last } = await live(server)
  assert.deepEqual(said(last()), ['hello', 'hi', 'why?'])

  const asked = chat.deleteMessage('e2')
  assert.deepEqual(said(last()), ['hello', 'hi', 'why?'])
  await asked
  assert.deepEqual(server.callsTo('DELETE', /./).map(c => c.url), ['/v1/conversations/C1/events/e2'])
  assert.deepEqual([said(last()), last().notice], [['hello', 'why?'], null])
  stream().deliver(deletion(4, 'e2'))
  assert.deepEqual([said(last()), last().transcript.lastSeq], [['hello', 'why?'], 4])

  // Someone else's deletion arrives by the stream alone.
  stream().deliver(deletion(5, 'e1'))
  assert.deepEqual(said(last()), ['why?'])
  assert.deepEqual([...last().deleted], ['e2', 'e1'])
  chat.dispose()
})

test('deleting: one that is gone already goes; any other refusal leaves the message and says why', async () => {
  const server = chatService(exchange())
  const { chat, last } = await live(server)
  for (const [reply, words] of [
    [{ status: 403, body: { protocol: PROTOCOL, code: 'unauthorized' } }, /only your own/],
    [{ status: 404, body: { protocol: PROTOCOL, code: 'conversation_not_found' } }, /conversation_not_found/],
    // A chat service from before the route.
    [{ status: 404 }, /HTTP 404/],
    ['network-error', /did not answer/],
  ] as const) {
    server.on('DELETE', /\/events\//, reply)
    await chat.deleteMessage('e1')
    assert.match(last().notice!, words)
    assert.deepEqual(said(last()), ['hello', 'hi', 'why?'])
  }
  server.on('DELETE', /\/events\//, { status: 404, body: { protocol: PROTOCOL, code: 'event_not_found' } })
  await chat.deleteMessage('e1')
  assert.deepEqual([said(last()), last().notice], [['hi', 'why?'], null])

  chat.dispose()
  const asked = server.calls.length
  await chat.deleteMessage('e2')
  assert.equal(server.calls.length, asked)
})

test('deleting: a message deleted while this page was away is gone after it reconnects, and what quotes it shows no words of it', async () => {
  const history: unknown[] = exchange()
  const server = chatService(history).on('POST', /\/submissions$/, 'network-error')
  const { chat, clock, stream, last } = await live(server)
  chat.send('and?', [], { key: 'e2', who: 'agent', text: 'hi' })
  await settle()
  stream().serverClose(1006)

  // As the chat service leaves it: the end of the turn under a new id, and the news after everything.
  history[1] = { ...event(2, 'turn.final', 'S1', { text: '', completion: 'idle', reactionOnly: true }), eventId: 'eNew' }
  history.push(deletion(4, 'e2'))
  clock.advance(60_000)
  await settle()
  stream().hello()
  assert.deepEqual(said(last()), ['hello', 'why?'])
  assert.deepEqual(last().pending[0].replyTo, { key: 'e2', who: 'agent', text: '', deleted: true })
  assert.equal(last().pending[0].text, 'and?')
  chat.dispose()
})

test('deleting: a page read before a message was deleted and answered after it does not bring the message back', async () => {
  const history = longHistory()
  const server = chatService(history)
  const { chat, stream, last } = await live(server)
  let release = () => {}
  const hold = (match: RegExp) => {
    const held = new Promise<void>(resolve => { release = resolve })
    server.on('GET', match, async call => { await held; return eventsAnswer(history, call.url) })
  }
  const keys = (state: ChatState) => new Set((state.jump?.transcript ?? state.transcript).entries.map(e => e.key))

  // The page above.
  hold(/beforeSeq=151/)
  const older = chat.loadOlder()
  stream().deliver(deletion(251, 'e60'))
  release()
  await older
  assert.deepEqual([keys(last()).has('e59'), keys(last()).has('e60')], [true, false])

  // The window around a message a link names, deleted meanwhile, is not opened for it.
  hold(/aroundEventId=e20/)
  const linked = chat.openMessage('e20')
  stream().deliver(deletion(252, 'e20'))
  release()
  assert.equal(await linked, false)
  assert.equal(last().notice, 'Message not found in this thread.')
  assert.equal(last().jump, null)
  chat.dispose()
})

test('deleting: a stretch jumped to loses the message too, and neither page beside it can bring one back', async () => {
  const history = Array.from({ length: 400 }, (_, i) => event(i + 1, 'submission.text', `S${i + 1}`, { text: `m${i + 1}` }))
  const server = chatService(history)
  const { chat, stream, last } = await live(server)
  await chat.jumpTo(100)
  const keys = () => new Set(last().jump!.transcript.entries.map(e => e.key))
  assert.ok(keys().has('e100'))
  stream().deliver(deletion(401, 'e100'))
  assert.deepEqual([keys().has('e99'), keys().has('e100')], [true, false])

  let release = () => {}
  const held = new Promise<void>(resolve => { release = resolve })
  server.on('GET', /afterSeq=149|beforeSeq=50/, async call => { await held; return eventsAnswer(history, call.url) })
  const pages = [chat.loadNewer(), chat.loadOlder()]
  stream().deliver(deletion(402, 'e200'))
  stream().deliver(deletion(403, 'e30'))
  release()
  await Promise.all(pages)
  assert.deepEqual([keys().has('e199'), keys().has('e200')], [true, false])
  assert.deepEqual([keys().has('e29'), keys().has('e30')], [true, false])

  // Nor does a search whose answer was read before it.
  server.on('GET', /\/search\?/, { status: 200, body: { protocol: PROTOCOL, hasMore: false, matches: [
    { seq: 201, eventId: 'e201', kind: 'submission.text', snippet: 'm201' }, { seq: 200, eventId: 'e200', kind: 'submission.text', snippet: 'm200' },
  ] } })
  assert.deepEqual((await chat.search('m20'))?.matches.map(m => m.eventId), ['e201'])
  chat.dispose()
})
