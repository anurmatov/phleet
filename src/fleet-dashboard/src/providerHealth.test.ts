// Run with `npm test` (node --test, Node ≥ 22.18 strips the types). Type-checked by `tsc -b`.
import { test } from 'node:test'
import assert from 'node:assert/strict'
import { attentionText, providerHealth, syncToAgentsRequest, type ProviderRefreshOutcome } from './providerHealth.ts'
import type { SetupStatus } from './setupWizard.ts'

const ok = { connected: true, expired: false, expiresAt: '2030-01-01T00:00:00Z' }
const none = { connected: false, expired: false, expiresAt: null }
const status = (providers: NonNullable<SetupStatus['providers']>): SetupStatus =>
  ({ telegram: { configured: true, groupChatEnabled: false }, gitHub: { configured: true }, providers })
const failed = (provider: string, error = 'invalid_grant'): ProviderRefreshOutcome =>
  ({ provider, failed: true, error, at: '2026-01-02T03:04:05Z', workflowId: 'wf-1' })

test('healthy, disconnected or unknown providers need no attention', () => {
  assert.deepEqual(providerHealth(status({ claude: ok, codex: none, gemini: none }), []).filter(p => p.needsAttention), [])
  assert.deepEqual(providerHealth(null, []).filter(p => p.needsAttention), [])
  // A failed refresh for a provider nobody configured is not shown.
  assert.deepEqual(providerHealth(status({ claude: ok, codex: none, gemini: none }), [failed('codex')]).filter(p => p.needsAttention), [])
  // A later successful refresh replaces an earlier failure on the server, so failed: false is healthy.
  assert.deepEqual(providerHealth(status({ claude: ok, codex: none, gemini: none }),
    [{ provider: 'claude', failed: false, error: null, at: null, workflowId: 'wf-2' }]).filter(p => p.needsAttention), [])
})

test('an expired token or a failed refresh of a configured provider needs attention', () => {
  const health = providerHealth(status({ claude: { ...ok, expired: true }, codex: ok, gemini: none }), [failed('codex', 'HTTP 400, invalid_grant')])
  const attention = health.filter(p => p.needsAttention)
  assert.deepEqual(attention.map(p => p.id), ['claude', 'codex'])
  assert.equal(attentionText(attention[0]), 'Claude (Anthropic): the token expired')
  assert.equal(attentionText(attention[1]), 'Codex (OpenAI): the token refresh failed')
  assert.equal(attention[1].refreshError, 'HTTP 400, invalid_grant')
  assert.equal(attention[1].refreshFailedAt, '2026-01-02T03:04:05Z')
  assert.equal(health[2].authCommand, 'phleet auth gemini')
})

test('Sync to agents force-refreshes one provider through AuthTokenRefreshWorkflow', () => {
  assert.deepEqual(syncToAgentsRequest('gemini'), {
    workflowType: 'AuthTokenRefreshWorkflow', namespace: 'fleet', taskQueue: 'fleet',
    input: { Providers: ['gemini'], ForceRefresh: true },
  })
})
