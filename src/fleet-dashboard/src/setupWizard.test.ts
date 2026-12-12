import { test } from 'node:test'
import assert from 'node:assert/strict'
import {
  buildFirstAgentRequest,
  connectedCloudProviders,
  defaultWizardProvider,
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

test('wizard shows only after agents load, when zero agents exist, and not dismissed', () => {
  assert.equal(shouldShowSetupWizard({ agentsLoaded: false, agentCount: 0, dismissed: false }), false)
  assert.equal(shouldShowSetupWizard({ agentsLoaded: true, agentCount: 0, dismissed: false }), true)
  assert.equal(shouldShowSetupWizard({ agentsLoaded: true, agentCount: 0, dismissed: true }), false)
  assert.equal(shouldShowSetupWizard({ agentsLoaded: true, agentCount: 1, dismissed: false }), false)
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
  if (!missing.ok) assert.match(missing.error, /phleet auth claude/)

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
  assert.deepEqual(built.instructions, [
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
