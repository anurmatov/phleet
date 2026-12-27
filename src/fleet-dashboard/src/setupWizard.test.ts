import { test } from 'node:test'
import assert from 'node:assert/strict'
import {
  buildFirstAgentRequest,
  catalogProjectNames,
  CLOUD_PROVIDERS,
  connectedCloudProviders,
  defaultWizardProvider,
  launchFirstAgent,
  pollFirstAgent,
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
  assert.deepEqual(built.body.envRefs, ['TELEGRAM_CTO_BOT_TOKEN'])
  assert.equal((built.body.mcpEndpoints as unknown[]).length, 2)
})

test('first agent gets Playwright endpoints and tools only when the service is available', () => {
  for (const playwrightAvailable of [undefined, false, true]) {
    const playwrightTool = 'mcp__fleet-playwright__browser_snapshot'
    const playwright = { mcpName: 'fleet-playwright', url: 'http://fleet-playwright:3200/mcp', transportType: 'http' }
    const built = buildFirstAgentRequest({
      name: 'cto', displayName: '', model: 'sonnet', providerSelection: baseSelection,
      setupStatus: { ...disconnected, playwrightAvailable },
      template: {
        ...sampleTemplate,
        tools: [...sampleTemplate.tools!, { toolName: playwrightTool }],
        mcpEndpoints: [...sampleTemplate.mcpEndpoints!, playwright],
      },
    })
    assert.ok(built.ok)
    assert.deepEqual(built.body.tools, ['Read', 'mcp__fleet-memory__memory_search', ...(playwrightAvailable ? [playwrightTool] : [])])
    assert.deepEqual(built.body.mcpEndpoints, [sampleTemplate.mcpEndpoints![0], ...(playwrightAvailable ? [playwright] : [])])
  }
})

test('first-agent polling waits for slow or failed refreshes and stops on cleanup', async ({ mock }) => {
  mock.timers.enable({ apis: ['setTimeout'] })
  let rejectFirst!: (reason: Error) => void
  const first = new Promise<void>((_, reject) => { rejectFirst = reject })
  let resolveSecond!: () => void
  const second = new Promise<void>(resolve => { resolveSecond = resolve })
  let calls = 0
  const stop = pollFirstAgent(() => ++calls === 1 ? first : second)
  try {
    mock.timers.tick(0)
    assert.equal(calls, 1)
    mock.timers.tick(10_000)
    assert.equal(calls, 1, 'a slow refresh must not overlap another')
    rejectFirst(new Error('unavailable'))
    await Promise.resolve()
    mock.timers.tick(1999)
    assert.equal(calls, 1)
    mock.timers.tick(1)
    assert.equal(calls, 2, 'retry two seconds after the failed refresh settles')
    stop()
    resolveSecond()
    await Promise.resolve()
    mock.timers.tick(10_000)
    assert.equal(calls, 2, 'cleanup must prevent a pending refresh from rescheduling')
  } finally {
    stop()
  }
})

test('first-agent polling cleanup cancels a scheduled poll', ({ mock }) => {
  mock.timers.enable({ apis: ['setTimeout'] })
  const refresh = mock.fn(async () => {})
  const stop = pollFirstAgent(refresh)
  stop()
  mock.timers.tick(10_000)
  assert.equal(refresh.mock.callCount(), 0)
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

test('cloud onboarding lists the shipped Phleet auth commands', () => {
  assert.deepEqual(CLOUD_PROVIDERS.map(provider => provider.authCommand), [
    'phleet auth claude', 'phleet auth codex', 'phleet auth gemini',
  ])
})

// #791: the Co-CTO is assigned the projects imported in Step 2.
const launch = (names?: { active?: readonly string[]; archived?: readonly string[] } | null, template: CtoTemplateShape = sampleTemplate) => {
  const built = buildFirstAgentRequest({
    name: 'cto', displayName: 'CTO', model: 'sonnet', providerSelection: baseSelection,
    template, setupStatus: disconnected, activeProjects: names?.active, archivedProjects: names?.archived,
  })
  assert.equal(built.ok, true)
  return built.ok ? built.body.projects : null
}

test('launch assigns the template projects and every active project, each once and in order', () => {
  assert.deepEqual(launch({ active: ['web-app', ' Fleet ', '', 'api', 'web-app', 'WEB-APP'] }), ['fleet', 'web-app', 'api'])
})

test('archived projects are never assigned, not even the template default; other answers are no list', () => {
  const catalog = {
    projects: [
      { name: 'web-app', isActive: true },
      { name: 'old-site', isActive: false },
      { name: 'api', isActive: true },
    ],
    repositories: [], agents: [],
  }
  assert.deepEqual(catalogProjectNames(catalog), { active: ['web-app', 'api'], archived: ['old-site'] })
  assert.deepEqual(launch(catalogProjectNames(catalog)), ['fleet', 'web-app', 'api'])
  // The catalog marks the template's default archived: it is left out.
  const fleetArchived = catalogProjectNames({ projects: [{ name: 'fleet', isActive: false }, { name: 'web-app', isActive: true }] })
  assert.deepEqual(launch(fleetArchived), ['web-app'])
  assert.deepEqual(launch(catalogProjectNames({ projects: [{ name: 'Fleet', isActive: false }] })), [])
  assert.equal(catalogProjectNames([]), null)
  assert.equal(catalogProjectNames(null), null)
  assert.equal(catalogProjectNames({ error: 'Unavailable' }), null)
})

test('without a catalog (none read, or the read failed) the template default stands', () => {
  assert.deepEqual(launch(), ['fleet'])
  assert.deepEqual(launch(null), ['fleet'])
  assert.deepEqual(launch({ active: [] }), ['fleet'])
  assert.deepEqual(launch(undefined, { ...sampleTemplate, projects: undefined }), ['fleet'])
  assert.deepEqual(launch({ active: ['web-app'] }, { ...sampleTemplate, projects: ['ops'] }), ['ops', 'web-app'])
})
