import { test } from 'node:test'
import assert from 'node:assert/strict'
import {
  buildWebInviteUrl, describeBrowser, deviceTitle, extractSignInCode, isWrite, readDevices,
  parseTelegramUserId, readSession, readUsers, signInCodeProblem, signInProblem, userChanges, userWriteProblem,
} from './session.ts'

test('a signed-in answer is read with its fields', () => {
  assert.deepEqual(
    readSession(200, { authRequired: true, signedIn: true, kind: 'browser', userId: 'owner', displayName: 'Owner', role: 'owner', allowedAgents: null, deviceId: 'd1', avatarVersion: '0123456789ab' }),
    { status: 'signed-in', kind: 'browser', userId: 'owner', displayName: 'Owner', role: 'owner', allowedAgents: null, deviceId: 'd1', authRequired: true, avatarVersion: '0123456789ab' })

  // Rolling upgrade: missing role is accepted as owner ONLY for userId === "owner".
  assert.deepEqual(
    readSession(200, { authRequired: true, signedIn: true, kind: 'browser', userId: 'owner', displayName: 'Owner', deviceId: 'd1' }),
    { status: 'signed-in', kind: 'browser', userId: 'owner', displayName: 'Owner', role: 'owner', allowedAgents: null, deviceId: 'd1', authRequired: true, avatarVersion: null })

  // Member session reads role and allowedAgents array.
  assert.deepEqual(
    readSession(200, { authRequired: true, signedIn: true, kind: 'browser', userId: 'u_m1', displayName: 'Member One', role: 'member', allowedAgents: ['agent1'], deviceId: 'd2' }),
    { status: 'signed-in', kind: 'browser', userId: 'u_m1', displayName: 'Member One', role: 'member', allowedAgents: ['agent1'], deviceId: 'd2', authRequired: true, avatarVersion: null })
})

test('a 401 is signed out, whatever the body says', () => {
  assert.deepEqual(readSession(401, { error: 'Unauthorized', authRequired: true }), { status: 'signed-out' })
  assert.deepEqual(readSession(401, null), { status: 'signed-out' })
  assert.deepEqual(readSession(401, { signedIn: true }), { status: 'signed-out' })
})

test('an orchestrator that gates nothing is open, not signed out', () => {
  assert.deepEqual(readSession(200, { authRequired: false, signedIn: false }), { status: 'open' })
})

test('an orchestrator from before sign-in is open: it has no such route', () => {
  assert.deepEqual(readSession(404, 'Not Found'), { status: 'open' })
})

test('an answer that cannot be read is never taken for signed in or signed out', () => {
  assert.deepEqual(readSession(502, '<html>Bad gateway</html>'), { status: 'unreachable', httpStatus: 502 })
  assert.deepEqual(readSession(503, { error: 'sign_in_unavailable' }), { status: 'unreachable', httpStatus: 503 })
  assert.deepEqual(readSession(302, null), { status: 'unreachable', httpStatus: 302 })
})

test('a 200 that does not say signed in is signed out unless it says nothing is gated', () => {
  assert.deepEqual(readSession(200, {}), { status: 'signed-out' })
  assert.deepEqual(readSession(200, 'not an object'), { status: 'signed-out' })
  assert.deepEqual(readSession(200, { signedIn: 'yes', authRequired: true }), { status: 'signed-out' })
})

test('signed-in non-owner missing role or member missing allowedAgents fails closed', () => {
  assert.deepEqual(readSession(200, { signedIn: true }), { status: 'signed-out' })
  assert.deepEqual(readSession(200, { signedIn: true, userId: 'u_m1' }), { status: 'signed-out' })
  // authRequired === false never overrides a signed-in non-owner missing a role.
  assert.deepEqual(readSession(200, { signedIn: true, authRequired: false, userId: 'u_m1' }), { status: 'signed-out' })
  assert.deepEqual(readSession(200, { signedIn: true, userId: 'u_m1', role: 'member' }), { status: 'signed-out' })
  assert.deepEqual(readSession(200, { signedIn: true, userId: 'u_m1', role: 'member', allowedAgents: null }), { status: 'signed-out' })
  assert.deepEqual(readSession(200, { signedIn: true, userId: 'u_m1', role: 'admin' }), { status: 'signed-out' })
})

test('buildWebInviteUrl and readUsers handle invite links and user summaries', () => {
  assert.equal(buildWebInviteUrl('https://fleet.example/', 'AbCdEfGhIjKlMnOpQr'), 'https://fleet.example/#signin=AbCdEfGhIjKlMnOpQr')
  const rows = readUsers({
    users: [
      { userId: 'owner', displayName: 'Owner', role: 'owner', createdAt: '2026-01-01T00:00:00Z', revokedAt: null, allowedAgents: null, activeDeviceCount: 2 },
      { userId: 'u_m1', displayName: 'Member One', role: 'member', createdAt: '2026-01-02T00:00:00Z', revokedAt: null, allowedAgents: ['agent1'], activeDeviceCount: 1, avatarVersion: '0123456789ab' },
      { userId: 'bad', role: 'unknown' },
    ],
  })
  assert.equal(rows.length, 2)
  assert.equal(rows[0].allowedAgents, null)
  assert.deepEqual(rows[1].allowedAgents, ['agent1'])
  assert.deepEqual(rows.map(row => row.avatarVersion), [null, '0123456789ab'])
  // An orchestrator from before #891 says nothing of notes or Telegram.
  assert.deepEqual(rows.map(row => [row.notes, row.telegramUserId]), [['', null], ['', null]])
  const [linked] = readUsers({ users: [{ userId: 'owner', role: 'owner', notes: 'Short answers', telegramUserId: 4242 }] })
  assert.deepEqual([linked.notes, linked.telegramUserId], ['Short answers', 4242])
})

test('a Telegram user ID is a positive whole number, or left blank', () => {
  assert.equal(parseTelegramUserId(' 4242 '), 4242)
  assert.equal(parseTelegramUserId('  '), null)
  for (const typed of ['@someone', '0', '-1001', '1.5', '4e3', '0x10', '99999999999999999999'])
    assert.equal(parseTelegramUserId(typed), undefined, typed)
})

test('an edit sends only what it changed, so an old page restores nothing', () => {
  const [member, owner] = readUsers({ users: [
    { userId: 'u_1', displayName: 'Member One', role: 'member', allowedAgents: ['agent1', 'agent2'], telegramUserId: 4242 },
    { userId: 'owner', displayName: 'Owner', role: 'owner', allowedAgents: null },
  ] })
  const same = { displayName: 'Member One', notes: '', telegramUserId: 4242, allowedAgents: ['agent2', 'agent1'] }
  assert.deepEqual(userChanges(member, same), {})
  assert.deepEqual(userChanges(member, { ...same, notes: 'New here.' }), { notes: 'New here.' })
  assert.deepEqual(userChanges(member, { ...same, telegramUserId: null }), { telegramUserId: null })
  assert.deepEqual(userChanges(member, { ...same, allowedAgents: ['agent1', 'agent3'] }), { agents: ['agent1', 'agent3'] })
  assert.deepEqual(userChanges(member, { ...same, allowedAgents: [] }), { agents: [] })
  assert.deepEqual(userChanges(owner, { displayName: 'Sample Owner', notes: '', telegramUserId: null, allowedAgents: [] }),
    { displayName: 'Sample Owner' })
})

test('a refused change of a person says what to fix, or the status when it is not known', async () => {
  const say = (status: number, body: string) => userWriteProblem(new Response(body, { status }), 'Could not update member')
  assert.match(await say(409, '{"error":"telegram_user_already_linked"}'), /already linked to someone else/)
  assert.match(await say(400, '{"error":"invalid_telegram_user_id"}'), /positive whole number/)
  assert.equal(await say(409, '{"error":"user_revoked"}'), 'Could not update member (HTTP 409).')
  assert.equal(await say(502, '<html>'), 'Could not update member (HTTP 502).')
  assert.equal(await say(500, 'null'), 'Could not update member (HTTP 500).')
})

test('every sign-in refusal has its own words', () => {
  const statuses = [401, 409, 429, 503, 500]
  const messages = statuses.map(signInProblem)
  assert.equal(new Set(messages).size, statuses.length)
  assert.ok(messages.every(m => m.length > 0))
})

test('extractSignInCode only matches valid one-time #signin fragments', () => {
  const valid = 'AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_-abcdE'
  assert.equal(extractSignInCode(`#signin=${valid}`), valid)
  assert.equal(extractSignInCode(''), null)
  assert.equal(extractSignInCode('#'), null)
  assert.equal(extractSignInCode('#agents'), null)
  assert.equal(extractSignInCode('#chat/agent1'), null)
  assert.equal(extractSignInCode('#signin='), null)
  assert.equal(extractSignInCode('#signin=too-short'), null)
  assert.equal(extractSignInCode(`#signin=${valid}&extra=1`), null)
  assert.equal(extractSignInCode(`#signin=${valid}!`), null)
})

test('signInCodeProblem directs recipients to ask the owner and never mentions ORCHESTRATOR_AUTH_TOKEN', () => {
  const expired = signInCodeProblem(401)
  assert.notEqual(expired, signInProblem(401))
  assert.match(expired, /expired|already used/i)
  assert.match(expired, /owner|fresh invite|QR/i)
  assert.doesNotMatch(expired, /ORCHESTRATOR_AUTH_TOKEN/i)
  assert.equal(signInCodeProblem(429), signInProblem(429))
  assert.equal(signInCodeProblem(503), signInProblem(503))
})

test('a browser is named from its user agent', () => {
  assert.equal(describeBrowser(
    'Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36'),
    'Chrome on macOS')
  assert.equal(describeBrowser(
    'Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Safari/605.1.15'),
    'Safari on macOS')
  assert.equal(describeBrowser(
    'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36 Edg/130.0.0.0'),
    'Edge on Windows')
  assert.equal(describeBrowser('Mozilla/5.0 (X11; Linux x86_64; rv:131.0) Gecko/20100101 Firefox/131.0'), 'Firefox on Linux')
  assert.equal(describeBrowser(
    'Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Mobile/15E148 Safari/604.1'),
    'Safari on iOS')
  assert.equal(describeBrowser(''), 'Browser')
  assert.equal(describeBrowser('curl/8.0'), 'Browser')
})

test('only a request that changes something is a write', () => {
  for (const method of [undefined, 'GET', 'get', 'HEAD', 'OPTIONS']) assert.equal(isWrite(method), false)
  for (const method of ['POST', 'post', 'PUT', 'PATCH', 'DELETE']) assert.equal(isWrite(method), true)
})

test('devices are listed with this browser first, then active ones newest first, then revoked', () => {
  const rows = readDevices({
    devices: [
      { deviceId: 'old-phone', kind: 'app', name: 'Old phone', registeredAt: '2026-01-01T00:00:00+00:00', revokedAt: '2026-02-01T00:00:00+00:00' },
      { deviceId: 'tablet', kind: 'app', name: 'Tablet', registeredAt: '2026-03-01T00:00:00+00:00', lastSeenAt: '2026-03-02T00:00:00+00:00' },
      { deviceId: 'this', kind: 'browser', name: 'Chrome on macOS', registeredAt: '2026-02-01T00:00:00+00:00', current: true },
      { deviceId: 'phone', kind: 'app', name: '', registeredAt: '2026-04-01T00:00:00+00:00' },
    ],
  })
  assert.deepEqual(rows.map(r => r.deviceId), ['this', 'phone', 'tablet', 'old-phone'])
  assert.equal(rows[2].lastSeenAt, '2026-03-02T00:00:00+00:00')
  assert.equal(rows[1].lastSeenAt, null)
  assert.equal(rows[3].revokedAt, '2026-02-01T00:00:00+00:00')
})

test('an entry that cannot be addressed is dropped, and a body that is not a list reads as empty', () => {
  assert.deepEqual(readDevices({ devices: [null, 'x', { name: 'no id' }, { deviceId: 'd1' }] }).map(r => r.deviceId), ['d1'])
  assert.deepEqual(readDevices({ devices: 'nope' }), [])
  assert.deepEqual(readDevices(null), [])
})

test('an unknown kind is shown as an app, and a nameless device still has a title', () => {
  const [row] = readDevices({ devices: [{ deviceId: 'd1', kind: 'toaster' }] })
  assert.equal(row.kind, 'app')
  assert.equal(deviceTitle(row), 'App')
  assert.equal(deviceTitle({ name: '', kind: 'browser' }), 'Browser')
  assert.equal(deviceTitle({ name: 'Pocket phone', kind: 'app' }), 'Pocket phone')
})
