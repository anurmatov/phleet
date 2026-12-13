// Run with `npm test` (node --test, Node ≥ 22.18 strips the types). Type-checked by `tsc -b`.
import { test } from 'node:test'
import assert from 'node:assert/strict'
import { asOfText, quotaAttention, quotaOf, shortSpan, windowText, type ProviderQuota } from './providerQuota.ts'

const now = Date.parse('2026-12-13T12:00:00Z')
const codex: ProviderQuota = {
  provider: 'codex', status: 'warning', plan: 'plus', observedAt: '2026-12-13T11:55:00Z',
  windows: [
    { kind: 'five_hour', usedPercent: 85.4, resetsAt: '2026-12-13T14:05:00Z' },
    { kind: 'seven_day', usedPercent: 40, resetsAt: null },
  ],
}

test('a window shows its share used and the time left to its reset', () => {
  assert.equal(windowText(codex.windows[0], now), '5-hour: 85% used, resets in 2h 5m')
  assert.equal(windowText(codex.windows[1], now), 'Weekly: 40% used')
  assert.equal(windowText({ kind: 'limit', usedPercent: null, resetsAt: '2026-12-13T11:00:00Z' }, now), 'Limit: reset time passed')
  assert.equal(windowText({ kind: 'overage', usedPercent: null, resetsAt: null }, now), 'overage: no figures')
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
