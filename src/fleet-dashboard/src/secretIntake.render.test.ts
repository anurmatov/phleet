// Run with `npm test` (node --test, Node ≥ 22.18 strips the types). Type-checked by `tsc -b`.
import { after, before, test } from 'node:test'
import assert from 'node:assert/strict'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { createServer, type ViteDevServer } from 'vite'
import { fileURLToPath } from 'node:url'
import type { IntakeProposal } from './secretIntake.ts'

let server: ViteDevServer
before(async () => {
  server = await createServer({ root: fileURLToPath(new URL('..', import.meta.url)), configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null }, appType: 'custom' })
})
after(() => server.close())

const proposal: IntakeProposal = {
  envKeyName: 'FLEET_SECRET_INTAKE_EXAMPLE', kind: 'static', hosts: ['api.example.test', 'uploads.example.test'],
  headerName: 'X-Example-Key', knownHosts: [], agentAttachable: false, requestedBy: 'agent1',
  expiresAt: '2026-12-14T10:10:00Z',
}

test('the proposal shows the exact key, every destination, the header and who may attach it', async () => {
  const { IntakeProposalView } = await server.ssrLoadModule('/src/components/SecretIntakePage.tsx')
  const html = renderToStaticMarkup(createElement(IntakeProposalView, { proposal }))
  assert.match(html, /<strong>agent1<\/strong> proposes a new secret/)
  assert.match(html, /check each one yourself/)
  assert.match(html, /<dt>Key<\/dt><dd class="mono">FLEET_SECRET_INTAKE_EXAMPLE<\/dd>/)
  assert.match(html, /<dt>Sent only to<\/dt><dd><div class="mono">api.example.test<\/div><div class="mono">uploads.example.test<\/div><\/dd>/)
  assert.match(html, /<dt>In header<\/dt><dd class="mono">X-Example-Key<\/dd>/)
  assert.match(html, /<dt>Agents may attach it<\/dt><dd>No, only you<\/dd>/)
  assert.doesNotMatch(html, /Host keys/)
})

test('an SSH proposal shows its logins and host keys, and no header', async () => {
  const { IntakeProposalView } = await server.ssrLoadModule('/src/components/SecretIntakePage.tsx')
  const html = renderToStaticMarkup(createElement(IntakeProposalView, { proposal: {
    ...proposal, kind: 'ssh_key', hosts: ['deploy@build.example.test'], headerName: null,
    knownHosts: ['build.example.test ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIExample'], agentAttachable: true,
  } }))
  assert.match(html, /<dt>SSH logins<\/dt><dd><div class="mono">deploy@build.example.test<\/div><\/dd>/)
  assert.match(html, /<dt>Host keys<\/dt><dd><div class="mono intake-host-key">build.example.test ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIExample<\/div><\/dd>/)
  assert.match(html, /<dt>Agents may attach it<\/dt><dd>Yes, by this exact name<\/dd>/)
  assert.doesNotMatch(html, /In header/)
})

test('without a token the page says the link is not valid, and offers nothing to save', async () => {
  const { default: SecretIntakePage } = await server.ssrLoadModule('/src/components/SecretIntakePage.tsx')
  const html = renderToStaticMarkup(createElement(SecretIntakePage, { token: null }))
  assert.match(html, /role="alert">This link is not valid/)
  assert.doesNotMatch(html, /<button/)
  assert.doesNotMatch(html, /<input/)
})

test('with a token the page only loads until the preview answers', async () => {
  const { default: SecretIntakePage } = await server.ssrLoadModule('/src/components/SecretIntakePage.tsx')
  const html = renderToStaticMarkup(createElement(SecretIntakePage, { token: 'A'.repeat(43) }))
  assert.match(html, /Loading the proposal/)
  assert.doesNotMatch(html, /<button/)
})
