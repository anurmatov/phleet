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

test('each provider card shows its state, a failed refresh, the sign-in command and Sync for a connected one', async () => {
  const { default: Section } = await server.ssrLoadModule('/src/components/AiProvidersSection.tsx')
  const html = renderToStaticMarkup(createElement(Section, { status: status(), refresh: revoked, onChanged: () => {} }))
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
  assert.match(claude, />Sync to agents</)
  assert.match(codex, />Sync to agents</)
  assert.equal(gemini.includes('Sync to agents'), false)
})
