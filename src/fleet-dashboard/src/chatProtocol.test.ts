import { test } from 'node:test'
import assert from 'node:assert/strict'
import {
  CLIENT_INSTANCE_KEY, DEFAULT_LIMITS, NO_SPEECH, PONG_FRAME, PROTOCOL, THREAD_REF,
  cancelBody, closeAction, errorCode, eventsUrl, failureAction, isValidIdentifier, loadClientInstanceId,
  newIdentifier, openBody, parseFrame, pickAgent, readAcceptedSeq, readCatchUp, readChatAgents, readLimits, readOpen, readSpeech,
  reactionBody, reactionProblem, reactionsPath, readReactionAnswer,
  deletedIn, deletionProblem, messagePath, readEvent, forwardBody, forwardProblem, forwardsPath, readForwarded,
  reconnectDelayMs, sendProblem, shouldSendOnKey, sizeNote, streamUrl, submitBody, utf8Bytes, wsBaseFor,
  attachmentContentPath, attachmentViewer, isImageAttachment, readAttachments, readReservation, readThreads, uploadProblem,
} from './chatProtocol.ts'
import type { AttachmentRef } from './chatProtocol'

// ── identifiers ─────────────────────────────────────────────────────────────

test('identifiers: letters, digits, _ and -, 1 to 128 characters, and nothing else', () => {
  assert.equal(isValidIdentifier('a'), true)
  assert.equal(isValidIdentifier('A-z_09'), true)
  assert.equal(isValidIdentifier('x'.repeat(128)), true)
  assert.equal(isValidIdentifier('x'.repeat(129)), false)
  assert.equal(isValidIdentifier(''), false)
  assert.equal(isValidIdentifier('has space'), false)
  assert.equal(isValidIdentifier('ünï'), false)
  assert.equal(isValidIdentifier('a:b'), false)
  assert.equal(isValidIdentifier(null), false)
  assert.equal(isValidIdentifier(42), false)
})

test('a new identifier is 32 hex characters from 16 random bytes, and valid on the wire', () => {
  const id = newIdentifier(bytes => bytes.map((_, i) => i * 17))
  assert.equal(id, '00112233445566778899aabbccddeeff')
  const random = newIdentifier()
  assert.match(random, /^[0-9a-f]{32}$/)
  assert.equal(isValidIdentifier(random), true)
  assert.notEqual(newIdentifier(), random)
})

function memoryStorage(initial: Record<string, string> = {}) {
  const values = new Map(Object.entries(initial))
  return {
    values,
    getItem: (key: string) => values.get(key) ?? null,
    setItem: (key: string, value: string) => { values.set(key, value) },
  }
}

test('the client instance id is made once and then kept', () => {
  const storage = memoryStorage()
  const first = loadClientInstanceId(storage, () => 'made-once')
  assert.equal(first, 'made-once')
  assert.equal(storage.values.get(CLIENT_INSTANCE_KEY), 'made-once')
  assert.equal(loadClientInstanceId(storage, () => 'made-twice'), 'made-once')
})

test('a stored client instance id that is not a valid identifier is replaced', () => {
  const storage = memoryStorage({ [CLIENT_INSTANCE_KEY]: 'not valid!' })
  assert.equal(loadClientInstanceId(storage, () => 'fresh'), 'fresh')
  assert.equal(storage.values.get(CLIENT_INSTANCE_KEY), 'fresh')
})

test('storage that is missing or refuses still gives an id, never an error', () => {
  assert.equal(loadClientInstanceId(null, () => 'page-only'), 'page-only')
  const refusing = {
    getItem: () => { throw new Error('blocked') },
    setItem: () => { throw new Error('blocked') },
  }
  assert.equal(loadClientInstanceId(refusing, () => 'page-only'), 'page-only')
})

test('message size is counted in UTF-8 bytes, as the chat service counts it', () => {
  assert.equal(utf8Bytes('abc'), 3)
  assert.equal(utf8Bytes('é'), 2)
  assert.equal(utf8Bytes('😀'), 4)
  assert.equal(utf8Bytes(''), 0)
})

// ── requests ────────────────────────────────────────────────────────────────

test('opening a thread names the agent, the shared "main" thread and this browser', () => {
  assert.deepEqual(openBody('cto-agent', 'browser-1'),
    { protocol: 'fleet.conversation.v1', externalRef: 'main', agent: 'cto-agent', clientInstanceId: 'browser-1' })
  assert.equal(THREAD_REF, 'main')
  assert.equal(PROTOCOL, 'fleet.conversation.v1')
})

test('a message is a create whose idempotency key is its submission id, with the text exactly as typed', () => {
  assert.deepEqual(submitBody('s1', '  hello\nworld  '),
    { protocol: PROTOCOL, type: 'create', submissionId: 's1', idempotencyKey: 's1', text: '  hello\nworld  ' })
})

test('stop cancels the current turn only', () => {
  assert.deepEqual(cancelBody(), { protocol: PROTOCOL, scope: 'current' })
})

test('urls encode the conversation id and carry no credential', () => {
  assert.equal(eventsUrl('c/1', 5, 200), '/v1/conversations/c%2F1/events?afterSeq=5&limit=200')
  const url = streamUrl('wss://fleet.example', 'C1', 'browser-1', 12)
  assert.equal(url, 'wss://fleet.example/v1/conversations/C1/stream?clientInstanceId=browser-1&afterSeq=12')
  assert.doesNotMatch(url, /token|session|auth/i)
})

test('the stream uses wss on an https page and ws on an http one, on the same host', () => {
  assert.equal(wsBaseFor({ protocol: 'https:', host: 'fleet.example' }), 'wss://fleet.example')
  assert.equal(wsBaseFor({ protocol: 'http:', host: '192.0.2.1:8080' }), 'ws://192.0.2.1:8080')
})

// ── answers ─────────────────────────────────────────────────────────────────

test('the agent list: available, names, and the display name falling back to the name', () => {
  assert.deepEqual(readChatAgents(200, {
    available: true,
    agents: [
      { agentName: 'cto', displayName: 'CTO', avatarVersion: '0123456789ab' },
      { agentName: 'dev', displayName: '', avatarVersion: null },
      { displayName: 'no name' },
      'junk',
    ],
  }), {
    status: 'ok', available: true,
    agents: [{ agentName: 'cto', displayName: 'CTO', avatarVersion: '0123456789ab' }, { agentName: 'dev', displayName: 'dev' }],
  })
})

test('chat not set up: available false, and an orchestrator without the route', () => {
  assert.deepEqual(readChatAgents(200, { available: false, agents: [] }), { status: 'ok', available: false, agents: [] })
  assert.deepEqual(readChatAgents(404, null), { status: 'ok', available: false, agents: [] })
})

test('an agent list that cannot be read is an error, not "no chat"', () => {
  assert.deepEqual(readChatAgents(502, null), { status: 'error', httpStatus: 502 })
  assert.deepEqual(readChatAgents(200, 'html'), { status: 'error', httpStatus: 200 })
})

test('limits: what the session says, each falling back on its own, catch-up pages capped at 1000', () => {
  assert.deepEqual(readLimits({ limits: { inboundTextBytes: 1000, catchUpLimitMax: 500 } }),
    { inboundTextBytes: 1000, catchUpLimitMax: 500 })
  assert.deepEqual(readLimits({ limits: { inboundTextBytes: 0, catchUpLimitMax: 5000 } }),
    { inboundTextBytes: DEFAULT_LIMITS.inboundTextBytes, catchUpLimitMax: 1000 })
  assert.deepEqual(readLimits(null), DEFAULT_LIMITS)
  assert.deepEqual(DEFAULT_LIMITS, { inboundTextBytes: 32768, catchUpLimitMax: 1000 })
})

test('speech: on only where the session says true, off for an older chat service that does not say', () => {
  assert.deepEqual(readSpeech({ speech: { stt: true, tts: false } }), { stt: true, tts: false })
  assert.deepEqual(readSpeech({ speech: { stt: 'yes', tts: 1 } }), NO_SPEECH)
  assert.deepEqual(readSpeech({ limits: {} }), NO_SPEECH)
  assert.deepEqual(readSpeech(null), NO_SPEECH)
  assert.deepEqual(NO_SPEECH, { stt: false, tts: false })
})

test('open answer: the conversation id or nothing', () => {
  assert.equal(readOpen({ conversationId: 'C1', nextSeq: 4 }), 'C1')
  assert.equal(readOpen({ conversationId: '' }), null)
  assert.equal(readOpen({}), null)
})

test('catch-up page: events in order, the gap, hasMore; events that cannot be placed are dropped', () => {
  const page = readCatchUp({
    gap: { fromSeq: 1, toSeq: 9, retainedFloorSeq: 10 },
    events: [
      { eventId: 'e10', seq: 10, kind: 'submission.text', emittedAt: '2026-01-01T12:00:02+00:00', identity: { submissionId: 'S1' }, payload: { text: 'hi' } },
      { eventId: 'e11', seq: 11, kind: 'turn.started', emittedAt: 'not a time', identity: {} },
      { eventId: 'bad', seq: null, kind: 'conversation.replay_gap' },
      { seq: 12, kind: 'turn.final' },
    ],
    nextAfterSeq: 11,
    hasMore: true,
  })
  assert.deepEqual(page, {
    gap: { fromSeq: 1, toSeq: 9 },
    events: [
      { eventId: 'e10', seq: 10, kind: 'submission.text', emittedAt: Date.UTC(2026, 0, 1, 12, 0, 2), identity: { submissionId: 'S1' }, payload: { text: 'hi' } },
      { eventId: 'e11', seq: 11, kind: 'turn.started', emittedAt: null, identity: { submissionId: '' }, payload: {} },
    ],
    hasMore: true,
    nextAfterSeq: 11,
    hasOlder: null,
    hasNewer: null,
    reactions: new Map(),
    reactionsAsOfSeq: null,
  })
  assert.equal(readCatchUp({ events: [], hasMore: false })?.gap, null)
  assert.equal(readCatchUp({ hasMore: false }), null)
  assert.equal(readCatchUp('nope'), null)
})

test('reactions: a page says what is on its messages and at which seq, even when nothing is', () => {
  const actor = { kind: 'user', id: 'owner', name: 'Owner' }
  const page = readCatchUp({
    events: [], reactionsAsOfSeq: 12,
    reactions: { e1: [{ emoji: '👍', actors: [actor, { kind: 'agent', id: 'alpha' }, { kind: 'robot', id: 'x' }] }, { emoji: '🎉', actors: [] }], e2: 'nope' },
  })
  assert.equal(page?.reactionsAsOfSeq, 12)
  assert.deepEqual(page?.reactions, new Map([
    ['e1', [{ emoji: '👍', actors: [actor, { kind: 'agent', id: 'alpha', name: 'alpha' }] }]], ['e2', []],
  ]))
  assert.deepEqual([readCatchUp({ events: [], reactions: {}, reactionsAsOfSeq: 0 })?.reactionsAsOfSeq, readCatchUp({ events: [] })?.reactionsAsOfSeq], [0, null])

  assert.deepEqual(readReactionAnswer({ eventId: 'e1', reactions: [], reactionsAsOfSeq: 9 }), { reactions: [], asOfSeq: 9 })
  assert.equal(readReactionAnswer({ reactions: [] }), null)
  assert.equal(readReactionAnswer(null), null)
})

test('reactions: where one message’s are written, and a refusal in words', () => {
  assert.equal(reactionsPath('C 1', 'e1'), '/v1/conversations/C%201/events/e1/reactions')
  assert.deepEqual(reactionBody('👍'), { protocol: PROTOCOL, emoji: '👍' })
  assert.match(reactionProblem({ httpStatus: 422, code: 'reaction_limit' }), /as many different reactions/)
  assert.match(reactionProblem({ httpStatus: 404, code: 'reaction_target_not_found' }), /no longer in the conversation/)
  assert.match(reactionProblem({ httpStatus: 0, code: '' }), /did not answer/)
  assert.match(reactionProblem({ httpStatus: 409, code: 'conversation_closed' }), /\(conversation_closed\)/)
})

test('deleting a message (#986): its path, the events that name one, and each refusal in words', () => {
  assert.equal(messagePath('C 1', 'e/1'), '/v1/conversations/C%201/events/e%2F1')
  const read = (kind: string, payload: unknown) => readEvent({ eventId: 'e9', seq: 9, kind, payload })!
  assert.deepEqual(deletedIn([
    read('event.deleted', { conversationId: 'C1', eventId: 'e3', seq: 3 }), read('event.deleted', { eventId: 7 }), read('event.deleted', null),
    read('turn.final', { eventId: 'e4' }),
  ]), ['e3'])
  assert.match(deletionProblem({ httpStatus: 0, code: '' }), /did not answer/)
  assert.match(deletionProblem({ httpStatus: 403, code: 'unauthorized' }), /only your own messages/)
  assert.match(deletionProblem({ httpStatus: 429, code: 'rate_limited' }), /too many requests/)
  assert.match(deletionProblem({ httpStatus: 401, code: '' }), /signed out/)
  assert.match(deletionProblem({ httpStatus: 404, code: '' }), /\(HTTP 404\)/)
})

test('accepted seq: a positive whole number or nothing', () => {
  assert.equal(readAcceptedSeq({ submissionId: 's', acceptedSeq: 7 }), 7)
  assert.equal(readAcceptedSeq({ acceptedSeq: 0 }), null)
  assert.equal(readAcceptedSeq({ acceptedSeq: '7' }), null)
  assert.equal(readAcceptedSeq(null), null)
})

test('stream frames: hello, ping, events, and anything else ignored', () => {
  assert.deepEqual(parseFrame('{"protocol":"fleet.conversation.v1","kind":"hello","conversationId":"C1","nextSeq":3}'), { type: 'hello' })
  assert.deepEqual(parseFrame('{"kind":"ping"}'), { type: 'ping' })
  assert.deepEqual(parseFrame(JSON.stringify({ eventId: 'e1', seq: 1, kind: 'turn.started', identity: { submissionId: 'S' }, payload: {} })),
    { type: 'event', event: { eventId: 'e1', seq: 1, kind: 'turn.started', emittedAt: null, identity: { submissionId: 'S' }, payload: {} } })
  assert.deepEqual(parseFrame('not json'), { type: 'other' })
  assert.deepEqual(parseFrame('{"kind":"turn.final"}'), { type: 'other' })
  assert.deepEqual(parseFrame(new ArrayBuffer(4)), { type: 'other' })
  assert.equal(PONG_FRAME, '{"kind":"pong"}')
})

test('error code: the code of an error body, else empty', () => {
  assert.equal(errorCode({ protocol: PROTOCOL, code: 'agent_unavailable', message: 'x' }), 'agent_unavailable')
  assert.equal(errorCode(null), '')
  assert.equal(errorCode({ code: 4 }), '')
})

// ── refusals ────────────────────────────────────────────────────────────────

test('what a refusal means while opening or reading the conversation', () => {
  const r = (httpStatus: number, code = '') => ({ httpStatus, code })
  // Nothing reachable, busy, or broken: try again.
  assert.equal(failureAction('session', r(0)), 'retry')
  assert.equal(failureAction('session', r(502)), 'retry')
  assert.equal(failureAction('open', r(503, 'internal')), 'retry')
  assert.equal(failureAction('catch-up', r(429, 'rate_limited')), 'retry')
  // Sign-in, wherever it happens.
  assert.equal(failureAction('session', r(401, 'unauthorized')), 'signed-out')
  assert.equal(failureAction('catch-up', r(401)), 'signed-out')
  // Chat off for the agent.
  assert.equal(failureAction('open', r(409, 'agent_unavailable')), 'agent-unavailable')
  // No conversation routes at all.
  assert.equal(failureAction('open', r(404)), 'not-set-up')
  assert.equal(failureAction('session', r(404)), 'not-set-up')
  // The conversation or the cursor, only while reading.
  assert.equal(failureAction('catch-up', r(404, 'conversation_not_found')), 'reopen')
  assert.equal(failureAction('catch-up', r(400, 'invalid_cursor')), 'reset-cursor')
  // Anything else asking again cannot change.
  assert.equal(failureAction('open', r(400, 'unsupported_protocol')), 'refused')
})

test('why a message did not go out, and whether a retry can help', () => {
  const p = (httpStatus: number, code = '') => sendProblem({ httpStatus, code })
  assert.deepEqual(p(0), {
    message: 'Not confirmed: the chat service did not answer. Retrying is safe — it cannot start a second turn.',
    canRetry: true,
  })
  assert.deepEqual(p(503, 'internal'), {
    message: 'Not confirmed: the chat service is not available just now. Retrying is safe — it cannot start a second turn.',
    canRetry: true,
  })
  assert.deepEqual(p(429, 'rate_limited'), { message: 'Not sent: too many requests just now. Retry in a moment.', canRetry: true })
  assert.equal(p(401).canRetry, true)
  assert.match(p(401).message, /signed out/)
  assert.deepEqual(p(409, 'agent_unavailable'), {
    message: 'Chat is off for this agent. Turn it on in the agent’s settings (Config → General → Chat). Then retry.',
    canRetry: true,
  })
  assert.equal(p(413, 'payload_too_large').canRetry, false)
  assert.equal(p(409, 'idempotency_conflict').canRetry, false)
  assert.equal(p(404, 'conversation_not_found').canRetry, true)
  assert.deepEqual(p(400, 'unsupported_kind'), { message: 'The chat service refused this message (unsupported_kind).', canRetry: false })
})

// ── the stream ──────────────────────────────────────────────────────────────

test('a closed stream: superseded and forbidden stay closed, a rate limit waits as told, anything else reconnects', () => {
  assert.deepEqual(closeAction(4409, 'superseded'), { type: 'superseded' })
  assert.deepEqual(closeAction(4403, ''), { type: 'forbidden' })
  assert.deepEqual(closeAction(4429, '7'), { type: 'wait', seconds: 7 })
  assert.deepEqual(closeAction(4429, 'soon'), { type: 'wait', seconds: 30 })
  assert.deepEqual(closeAction(4429, '0'), { type: 'wait', seconds: 1 })
  assert.deepEqual(closeAction(4429, '9999'), { type: 'wait', seconds: 300 })
  for (const code of [1000, 1001, 1006, 4401, 4408, 4413, 4500, 4503, 4999]) {
    assert.deepEqual(closeAction(code, ''), { type: 'reconnect' }, String(code))
  }
})

test('reconnect backoff doubles from about 1 s to a 30 s ceiling, never below half of it', () => {
  assert.equal(reconnectDelayMs(0, 0), 500)
  assert.equal(reconnectDelayMs(0, 1), 1000)
  assert.equal(reconnectDelayMs(1, 1), 2000)
  assert.equal(reconnectDelayMs(4, 1), 16000)
  assert.equal(reconnectDelayMs(5, 1), 30000)
  assert.equal(reconnectDelayMs(50, 1), 30000)
  assert.equal(reconnectDelayMs(50, 0), 15000)
  assert.equal(reconnectDelayMs(-3, 2), 1000)
})

// ── the view ────────────────────────────────────────────────────────────────

test('which agent opens: the linked one, else the open one, else the last used, else the only one', () => {
  const names = ['cto', 'dev']
  assert.equal(pickAgent(names, 'dev', 'cto', 'cto'), 'dev')
  assert.equal(pickAgent(names, '', 'cto', 'dev'), 'cto')
  assert.equal(pickAgent(names, '', '', 'dev'), 'dev')
  assert.equal(pickAgent(names, '', '', ''), '')
  assert.equal(pickAgent(['solo'], '', '', ''), 'solo')
})

test('an agent no longer in the list is never opened', () => {
  assert.equal(pickAgent(['cto', 'dev'], 'gone', 'also-gone', 'old'), '')
  assert.equal(pickAgent(['solo'], 'gone', '', 'old'), 'solo')
  assert.equal(pickAgent([], 'cto', 'cto', 'cto'), '')
})

test('size note: nothing until 80% of the limit, a count after, an error past it', () => {
  assert.equal(sizeNote(0, 32768), null)
  assert.equal(sizeNote(26214, 32768), null)
  assert.deepEqual(sizeNote(26215, 32768), { text: '26,215 of 32,768 bytes', tooLong: false })
  assert.deepEqual(sizeNote(32768, 32768), { text: '32,768 of 32,768 bytes', tooLong: false })
  assert.deepEqual(sizeNote(32769, 32768), { text: 'This message is too long to send (32,769 of 32,768 bytes).', tooLong: true })
})

test('Enter sends; Shift+Enter and the Enter that ends an IME composition do not', () => {
  assert.equal(shouldSendOnKey({ key: 'Enter', shiftKey: false, isComposing: false }), true)
  assert.equal(shouldSendOnKey({ key: 'Enter', shiftKey: true, isComposing: false }), false)
  assert.equal(shouldSendOnKey({ key: 'Enter', shiftKey: false, isComposing: true }), false)
  assert.equal(shouldSendOnKey({ key: 'a', shiftKey: false, isComposing: false }), false)
})

test('the thread list: this page’s thread per agent, other references left out', () => {
  const threads = readThreads({
    conversations: [
      { conversationId: 'c1', agent: 'builder', externalRef: 'main', nextSeq: 41, retainedFloorSeq: 12, lastActivityAt: '2026-11-12T10:00:00+00:00' },
      { conversationId: 'c2', agent: 'builder', externalRef: 'other-client', nextSeq: 99, lastActivityAt: '2026-11-13T10:00:00+00:00' },
      { conversationId: 'c3', agent: 'writer', externalRef: 'main', nextSeq: 1 },
      { conversationId: '', agent: 'broken', externalRef: 'main', nextSeq: 4 },
    ],
  })
  assert.deepEqual(threads, {
    builder: { conversationId: 'c1', agent: 'builder', nextSeq: 41, lastActivityAt: Date.UTC(2026, 10, 12, 10) },
    writer: { conversationId: 'c3', agent: 'writer', nextSeq: 1, lastActivityAt: null },
  })
  assert.equal(readThreads({ nope: true }), null)
  assert.equal(readThreads(null), null)
})

test('a message without files keeps the body it always had; one with files names them by id', () => {
  assert.deepEqual(submitBody('S1', 'hello'), {
    protocol: PROTOCOL, type: 'create', submissionId: 'S1', idempotencyKey: 'S1', text: 'hello',
  })
  assert.equal('attachments' in submitBody('S1', 'hello', []), false)
  const file: AttachmentRef = { attachmentId: 'A1', kind: 'image', contentType: 'image/png', byteSize: 3, fileName: 'a.png' }
  assert.deepEqual(submitBody('S1', '', [file]).attachments, [{ attachmentId: 'A1', kind: 'image' }])
})

test('only dictated words say so: `transcribed` is sent when true and left out otherwise', () => {
  assert.equal(submitBody('S1', 'hello', [], null, true).transcribed, true)
  assert.equal('transcribed' in submitBody('S1', 'hello', [], null, false), false)
  assert.equal('transcribed' in submitBody('S1', 'hello'), false)
})

test('files in a transcript entry: read by id, shown as a picture by what the server recorded', () => {
  const read = readAttachments({
    attachments: [
      { attachmentId: '01JA', kind: 'image', contentType: 'image/jpeg', byteSize: 2481216, fileName: 'photo.jpg' },
      { attachmentId: '01JB', kind: 'document', contentType: 'application/pdf' },
      { attachmentId: 'has space', kind: 'image' },
      'nope',
    ],
  })
  assert.deepEqual(read, [
    { attachmentId: '01JA', kind: 'image', contentType: 'image/jpeg', byteSize: 2481216, fileName: 'photo.jpg' },
    { attachmentId: '01JB', kind: 'document', contentType: 'application/pdf', byteSize: null, fileName: '' },
  ])
  assert.deepEqual(readAttachments({}), [])
  assert.equal(isImageAttachment(read[0]), true)
  assert.equal(isImageAttachment(read[1]), false)
  // A name that ends in .png does not make a file a picture.
  assert.equal(isImageAttachment({ kind: 'document', contentType: 'text/html' }), false)
  assert.equal(attachmentContentPath('01JA'), '/v1/attachments/01JA/content')
})

test('a file is shown by the type the server sniffed: picture, video, audio, or a card that saves it', () => {
  const viewer = (kind: string, contentType: string) => attachmentViewer({ kind, contentType })
  assert.equal(viewer('image', 'image/png'), 'image')
  assert.equal(viewer('other', 'image/webp'), 'image')
  assert.equal(viewer('video', 'video/mp4'), 'video')
  assert.equal(viewer('other', 'video/webm'), 'video')
  for (const type of ['audio/mpeg', 'audio/ogg', 'audio/wav', 'audio/mp4']) assert.equal(viewer('audio', type), 'audio')
  assert.equal(viewer('document', 'application/pdf'), 'file')
  assert.equal(viewer('other', 'application/octet-stream'), 'file')
  // A video type a browser is not promised to play, or a name that says video, is still a file.
  assert.equal(viewer('video', 'video/x-matroska'), 'file')
  assert.equal(viewer('video', ''), 'file')
})

test('a reservation is used only when its upload URL is this origin’s own attachment route', () => {
  const ok = { attachmentId: '01JA', uploadUrl: '/v1/attachments/01JA/content', uploadToken: 'tok' }
  assert.deepEqual(readReservation(ok), ok)
  assert.equal(readReservation({ ...ok, uploadUrl: 'https://elsewhere.example/v1/attachments/01JA/content' }), null)
  assert.equal(readReservation({ ...ok, uploadUrl: '//elsewhere.example/x' }), null)
  assert.equal(readReservation({ ...ok, uploadUrl: '/v1/attachments/../session' }), null)
  assert.equal(readReservation({ ...ok, uploadToken: '' }), null)
  assert.equal(readReservation({ ...ok, attachmentId: 'a b' }), null)
  assert.equal(readReservation(null), null)
})

test('why a file did not go up, and whether trying again could help', () => {
  // No such route: the deployment has files switched off.
  assert.deepEqual(
    [uploadProblem({ httpStatus: 404, code: '' }).unsupported, uploadProblem({ httpStatus: 400, code: 'unsupported_attachments' }).unsupported],
    [true, true])
  assert.equal(uploadProblem({ httpStatus: 404, code: 'conversation_not_found' }).unsupported, false)
  // An upload window that ran out is a reason to send the file up again.
  assert.equal(uploadProblem({ httpStatus: 404, code: 'attachment_not_found' }).canRetry, true)
  // The seal refused the bytes: the same bytes will be refused again.
  assert.equal(uploadProblem({ httpStatus: 422, code: 'attachment_not_found' }).canRetry, false)
  assert.equal(uploadProblem({ httpStatus: 0, code: '' }).canRetry, true)
  assert.equal(uploadProblem({ httpStatus: 503, code: '' }).canRetry, true)
  assert.equal(uploadProblem({ httpStatus: 413, code: 'payload_too_large' }).canRetry, false)
  assert.equal(uploadProblem({ httpStatus: 415, code: 'unsupported_media_type' }).canRetry, false)
  assert.equal(uploadProblem({ httpStatus: 409, code: 'attachment_limit' }).canRetry, false)
})

test('a reply names what it answers; a message that answers nothing has no such key', () => {
  assert.equal(submitBody('S1', 'yes', [], '01JEVENT').replyToEventId, '01JEVENT')
  assert.equal('replyToEventId' in submitBody('S1', 'yes'), false)
  assert.equal('replyToEventId' in submitBody('S1', 'yes', [], null), false)
  const refused = sendProblem({ httpStatus: 400, code: 'reply_target_not_found' })
  assert.equal(refused.canRetry, false)
  assert.match(refused.message, /no longer in the conversation/)
})

test('forwarding (#996): what is asked for, and how the note and the words come apart again', () => {
  assert.equal(forwardsPath('R1'), '/v1/conversations/R1/forwards')
  assert.deepEqual(forwardBody('S1', 'C1', 'E1', ' look\n'),
    { protocol: PROTOCOL, submissionId: 'S1', sourceConversationId: 'C1', sourceEventId: 'E1', note: 'look' })
  assert.equal('note' in forwardBody('S1', 'C1', 'E1', ' \n'), false)

  const read = (text: string, forwarded: unknown) => readForwarded({ text, forwarded })
  const from = { fromKind: 'agent', fromName: 'agent1' }
  assert.deepEqual(read('words', from), { ...from, note: '', words: 'words' })
  assert.deepEqual(read('look\n\nwords\n\nmore', { ...from, note: 'look' }), { ...from, note: 'look', words: 'words\n\nmore' })
  // Files only: the note is all of it, or there is nothing.
  assert.deepEqual(read('look', { ...from, note: 'look' }), { ...from, note: 'look', words: '' })
  assert.deepEqual(read('', { fromKind: 'user', fromName: 'Ann' }), { fromKind: 'user', fromName: 'Ann', note: '', words: '' })
  // What cannot be told apart is shown whole, and a kind this page does not know is never Markdown.
  assert.deepEqual(read('words', { fromKind: 'bot', fromName: 'x', note: 'look' }), { fromKind: 'user', fromName: 'x', note: '', words: 'words' })
  for (const none of [undefined, null, 'x', {}]) assert.equal(read('words', none), null)
})

test('why a message was not forwarded: each answer of the chat service, and of one too old to forward', () => {
  const said = (httpStatus: number, code = '') => forwardProblem({ httpStatus, code })
  assert.match(said(404, 'event_not_found'), /can no longer be forwarded/)
  assert.match(said(404, 'conversation_not_found'), /no longer write to this chat/)
  assert.match(said(404), /Upgrade it first/)
  assert.match(said(409, 'agent_unavailable'), /Chat is off/)
  assert.match(said(409, 'attachment_limit'), /too many files/)
  assert.match(said(410, 'attachment_gone'), /no longer available/)
  assert.match(said(413, 'payload_too_large'), /too long/)
  assert.match(said(507, 'internal'), /no room/)
  assert.match(said(0), /cannot be sent twice/)
  assert.match(said(503, 'internal'), /cannot be sent twice/)
  assert.match(said(401, 'unauthorized'), /signed out/)
  assert.match(said(429), /Too many requests/)
  assert.match(said(409, 'idempotency_conflict'), /idempotency_conflict/)
})

test('Reply is available only for an explicitly capable runtime', () => {
  for (const value of [undefined, false, 'true', true]) {
    const answer = readChatAgents(200, { available: true, agents: [{ agentName: 'agent1', replySupported: value }] })
    assert.equal(answer.status, 'ok')
    if (answer.status === 'ok') assert.equal(answer.agents[0].replySupported === true, value === true)
  }
})
