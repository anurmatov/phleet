// Run with `npm test` (node --test, Node ≥ 22.18 strips the types). Type-checked by `tsc -b`.
import { after, before, test } from 'node:test'
import assert from 'node:assert/strict'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { createServer, type ViteDevServer } from 'vite'
import { fileURLToPath } from 'node:url'
import type { SetupStatus } from './setupWizard.ts'

let server: ViteDevServer
before(async () => {
  server = await createServer({ root: fileURLToPath(new URL('..', import.meta.url)), configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null }, appType: 'custom' })
})
after(() => server.close())

const ok = { connected: true, expired: false, expiresAt: '2030-01-01T00:00:00Z' }
const none = { connected: false, expired: false, expiresAt: null }
const status = (claude = ok): SetupStatus =>
  ({ telegram: { configured: true, groupChatEnabled: false }, gitHub: { configured: true }, providers: { claude, codex: ok, gemini: none } })
const revoked = [{ provider: 'codex', failed: true, error: 'invalid_grant', at: '2026-01-02T03:04:05Z', workflowId: 'wf-1' }]

test('the agents-page banner shows only while a configured token is expired or failed to refresh', async () => {
  const { default: Banner } = await server.ssrLoadModule('/src/components/ProviderHealthBanner.tsx')
  assert.equal(renderToStaticMarkup(createElement(Banner, { status: status(), refresh: [] })), '')
  assert.equal(renderToStaticMarkup(createElement(Banner, { status: null, refresh: [] })), '')

  const html = renderToStaticMarkup(createElement(Banner, { status: status({ ...ok, expired: true }), refresh: revoked }))
  assert.match(html, /role="alert"/)
  assert.match(html, /Claude \(Anthropic\): the token expired · Codex \(OpenAI\): the token refresh failed/)
  assert.match(html, /<a class="setup-prereq-link" href="#credentials">Re-authenticate<\/a>/)
})

test('the Agents summary has one card per provider, each linking to Credentials, once loaded', async () => {
  const { default: Cards } = await server.ssrLoadModule('/src/components/ProviderSummaryCards.tsx')
  assert.equal(renderToStaticMarkup(createElement(Cards, { status: null, refresh: revoked })), '')
  const html = renderToStaticMarkup(createElement(Cards, { status: status(), refresh: revoked }))
  const [claude, codex, gemini] = html.split('<article ').slice(1)
  assert.match(claude, /aria-label="Claude: Healthy"/)
  assert.match(claude, /provider-card-dot--ok/)
  assert.match(claude, /<a class="provider-card-name" href="#credentials">Claude<\/a>/)
  assert.match(claude, /No quota data yet/)
  assert.match(codex, /aria-label="Codex: Needs attention"/)
  assert.match(codex, /provider-card-dot--danger/)
  assert.match(gemini, /aria-label="Gemini: Not connected"/)
  assert.match(gemini, /provider-card-dot--muted/)
  // Usage collection is off: no 24h usage rows.
  assert.doesNotMatch(html, /24h usage/)
})

test('each provider card shows its state, a failed refresh, the sign-in command and Check & sync for a connected one', async () => {
  const { default: Section } = await server.ssrLoadModule('/src/components/AiProvidersSection.tsx')
  const at = '2026-01-02T03:10:00Z'
  const refresh = [...revoked, { provider: 'claude', failed: false, error: null, at, workflowId: 'wf-2' }]
  const html = renderToStaticMarkup(createElement(Section, { status: status(), refresh, onChanged: () => {} }))
  const cards = html.split('<div class="cred-card">').slice(1)
  assert.equal(cards.length, 3)
  const [claude, codex, gemini] = cards

  assert.match(claude, /pill-ok cred-status-badge">Connected</)
  assert.match(codex, /pill-danger cred-status-badge">Refresh failed</)
  // The category becomes what to do, not the provider's own text.
  assert.match(codex, /Last refresh failed \([^)]+\): Sign-in expired or was revoked\. Sign in again with the command below\./)
  assert.match(gemini, /pill-warn cred-status-badge">Not connected</)
  for (const [card, provider] of [[claude, 'claude'], [codex, 'codex'], [gemini, 'gemini']])
    assert.match(card, new RegExp(`<code>phleet auth ${provider}</code>`))
  assert.ok(claude.includes(`Last verified: <time dateTime="${at}">${new Date(at).toLocaleString()}</time>`))
  assert.doesNotMatch(codex + gemini, /Last verified/)
  assert.match(claude, />Check &amp; sync</)
  assert.match(codex, />Check &amp; sync</)
  assert.doesNotMatch(gemini, /Check &amp; sync/)
})

// #726: rate-limit snapshots from agent heartbeats.
const quotas = [
  { provider: 'claude', status: 'warning', plan: null, observedAt: new Date(Date.now() - 120_000).toISOString(),
    windows: [{ kind: 'five_hour', usedPercent: 85, resetsAt: null }] },
  { provider: 'codex', status: 'limited', plan: 'plus', observedAt: new Date().toISOString(), windows: [] },
]

test('a summary card shows what is left with a ring; a token problem still comes first', async () => {
  const { default: Cards } = await server.ssrLoadModule('/src/components/ProviderSummaryCards.tsx')
  const html = renderToStaticMarkup(createElement(Cards, { status: status(), refresh: [], quotas }))
  const [claude, codex] = html.split('<article ').slice(1)
  assert.match(claude, /aria-label="Claude: Near rate limit"/)
  assert.match(claude, /provider-card-dot--warn/)
  assert.match(claude, /as of 2m ago/)
  assert.match(claude, /<span>5-hour remaining<\/span>/)
  assert.match(claude, /<span class="quota-row-percent">15%<\/span>/)
  assert.match(claude, /class="quota-ring quota-ring--warn"[^>]*role="img" aria-label="5-hour remaining: 15%"/)
  // The arc is the share left: 15% of 2πr (r = 11).
  assert.match(claude, new RegExp(`stroke-dasharray="${(0.15 * 2 * Math.PI * 11).toFixed(2)} ${(2 * Math.PI * 11).toFixed(2)}"`))
  assert.match(codex, /aria-label="Codex: Rate limited"/)
  assert.match(codex, /provider-card-empty">Rate limited</)
  const revokedFirst = renderToStaticMarkup(createElement(Cards, { status: status(), refresh: revoked, quotas }))
  assert.match(revokedFirst, /aria-label="Codex: Needs attention"/)
})

test('a provider card shows its rate limits with their age, and nothing without a snapshot', async () => {
  const { default: Section } = await server.ssrLoadModule('/src/components/AiProvidersSection.tsx')
  const html = renderToStaticMarkup(createElement(Section, { status: status(), refresh: [], quotas, onChanged: () => {} }))
  const [claude, codex, gemini] = html.split('<div class="cred-card">').slice(1)
  assert.match(claude, /Rate limits: <span class="pill pill-warn">Near rate limit<\/span> · <time dateTime="[^"]+">as of 2m ago<\/time>/)
  assert.match(claude, /quota-ring quota-ring--warn[^>]*aria-label="5-hour remaining: 15%"/)
  assert.match(claude, /quota-row-percent">15%</)
  assert.match(codex, /Rate limits \(plus\): <span class="pill pill-danger">Rate limited<\/span>/)
  // Gemini is not connected, and no snapshot is shown for it either way.
  assert.doesNotMatch(gemini, /Rate limits/)
})

test('#820 a connected named login gets its own Agents card, linking to Credentials, with its spend limit', async () => {
  const { default: Cards } = await server.ssrLoadModule('/src/components/ProviderSummaryCards.tsx')
  const login = { connected: true, expired: false, expiresAt: null }
  const withProfiles: SetupStatus = {
    ...status(),
    providers: {
      ...status().providers!,
      profiles: [
        { provider: 'codex', profile: 'work', ...login },
        { provider: 'codex', profile: 'idle', connected: false, expired: false, expiresAt: null },
      ],
    },
  }
  const spend = [{
    provider: 'codex', profile: 'work', status: 'warning', plan: 'enterprise_cbp_usage_based', observedAt: new Date().toISOString(),
    windows: [{ kind: 'individual_limit', usedPercent: 85, resetsAt: null, used: 4250, limit: 5000, unit: 'credit' }],
  }]
  const html = renderToStaticMarkup(createElement(Cards, { status: withProfiles, refresh: [], quotas: spend }))
  const cards = html.split('<article ').slice(1)
  assert.equal(cards.length, 4) // three defaults and the one connected named login
  const work = cards[3]
  assert.match(work, /data-provider-card="codex\/work"/)
  assert.match(work, /<a class="provider-card-name" href="#credentials">Codex · work<\/a>/)
  assert.match(work, /aria-label="Codex · work: Near rate limit"/)
  assert.match(work, /Monthly credit limit remaining/)
  assert.match(work, /4,250 of 5,000 credits/)
  assert.match(work, />15%</)
  // The default Codex card does not take the named login's snapshot.
  assert.doesNotMatch(cards[1], /Monthly credit limit/)
})
