import { after, before, test } from 'node:test'
import assert from 'node:assert/strict'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { createServer, type ViteDevServer } from 'vite'
import { fileURLToPath } from 'node:url'

let server: ViteDevServer
before(async () => {
  server = await createServer({ root: fileURLToPath(new URL('..', import.meta.url)), configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null }, appType: 'custom' })
})
after(() => server.close())

test('step 1 offers browser sign-in beside the terminal command for every cloud provider', async () => {
  const { default: SetupWizard } = await server.ssrLoadModule('/src/components/SetupWizard.tsx')
  const none = { connected: false, expired: false, expiresAt: null }
  const html = renderToStaticMarkup(createElement(SetupWizard, {
    status: { telegram: { configured: false }, gitHub: { configured: false }, providers: { claude: none, codex: none, gemini: none } },
    agents: {}, onRefreshStatus: () => {}, onRefreshAgents: async () => {}, onSkip: () => {}, onComplete: () => {},
  }))
  const cards = html.split(/<div class="wizard-option(?: selected)?"/).slice(1).filter(card => card.includes('class="wizard-cmd"'))
  assert.equal(cards.length, 3)
  for (const [i, provider] of ['claude', 'codex', 'gemini'].entries()) {
    assert.ok(cards[i].includes(`phleet auth ${provider}`))
    assert.match(cards[i], />Browser sign-in<\/button>/)
  }
})
