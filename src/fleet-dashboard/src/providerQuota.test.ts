// Run with `npm test` (node --test, Node ≥ 22.18 strips the types). Type-checked by `tsc -b`.
import { test } from 'node:test'
import assert from 'node:assert/strict'
import { asOfText, quotaAttention, quotaOf, refreshText, remainingPercent, remainingTone, shortSpan, spendText, windowLabel, type ProviderQuota } from './providerQuota.ts'

const now = Date.parse('2026-12-13T12:00:00Z')
const codex: ProviderQuota = {
  provider: 'codex', status: 'warning', plan: 'plus', observedAt: '2026-12-13T11:55:00Z',
  windows: [
    { kind: 'five_hour', usedPercent: 85.4, resetsAt: '2026-12-13T14:05:00Z' },
    { kind: 'seven_day', usedPercent: 40, resetsAt: null },
  ],
}

test('a window shows what is left, 0-100, or nothing when its share used is unknown', () => {
  assert.equal(remainingPercent(85.4), 15)
  assert.equal(remainingPercent(0), 100)
  assert.equal(remainingPercent(100), 0)
  assert.equal(remainingPercent(120), 0)
  assert.equal(remainingPercent(null), null)
})

test('the ring is red at 10% or less or when limited, amber up to 25% or near a limit, green otherwise', () => {
  assert.equal(remainingTone(10, 'ok'), 'danger')
  assert.equal(remainingTone(80, 'limited'), 'danger')
  assert.equal(remainingTone(null, 'limited'), 'danger')
  assert.equal(remainingTone(11, 'ok'), 'warn')
  assert.equal(remainingTone(25, 'ok'), 'warn')
  assert.equal(remainingTone(90, 'warning'), 'warn')
  assert.equal(remainingTone(26, 'ok'), 'ok')
  assert.equal(remainingTone(null, 'ok'), 'ok')
})

test('a window says when it refreshes', () => {
  assert.equal(refreshText('2026-12-13T16:03:00Z', now), 'Refreshes in 4h 3m')
  assert.equal(refreshText('2026-12-18T17:00:00Z', now), 'Refreshes in 5d 5h')
  assert.equal(refreshText('2026-12-13T11:00:00Z', now), 'Reset time passed')
  assert.equal(refreshText(null, now), '')
  assert.equal(refreshText('soon', now), '')
})

test('the snapshot age is always given, since passive data ages while agents are idle', () => {
  assert.equal(asOfText(codex, now), 'as of 5m ago')
  assert.equal(shortSpan(30_000), '30s')
  assert.equal(shortSpan(26 * 3600_000), '1d 2h')
  assert.equal(shortSpan(-5), '0s')
})

test('only warning and limited need attention; a missing snapshot needs none', () => {
  assert.deepEqual(quotaAttention(codex), { state: 'Near rate limit', tone: 'pill-warn' })
  assert.deepEqual(quotaAttention({ ...codex, status: 'limited' }), { state: 'Rate limited', tone: 'pill-danger' })
  assert.equal(quotaAttention({ ...codex, status: 'ok' }), null)
  assert.equal(quotaAttention(null), null)
})

test('a provider without a snapshot has none', () => {
  assert.equal(quotaOf([codex], 'codex'), codex)
  assert.equal(quotaOf([codex], 'claude'), null)
})

test('#817 a named login quota is found only by its profile', () => {
  const work: ProviderQuota = { ...codex, status: 'limited', profile: 'work' }
  assert.equal(quotaOf([work, codex], 'codex'), codex)
  assert.equal(quotaOf([work, codex], 'codex', 'work'), work)
  assert.equal(quotaOf([work], 'codex'), null)
})

test('#820 a Codex spend limit is named by its unit and shows its amounts', () => {
  assert.equal(windowLabel('individual_limit'), 'Monthly credit limit')
  assert.equal(windowLabel('individual_limit', 'credit'), 'Monthly credit limit')
  assert.equal(windowLabel('individual_limit', 'usd'), 'Monthly spend limit')
  assert.equal(windowLabel('five_hour', 'usd'), '5-hour')
  const w = { kind: 'individual_limit', usedPercent: 25, resetsAt: null }
  assert.equal(spendText({ ...w, used: 1250.5, limit: 5000, unit: 'credit' }), '1,250.5 of 5,000 credits')
  assert.equal(spendText({ ...w, used: 12.5, limit: 100, unit: 'usd' }), '$12.50 of $100.00')
  assert.equal(spendText({ ...w, used: 1, limit: 2 }), '1 of 2 credits')
  assert.equal(spendText(w), '')
})
