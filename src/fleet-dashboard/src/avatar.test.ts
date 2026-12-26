import { test } from 'node:test'
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import {
  AVATAR_COLORS, OWN_AVATAR_PATH, avatarColor, avatarPath, avatarSrc, initialsOf, removeAvatar, roomAvatarSrc, uploadAvatar,
} from './avatar.ts'
import type { JpegEncoder } from './chatFiles'

test('initials are the first letters of the first and last word', () => {
  assert.deepEqual(['Member One', 'agent1', 'code-review-agent', 'jo van der berg', 'élan', '李 雷', '😀 party', '  ', '', '--'].map(initialsOf),
    ['MO', 'A', 'CA', 'JB', 'É', '李雷', '😀P', '?', '?', '?'])
})

test('a colour is the same every time, is one the page has, and tells a person from an agent of the same name', () => {
  const names = Array.from({ length: 200 }, (_, i) => `agent${i}`)
  const colors = names.map(id => avatarColor({ kind: 'agent', id }))
  assert.deepEqual(colors, names.map(id => avatarColor({ kind: 'agent', id })))
  assert.deepEqual([...new Set(colors)].sort(), Array.from({ length: AVATAR_COLORS }, (_, i) => i))
  assert.notEqual(avatarColor({ kind: 'user', id: 'owner' }), avatarColor({ kind: 'agent', id: 'owner' }))

  const styles = ['tokens', 'base'].map(name => readFileSync(new URL(`./styles/${name}.css`, import.meta.url), 'utf8'))
  for (let i = 0; i < AVATAR_COLORS; i++) {
    assert.match(styles[0], new RegExp(`--avatar-${i}: #`))
    assert.ok(styles[1].includes(`.avatar-${i} { background: var(--avatar-${i}); }`), `${i}`)
  }
})

test('white initials can be read on every colour', () => {
  const tokens = readFileSync(new URL('./styles/tokens.css', import.meta.url), 'utf8')
  for (const [, name, hex] of tokens.matchAll(/--(avatar-\d): #([0-9a-f]{6});/g)) {
    const [r, g, b] = [0, 2, 4].map(at => parseInt(hex.slice(at, at + 2), 16) / 255).map(c => (c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4))
    const contrast = 1.05 / (0.2126 * r + 0.7152 * g + 0.0722 * b + 0.05)
    assert.ok(contrast >= 4.5, `${name} ${contrast.toFixed(2)}`)
  }
})

test('a picture’s address carries its version, and there is none without one', () => {
  assert.equal(avatarSrc({ kind: 'user', id: 'u_1' }, '0123456789ab'), '/api/avatars/users/u_1?v=0123456789ab')
  assert.equal(avatarSrc({ kind: 'agent', id: 'a/b?c' }, '0123456789ab'), '/api/avatars/agents/a%2Fb%3Fc?v=0123456789ab')
  assert.equal(roomAvatarSrc('R1', { kind: 'agent', id: 'agent1' }, '0123456789ab'), '/v1/conversations/R1/avatars/agent/agent1?v=0123456789ab')
  for (const none of [null, undefined, '']) {
    assert.equal(avatarSrc({ kind: 'user', id: 'u_1' }, none), null)
    assert.equal(roomAvatarSrc('R1', { kind: 'user', id: 'u_1' }, none), null)
  }
})

const answer = (status: number, body: unknown = null) => async () => new Response(body === null ? null : JSON.stringify(body), { status })
const drawn: JpegEncoder = async () => new Uint8Array([1, 2, 3])

test('an upload sends the picture drawn again within 256 by 256, as a JPEG, and says its version', async () => {
  const sizes: unknown[] = []
  const sent: { url: string; init: RequestInit }[] = []
  const encode: JpegEncoder = async (_file, size) => {
    sizes.push(size(4000, 3000), size(300, 900), size(64, 64))
    return new Uint8Array([1, 2, 3])
  }
  const result = await uploadAvatar(OWN_AVATAR_PATH, new Blob(['the picked file']), encode, async (url, init) => {
    sent.push({ url, init })
    return new Response(JSON.stringify({ avatarVersion: '0123456789ab' }))
  })
  assert.deepEqual(result, { ok: true, version: '0123456789ab' })
  assert.deepEqual(sizes, [{ width: 256, height: 192 }, { width: 85, height: 256 }, { width: 64, height: 64 }])
  assert.deepEqual(sent, [{
    url: '/api/avatars/me', init: { method: 'PUT', headers: { 'Content-Type': 'image/jpeg' }, body: new Uint8Array([1, 2, 3]) },
  }])
})

test('a file that is no picture is not sent; a refusal and no answer are said in words', async () => {
  const path = avatarPath({ kind: 'user', id: 'u_1' })
  const unread = await uploadAvatar(path, new Blob(['text']), async () => null, async () => { throw new Error('not expected to send') })
  assert.deepEqual(unread, { ok: false, problem: 'This browser cannot read that file as a picture.' })

  const problems: string[] = []
  for (const status of [401, 403, 404, 422, 500]) {
    for (const result of [await uploadAvatar(path, new Blob(), drawn, answer(status, { error: 'x' })), await removeAvatar(path, answer(status))]) {
      assert.ok(!result.ok)
      problems.push(result.problem)
    }
  }
  assert.equal(new Set(problems).size, 5)
  const silent = async () => { throw new TypeError('failed to fetch') }
  for (const result of [await uploadAvatar(path, new Blob(), drawn, silent), await removeAvatar(path, silent)]) {
    assert.deepEqual(result, { ok: false, problem: 'The orchestrator did not answer.' })
  }
})

test('removing leaves no version', async () => {
  const sent: unknown[] = []
  const result = await removeAvatar(avatarPath({ kind: 'agent', id: 'agent1' }), async (url, init) => {
    sent.push([url, init.method])
    return new Response(null, { status: 204 })
  })
  assert.deepEqual(result, { ok: true, version: null })
  assert.deepEqual(sent, [['/api/avatars/agents/agent1', 'DELETE']])
})
