import type { CodexLocalServer, McpEndpointEntry } from './types'
import { ensureOk, type Fetcher } from './apiClient.ts'
import { PROVIDER_DEFAULT_MODEL } from './constants.ts'
import { composeCodexLocalModel, localModelSaveBody } from './localModel.ts'

// Pure state & payload builders for the First-Run Setup Wizard.
// Kept free of JSX and `import.meta.env` so `node --test` can run it.

export interface ProviderAuthStatus {
  connected: boolean
  expired: boolean
  expiresAt: string | null
}

/** A named credential profile's login (#817), beside the provider's default. */
export interface CredentialProfileStatus extends ProviderAuthStatus {
  provider: CloudProvider
  profile: string
}

export interface ProvidersStatus {
  claude: ProviderAuthStatus
  codex: ProviderAuthStatus
  gemini: ProviderAuthStatus
  profiles?: CredentialProfileStatus[] | null
}

const RESERVED_PROFILES = ['default', 'global', 'none', 'host']

/** Why `slug` cannot name a credential profile (#817), or null. Mirrors the orchestrator's rule. */
export function credentialProfileError(slug: string): string | null {
  if (!/^[a-z0-9][a-z0-9_-]{0,31}$/.test(slug)) return 'Use lowercase letters, digits, "-" and "_" (at most 32, starting with a letter or digit).'
  if (RESERVED_PROFILES.includes(slug)) return `"${slug}" is reserved.`
  return null
}

/** The named credential profiles of one provider, or of every provider. */
export function credentialProfilesOf(status: SetupStatus | null, provider?: CloudProvider): CredentialProfileStatus[] {
  return (status?.providers?.profiles ?? []).filter(p => !provider || p.provider === provider)
}

export interface SetupStatus {
  /** serviceRunning: whether fleet-telegram answers, once its tokens are saved (#804). */
  telegram: { configured: boolean; groupChatEnabled: boolean; serviceRunning?: boolean | null }
  gitHub: { configured: boolean }
  chatAvailable?: boolean
  usageEnabled?: boolean
  playwrightAvailable?: boolean
  providers?: ProvidersStatus | null
}

export type CloudProvider = 'claude' | 'codex' | 'gemini'
export type WizardProviderChoice = CloudProvider | 'local'
export type LocalHarness = 'claude' | 'codex'

export const CLOUD_PROVIDERS: readonly {
  id: CloudProvider
  label: string
  subtitle: string
  authCommand: string
}[] = [
  {
    id: 'claude',
    label: 'Claude (Anthropic)',
    subtitle: 'Claude Pro / Max subscription',
    authCommand: 'phleet auth claude',
  },
  {
    id: 'codex',
    label: 'Codex (OpenAI)',
    subtitle: 'ChatGPT Plus / Pro subscription',
    authCommand: 'phleet auth codex',
  },
  {
    id: 'gemini',
    label: 'Gemini (Google)',
    subtitle: 'Google AI subscription via Antigravity CLI',
    authCommand: 'phleet auth gemini',
  },
]

export const WIZARD_DISMISSED_KEY = 'fleet.setup.wizardDismissed'

export const WELCOME_GREETING_PROMPT =
  'Hi! I just finished setting up Phleet. Briefly introduce yourself and let me know what you can help me with.'

/** Refresh immediately, then leave two seconds between a settled request and the next poll. */
export function pollFirstAgent(refresh: () => Promise<unknown>): () => void {
  let stopped = false
  let timer = setTimeout(poll, 0)

  async function poll() {
    try { await refresh() }
    catch { /* A transient failure should not stop the next poll. */ }
    if (!stopped) timer = setTimeout(poll, 2000)
  }

  return () => {
    stopped = true
    clearTimeout(timer)
  }
}

export function providerAuthOf(status: SetupStatus | null, provider: CloudProvider): ProviderAuthStatus {
  return status?.providers?.[provider] ?? { connected: false, expired: false, expiresAt: null }
}

export function isCloudProviderReady(status: SetupStatus | null, provider: CloudProvider): boolean {
  const auth = providerAuthOf(status, provider)
  return auth.connected && !auth.expired
}

export function connectedCloudProviders(status: SetupStatus | null): CloudProvider[] {
  return CLOUD_PROVIDERS.map(p => p.id).filter(id => isCloudProviderReady(status, id))
}

export function defaultWizardProvider(status: SetupStatus | null): WizardProviderChoice {
  return connectedCloudProviders(status)[0] ?? 'claude'
}

export function shouldShowSetupWizard(args: {
  agentsLoaded: boolean
  agentCount: number
  dismissed: boolean
  active?: boolean
}): boolean {
  return !args.dismissed && (args.active === true || (args.agentsLoaded && args.agentCount === 0))
}

export interface WizardProviderSelection {
  choice: WizardProviderChoice
  localHarness: LocalHarness
  localServer: CodexLocalServer
  localBaseUrl: string
  localModelTag: string
  contextWindow: string
}

export function validateProviderSelection(
  selection: WizardProviderSelection,
  status: SetupStatus | null,
): { ok: true } | { ok: false; error: string } {
  if (selection.choice !== 'local') {
    const auth = providerAuthOf(status, selection.choice)
    if (!auth.connected) {
      const meta = CLOUD_PROVIDERS.find(p => p.id === selection.choice)!
      return { ok: false, error: `Sign in with \`${meta.authCommand}\` and copy the credentials to connect ${meta.label}.` }
    }
    if (auth.expired) {
      const meta = CLOUD_PROVIDERS.find(p => p.id === selection.choice)!
      return { ok: false, error: `Credentials expired. Sign in with \`${meta.authCommand}\` and copy the refreshed credentials.` }
    }
    return { ok: true }
  }

  const tag = selection.localModelTag.trim()
  const storedModel = selection.localHarness === 'codex' && tag !== ''
    ? composeCodexLocalModel(selection.localServer, tag)
    : tag
  const checked = localModelSaveBody({
    provider: selection.localHarness,
    model: storedModel,
    effort: '',
    localMode: true,
    localServer: selection.localServer,
    localBaseUrl: selection.localBaseUrl,
    contextWindow: selection.contextWindow,
    envRefs: '',
  })
  return checked.ok ? { ok: true } : checked
}

export interface CtoTemplateShape {
  memoryLimitMb?: number
  permissionMode?: string
  maxTurns?: number
  workDir?: string
  proactiveIntervalMinutes?: number
  groupListenMode?: string
  groupDebounceSeconds?: number
  showStats?: boolean
  prefixMessages?: boolean
  formattingMode?: number
  suppressToolMessages?: boolean
  telegramSendOnly?: boolean
  autoMemoryEnabled?: boolean
  tools?: { toolName: string; isEnabled?: boolean }[]
  projects?: string[]
  networks?: string[]
  envRefs?: string[]
  mcpEndpoints?: McpEndpointEntry[]
  instructions?: { name: string; loadOrder: number }[]
}

export function isCtoTemplate(template: CtoTemplateShape | null): template is CtoTemplateShape &
  Required<Pick<CtoTemplateShape, 'tools' | 'mcpEndpoints' | 'instructions'>> {
  return !!template && Array.isArray(template.tools) && Array.isArray(template.mcpEndpoints)
    && Array.isArray(template.instructions) && template.instructions.length > 0
}

export interface FirstAgentInput {
  name: string
  displayName: string
  model: string
  providerSelection: WizardProviderSelection
  template: CtoTemplateShape | null
  setupStatus: SetupStatus | null
  /** The active projects, e.g. those imported in Step 2; the Co-CTO is assigned each of them (#791). */
  activeProjects?: readonly string[]
  /** The archived projects: never assigned, not even as a template default. */
  archivedProjects?: readonly string[]
}

/**
 * The Co-CTO's projects (#791): the template's (or <code>fleet</code>), then every active project, each
 * once, without the archived ones. Names are compared trimmed and case-insensitively, as the
 * orchestrator stores them.
 */
export function firstAgentProjects(
  template: CtoTemplateShape | null, activeProjects: readonly string[] = [], archivedProjects: readonly string[] = [],
): string[] {
  const seen = new Set(archivedProjects.map(name => name.trim().toLowerCase()))
  const projects: string[] = []
  for (const raw of [...(template?.projects ?? ['fleet']), ...activeProjects]) {
    const name = raw.trim()
    if (!name || seen.has(name.toLowerCase())) continue
    seen.add(name.toLowerCase())
    projects.push(name)
  }
  return projects
}

export interface ProjectNames { active: string[]; archived: string[] }

/** The active and the archived project names in a <code>GET /api/projects</code> answer; null for any other answer. */
export function catalogProjectNames(answer: unknown): ProjectNames | null {
  const projects = (answer as { projects?: unknown } | null)?.projects
  if (!Array.isArray(projects)) return null
  const named = projects.filter((p): p is { name: string; isActive?: unknown } => typeof p?.name === 'string')
  return {
    active: named.filter(p => p.isActive === true).map(p => p.name),
    archived: named.filter(p => p.isActive === false).map(p => p.name),
  }
}

export type FirstAgentBuild =
  | {
      ok: true
      agentName: string
      body: Record<string, unknown>
    }
  | { ok: false; error: string }

const AGENT_NAME_RE = /^[a-z0-9][a-z0-9_-]{0,63}$/

export function buildFirstAgentRequest(input: FirstAgentInput): FirstAgentBuild {
  const t = input.template
  if (!isCtoTemplate(t)) {
    return { ok: false, error: "Could not load the Co-CTO template." }
  }
  const agentName = input.name.trim().toLowerCase()
  if (!agentName) return { ok: false, error: 'Agent name is required.' }
  if (!AGENT_NAME_RE.test(agentName)) {
    return { ok: false, error: 'Use lowercase letters, numbers, hyphens, or underscores.' }
  }

  const sel = input.providerSelection
  const isLocal = sel.choice === 'local'
  const provider = isLocal ? sel.localHarness : sel.choice

  let model = input.model.trim() || PROVIDER_DEFAULT_MODEL[provider] || ''
  let localBaseUrl = ''
  let contextWindow = 0

  if (isLocal) {
    const tag = sel.localModelTag.trim()
    const storedModel = sel.localHarness === 'codex' && tag !== ''
      ? composeCodexLocalModel(sel.localServer, tag)
      : tag
    const checked = localModelSaveBody({
      provider: sel.localHarness,
      model: storedModel,
      effort: '',
      localMode: true,
      localServer: sel.localServer,
      localBaseUrl: sel.localBaseUrl,
      contextWindow: sel.contextWindow,
      envRefs: '',
    })
    if (!checked.ok) return checked
    model = checked.body.model
    localBaseUrl = checked.body.localBaseUrl
    contextWindow = checked.body.contextWindow
  } else if (!model) {
    return { ok: false, error: 'Choose a model.' }
  }

  const telegramOk = input.setupStatus?.telegram.configured === true
  const playwrightOk = input.setupStatus?.playwrightAvailable === true
  const tools = t.tools.filter(({ toolName, isEnabled }) => isEnabled !== false &&
    (telegramOk || !toolName.startsWith('mcp__fleet-telegram__')) &&
    (playwrightOk || !toolName.startsWith('mcp__fleet-playwright__'))
  ).map(x => x.toolName)
  const mcpEndpoints = t.mcpEndpoints.filter(({ mcpName }) =>
    (telegramOk || mcpName !== 'fleet-telegram') && (playwrightOk || mcpName !== 'fleet-playwright')
  ).map(e => ({ mcpName: e.mcpName, url: e.url, transportType: e.transportType }))

  const rawEnvRefs = t?.envRefs ?? []
  const envRefs = rawEnvRefs.filter(key => {
    const upper = key.toUpperCase()
    if (!telegramOk && upper.startsWith('TELEGRAM_') && upper.endsWith('_BOT_TOKEN')) return false
    if (/^(GH_TOKEN|GITHUB_TOKEN|GITHUB_APP_(ID|PEM)(_OVERRIDE)?)$/.test(upper)) return false
    return true
  })

  const body: Record<string, unknown> = {
    name: agentName,
    displayName: input.displayName.trim() || agentName,
    role: 'co-cto',
    model,
    provider,
    containerName: `fleet-${agentName}`,
    memoryLimitMb: t?.memoryLimitMb ?? 4096,
    isEnabled: true,
    permissionMode: t?.permissionMode ?? 'acceptEdits',
    maxTurns: t?.maxTurns ?? 50,
    workDir: t?.workDir ?? '/workspace',
    proactiveIntervalMinutes: t?.proactiveIntervalMinutes ?? 60,
    groupListenMode: t?.groupListenMode ?? 'all',
    groupDebounceSeconds: t?.groupDebounceSeconds ?? 15,
    showStats: t?.showStats ?? false,
    prefixMessages: t?.prefixMessages ?? false,
    formattingMode: t?.formattingMode ?? 0,
    suppressToolMessages: t?.suppressToolMessages ?? false,
    telegramSendOnly: t?.telegramSendOnly ?? false,
    autoMemoryEnabled: t?.autoMemoryEnabled ?? true,
    tools,
    projects: firstAgentProjects(t, input.activeProjects, input.archivedProjects),
    networks: t?.networks ?? ['fleet-net'],
    envRefs,
    mcpEndpoints,
    instructions: t.instructions.map(i => ({ instructionName: i.name, loadOrder: i.loadOrder })),
    provision: true,
  }

  if (isLocal) {
    if (localBaseUrl !== '') body.localBaseUrl = localBaseUrl
    if (contextWindow !== 0) body.contextWindow = contextWindow
  }

  return { ok: true, agentName, body }
}

export async function launchFirstAgent(fetcher: Fetcher, built: Extract<FirstAgentBuild, { ok: true }>) {
  const response = await ensureOk(await fetcher('/api/agents', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(built.body),
  }))
  if (response.status !== 207) return { agentName: built.agentName, bootError: null }

  // A 207 means the row was saved. Never offer another create, even if the body is unreadable.
  const answer: { agentName?: string; message?: string } | null =
    await response.text().then(text => JSON.parse(text)).catch(() => null)
  return {
    agentName: answer?.agentName || built.agentName,
    bootError: answer?.message || 'The agent was saved, but provisioning failed.',
  }
}
