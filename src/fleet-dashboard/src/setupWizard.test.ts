import { test } from 'node:test'
import assert from 'node:assert/strict'
import { execFileSync } from 'node:child_process'
import { closeSync, mkdirSync, mkdtempSync, openSync, readFileSync, rmSync, statSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { dirname, join } from 'node:path'
import {
  buildFirstAgentRequest,
  CLOUD_PROVIDERS,
  connectedCloudProviders,
  defaultWizardProvider,
  launchFirstAgent,
  shouldShowSetupWizard,
  validateProviderSelection,
  type CtoTemplateShape,
  type SetupStatus,
  type WizardProviderSelection,
} from './setupWizard.ts'

const disconnected: SetupStatus = {
  telegram: { configured: false, groupChatEnabled: false },
  gitHub: { configured: false },
  chatAvailable: true,
  providers: {
    claude: { connected: false, expired: false, expiresAt: null },
    codex: { connected: false, expired: false, expiresAt: null },
    gemini: { connected: false, expired: false, expiresAt: null },
  },
}

const baseSelection: WizardProviderSelection = {
  choice: 'claude',
  localHarness: 'claude',
  localServer: 'ollama',
  localBaseUrl: '',
  localModelTag: '',
  contextWindow: '',
}

const sampleTemplate: CtoTemplateShape = {
  tools: [
    { toolName: 'Read', isEnabled: true },
    { toolName: 'mcp__fleet-memory__memory_search', isEnabled: true },
    { toolName: 'mcp__fleet-telegram__send_message', isEnabled: true },
  ],
  mcpEndpoints: [
    { mcpName: 'fleet-memory', url: 'http://fleet-memory:3100', transportType: 'http' },
    { mcpName: 'fleet-telegram', url: 'http://fleet-telegram:3800', transportType: 'http' },
  ],
  envRefs: ['TELEGRAM_CTO_BOT_TOKEN', 'GITHUB_APP_ID', 'GITHUB_APP_PEM'],
  projects: ['fleet'],
  networks: ['fleet-net'],
  instructions: [{ name: 'base', loadOrder: 1 }, { name: 'co-cto', loadOrder: 2 }],
}

test('wizard enters after an empty load and stays active until dismissed or handed off', () => {
  assert.equal(shouldShowSetupWizard({ agentsLoaded: false, agentCount: 0, dismissed: false }), false)
  assert.equal(shouldShowSetupWizard({ agentsLoaded: true, agentCount: 0, dismissed: false }), true)
  assert.equal(shouldShowSetupWizard({ agentsLoaded: true, agentCount: 0, dismissed: true }), false)
  assert.equal(shouldShowSetupWizard({ agentsLoaded: true, agentCount: 1, dismissed: false }), false)
  const active = shouldShowSetupWizard({ agentsLoaded: true, agentCount: 0, dismissed: false })
  assert.equal(shouldShowSetupWizard({ agentsLoaded: true, agentCount: 1, dismissed: false, active }), true)
  assert.equal(shouldShowSetupWizard({ agentsLoaded: true, agentCount: 1, dismissed: true, active }), false)
})

test('connectedCloudProviders skips expired credentials and defaultWizardProvider picks first ready', () => {
  const status: SetupStatus = {
    ...disconnected,
    providers: {
      claude: { connected: true, expired: true, expiresAt: '2025-01-01T00:00:00Z' },
      codex: { connected: true, expired: false, expiresAt: '2027-01-01T00:00:00Z' },
      gemini: { connected: true, expired: false, expiresAt: '2027-01-01T00:00:00Z' },
    },
  }
  assert.deepEqual(connectedCloudProviders(status), ['codex', 'gemini'])
  assert.equal(defaultWizardProvider(status), 'codex')
  assert.equal(defaultWizardProvider(disconnected), 'claude')
})

test('validateProviderSelection enforces cloud login or valid local server fields', () => {
  const missing = validateProviderSelection(baseSelection, disconnected)
  assert.equal(missing.ok, false)
  if (!missing.ok) assert.match(missing.error, /Sign in with `claude`/)

  const connectedClaude: SetupStatus = {
    ...disconnected,
    providers: {
      ...disconnected.providers!,
      claude: { connected: true, expired: false, expiresAt: null },
    },
  }
  assert.equal(validateProviderSelection(baseSelection, connectedClaude).ok, true)

  const localMissingUrl = validateProviderSelection(
    { ...baseSelection, choice: 'local', localHarness: 'codex', localModelTag: 'qwen3.8:27b' },
    disconnected,
  )
  assert.equal(localMissingUrl.ok, false)

  const localValid = validateProviderSelection(
    {
      ...baseSelection,
      choice: 'local',
      localHarness: 'codex',
      localServer: 'ollama',
      localBaseUrl: 'http://host.docker.internal:11434',
      localModelTag: 'qwen3.8:27b',
      contextWindow: '65536',
    },
    disconnected,
  )
  assert.equal(localValid.ok, true)
})

test('buildFirstAgentRequest strips Telegram and GitHub refs when unconfigured', () => {
  const built = buildFirstAgentRequest({
    name: ' CTO ',
    displayName: 'My CTO',
    model: 'sonnet',
    providerSelection: baseSelection,
    template: sampleTemplate,
    setupStatus: disconnected,
  })
  assert.equal(built.ok, true)
  if (!built.ok) return
  assert.equal(built.agentName, 'cto')
  assert.equal(built.body.role, 'co-cto')
  assert.equal(built.body.provision, true)
  assert.deepEqual(built.body.envRefs, [])
  assert.deepEqual(built.body.tools, ['Read', 'mcp__fleet-memory__memory_search'])
  assert.deepEqual(built.body.mcpEndpoints, [
    { mcpName: 'fleet-memory', url: 'http://fleet-memory:3100', transportType: 'http' },
  ])
  assert.equal('localBaseUrl' in built.body, false)
  assert.deepEqual(built.body.instructions, [
    { instructionName: 'base', loadOrder: 1 },
    { instructionName: 'co-cto', loadOrder: 2 },
  ])
})

test('buildFirstAgentRequest keeps Telegram and GitHub refs when configured and formats local Codex model', () => {
  const wiredStatus: SetupStatus = {
    ...disconnected,
    telegram: { configured: true, groupChatEnabled: false },
    gitHub: { configured: true },
  }
  const built = buildFirstAgentRequest({
    name: 'cto',
    displayName: '',
    model: '',
    providerSelection: {
      choice: 'local',
      localHarness: 'codex',
      localServer: 'lmstudio',
      localBaseUrl: 'http://host.docker.internal:1234',
      localModelTag: 'qwen3.8:27b',
      contextWindow: '131072',
    },
    template: sampleTemplate,
    setupStatus: wiredStatus,
  })
  assert.equal(built.ok, true)
  if (!built.ok) return
  assert.equal(built.body.provider, 'codex')
  assert.equal(built.body.model, 'lmstudio/qwen3.8:27b')
  assert.equal(built.body.localBaseUrl, 'http://host.docker.internal:1234')
  assert.equal(built.body.contextWindow, 131072)
  assert.deepEqual(built.body.envRefs, ['TELEGRAM_CTO_BOT_TOKEN', 'GITHUB_APP_ID', 'GITHUB_APP_PEM'])
  assert.equal((built.body.mcpEndpoints as unknown[]).length, 2)
})

test('launch requires the Co-CTO template and sends instructions with create', async () => {
  const input = {
    name: 'cto', displayName: '', model: 'sonnet', providerSelection: baseSelection,
    template: null, setupStatus: disconnected,
  }
  assert.equal(buildFirstAgentRequest(input).ok, false)
  assert.equal(buildFirstAgentRequest({ ...input, template: {} }).ok, false)
  const built = buildFirstAgentRequest({ ...input, template: sampleTemplate })
  assert.ok(built.ok)

  const result = await launchFirstAgent(async (url, init) => {
    assert.equal(url, '/api/agents')
    assert.equal(init?.method, 'POST')
    assert.deepEqual(JSON.parse(init!.body as string).instructions, built.body.instructions)
    return new Response(JSON.stringify({ agentName: 'cto', message: 'The container could not start.' }), { status: 207 })
  }, built)
  assert.deepEqual(result, { agentName: 'cto', bootError: 'The container could not start.' })
})

test('credential copy updates the mounted file in place and keeps mode 0600', t => {
  const root = mkdtempSync(join(tmpdir(), 'wizard credentials '))
  t.after(() => rmSync(root, { recursive: true, force: true }))
  const paths = {
    claude: '.claude/.credentials.json',
    codex: '.codex/auth.json',
    gemini: '.gemini/antigravity-cli/antigravity-oauth-token',
  }
  for (const provider of CLOUD_PROVIDERS) {
    const source = join(root, paths[provider.id])
    mkdirSync(dirname(source), { recursive: true })
    writeFileSync(source, '{"fixture":true}')
    const dest = join(root, `.${provider.id}-credentials.json`)
    writeFileSync(dest, '{}')
    const inode = statSync(dest).ino
    const mounted = openSync(dest, 'r')
    try {
      execFileSync('sh', ['-c', provider.credentialCopy], {
        env: { ...process.env, HOME: root, FLEET_BASE_DIR: root },
      })
      assert.equal(statSync(dest).ino, inode, provider.id)
      assert.equal(statSync(dest).mode & 0o777, 0o600, provider.id)
      assert.equal(readFileSync(mounted, 'utf8'), '{"fixture":true}', provider.id)
    } finally {
      closeSync(mounted)
    }
  }
})
