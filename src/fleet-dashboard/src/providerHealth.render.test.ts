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

test('the status strip links to Credentials and shows all three states once loaded', async () => {
  const { ProviderStatusStrip: Strip } = await server.ssrLoadModule('/src/components/ProviderHealthBanner.tsx')
  assert.equal(renderToStaticMarkup(createElement(Strip, { status: null, refresh: revoked })), '')
  const html = renderToStaticMarkup(createElement(Strip, { status: status(), refresh: revoked }))
  assert.match(html, /href="#credentials"/)
  assert.match(html, /class="pill pill-ok" title="Claude: Healthy"/)
  assert.match(html, /class="pill pill-danger" title="Codex: Needs attention"/)
  assert.match(html, /class="pill" title="Gemini: Not connected"/)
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

test('the status strip shows a limited or near-limit provider; a token problem still comes first', async () => {
  const { ProviderStatusStrip: Strip } = await server.ssrLoadModule('/src/components/ProviderHealthBanner.tsx')
  const html = renderToStaticMarkup(createElement(Strip, { status: status(), refresh: [], quotas }))
  assert.match(html, /class="pill pill-warn" title="Claude: Near rate limit"/)
  assert.match(html, /class="pill pill-danger" title="Codex: Rate limited"/)
  const revokedFirst = renderToStaticMarkup(createElement(Strip, { status: status(), refresh: revoked, quotas }))
  assert.match(revokedFirst, /title="Codex: Needs attention"/)
})

test('a provider card shows its rate limits with their age, and nothing without a snapshot', async () => {
  const { default: Section } = await server.ssrLoadModule('/src/components/AiProvidersSection.tsx')
  const html = renderToStaticMarkup(createElement(Section, { status: status(), refresh: [], quotas, onChanged: () => {} }))
  const [claude, codex, gemini] = html.split('<div class="cred-card">').slice(1)
  assert.match(claude, /Rate limits: <span class="pill pill-warn">Near rate limit<\/span> · <time dateTime="[^"]+">as of 2m ago<\/time>/)
  assert.match(claude, /<meter[^>]*value="85"[^>]*aria-label="5-hour used"/)
  assert.match(claude, /5-hour: 85% used/)
  assert.match(codex, /Rate limits \(plus\): <span class="pill pill-danger">Rate limited<\/span>/)
  // Gemini is not connected, and no snapshot is shown for it either way.
  assert.doesNotMatch(gemini, /Rate limits/)
})
