import { test, expect, type Page } from '@playwright/test'
import { readFileSync } from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { answer } from './tourFixtures'

// The README and phleet.org screenshots in .github/assets (#743), drawn from the real app with
// public demo data only: agents cto, builder, reviewer and ops, the repository acme/app, public
// model names. Run with `npm run capture:readme`, then look at both pictures before committing.

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..', '..')
const assets = path.join(root, '.github', 'assets')
const minutesAgo = (m: number) => new Date(Date.now() - m * 60_000).toISOString()
const minutesFromNow = (m: number) => new Date(Date.now() + m * 60_000).toISOString()
const REPO = 'acme/app'

const agent = (over: Record<string, unknown>) => ({
  agentName: 'agent', displayName: null, shortName: null, model: 'claude-opus-5-5', role: 'developer',
  currentTask: null, currentTaskId: null, reportedStatus: 'idle', effectiveStatus: 'idle',
  lastSeen: minutesAgo(0), version: '1.42.0', queuedCount: 0, priorityQueuedCount: 0, queuedMessages: [],
  backgroundTasks: [], containerName: 'fleet-agent', containerStartedAt: minutesAgo(600), hostPort: null,
  journal: null, ...over,
})

const agents = [
  agent({ agentName: 'cto', role: 'co-cto', effectiveStatus: 'busy', reportedStatus: 'busy', containerName: 'fleet-cto',
    currentTask: `Reviewing the design for ${REPO}#42: rate limits for the public API`, currentTaskId: 't-1',
    queuedCount: 1, queuedMessages: [{ preview: 'Workflow callback: consensus review finished', source: 'temporal', queuedAt: minutesAgo(1) }] }),
  agent({ agentName: 'builder', role: 'developer', model: 'gpt-5.5-codex', effectiveStatus: 'busy', reportedStatus: 'busy',
    containerName: 'fleet-builder', currentTask: `Implementing PR #57 in ${REPO}: paginate the orders endpoint`, currentTaskId: 't-2' }),
  agent({ agentName: 'reviewer', role: 'reviewer', model: 'claude-sonnet-5-5', containerName: 'fleet-reviewer' }),
  agent({ agentName: 'ops', role: 'ops', model: 'claude-haiku-5-5', containerName: 'fleet-ops' }),
]

const run = (over: Record<string, unknown>) => ({
  workflowId: 'wf', runId: 'run-1', workflowType: 'UwePrImplementationWorkflow', namespace: 'fleet', taskQueue: 'fleet',
  status: 'Running', startTime: minutesAgo(90), closeTime: null, issueNumber: null, prNumber: null, repo: REPO,
  docPrs: null, phase: null, gateRef: null, ...over,
})

const workflows = [
  run({ workflowId: 'pr-impl-57', runId: 'r-57', prNumber: 57, issueNumber: 51, phase: 'merge-approval', gateRef: 'g-57', startTime: minutesAgo(140) }),
  run({ workflowId: 'design-42', runId: 'r-42', workflowType: 'UweDesignWorkflow', issueNumber: 42, phase: 'design-approval', gateRef: 'g-42', startTime: minutesAgo(48) }),
  run({ workflowId: 'consensus-57', runId: 'r-c57', workflowType: 'UweConsensusReviewWorkflow', prNumber: 57, phase: 'review-round-1', startTime: minutesAgo(9),
    parentWorkflowId: 'pr-impl-57', parentRunId: 'r-57' }),
]

const window_ = (kind: string, usedPercent: number, resetInMinutes: number) =>
  ({ kind, usedPercent, resetsAt: minutesFromNow(resetInMinutes) })

const quotas = [
  { provider: 'claude', status: 'ok', plan: null, observedAt: minutesAgo(2),
    windows: [window_('five_hour', 38, 134), window_('seven_day', 21, 6 * 1440 + 380)] },
  { provider: 'codex', status: 'ok', plan: 'pro', observedAt: minutesAgo(1),
    windows: [window_('five_hour', 27, 182), window_('seven_day', 44, 5 * 1440 + 60)] },
  { provider: 'gemini', status: 'ok', plan: null, observedAt: minutesAgo(4),
    windows: [window_('five_hour', 12, 280), window_('seven_day', 30, 6 * 1440 + 120)] },
]

/** 24h usage by model, as `/api/usage` answers for one metric. */
function usage(metric: string) {
  const group = (agentName: string, provider: string, model: string, input: number, output: number, turns: number) => ({
    agent: agentName, provider, model, reported_value: String(metric === 'input_tokens' ? input : output),
    eligible_turns: turns, measured_turns: turns, reset_excluded: 0, buckets: [],
  })
  const groups = [
    group('cto', 'claude', 'claude-opus-5-5', 2_400_000, 86_000, 18),
    group('reviewer', 'claude', 'claude-sonnet-5-5', 1_100_000, 41_000, 9),
    group('ops', 'claude', 'claude-haiku-5-5', 310_000, 12_000, 6),
    group('builder', 'codex', 'gpt-5.5-codex', 3_200_000, 120_000, 14),
  ]
  return { from: minutesAgo(1440), to: minutesAgo(0), metric, bucket_seconds: 3600,
    matched_groups: groups.length, groups_shown: groups.length, truncated: false, groups }
}

const connected = { connected: true, expired: false, expiresAt: minutesFromNow(60 * 24 * 30) }

const seed = JSON.parse(readFileSync(path.join(root, 'seed.example.json'), 'utf8')) as
  { workflowDefinitions: Array<{ name: string; namespace: string; taskQueue: string; description: string; definition: unknown }> }
// Small enough to read whole: a delegate, a review loop, a branch and its breaks.
const design = seed.workflowDefinitions.find(d => d.name === 'MemoryStoreRequestWorkflow')!
const definitions = seed.workflowDefinitions.map((d, i) => ({
  name: d.name, namespace: d.namespace, taskQueue: d.taskQueue, version: 3 + i, isActive: true,
  description: d.description, updatedAt: minutesAgo(3000 + i * 600),
}))

const overrides: Record<string, unknown> = {
  '/api/agents': agents,
  '/api/workflows': workflows,
  '/api/workflows/completed': [],
  '/api/workflows/failures': [],
  '/api/setup/status': {
    telegram: { configured: true, groupChatEnabled: true }, gitHub: { configured: true }, usageEnabled: true,
    providers: { claude: connected, codex: connected, gemini: connected },
  },
  '/api/setup/providers/refresh': [],
  '/api/setup/providers/quota': quotas,
  '/api/chat/agents': { available: true, agents: [{ agentName: 'cto', displayName: null }] },
  '/api/comms/journal/status': { status: 'available', schemaVersion: 7,
    observers: [{ observer: 'cto', messages: 1840, lastIngestAt: minutesAgo(1) }, { observer: 'builder', messages: 912, lastIngestAt: minutesAgo(4) }],
    rejectedSinceStart: {}, gc: { lastRunAt: minutesAgo(50), deletedSinceStart: { messages: 0, conversations: 0 }, failedSinceStart: 0 },
    ingest: { samples: 200, p50Ms: 4, p95Ms: 11 }, media: null },
  '/api/workflow-definitions': definitions,
  [`/api/workflow-definitions/${design.name}`]: {
    ...definitions.find(d => d.name === design.name), createdAt: minutesAgo(90000), createdBy: 'owner',
    definition: JSON.stringify(design.definition, null, 2), versions: [],
  },
}

async function open(page: Page, hash: string) {
  await page.route('**/*', route => {
    const host = new URL(route.request().url()).hostname
    return host === '127.0.0.1' || host === 'localhost' ? route.continue() : route.abort()
  })
  await page.routeWebSocket('**/ws**', () => { /* held open, silent */ })
  await page.routeWebSocket('**/v1/**', ws => { ws.send(JSON.stringify({ protocol: 'fleet.conversation.v1', kind: 'hello' })) })
  await page.route('**/v1/**', route => route.fulfill({ status: 503, json: {} }))
  await page.route('**/api/**', async route => {
    const url = new URL(route.request().url())
    if (route.request().method() !== 'GET') { await route.fulfill({ json: {} }); return }
    if (url.pathname === '/api/usage') { await route.fulfill({ json: usage(url.searchParams.get('metric') ?? 'output_tokens') }); return }
    const body = answer(url.pathname, overrides)
    if (body === undefined) await route.fulfill({ status: 404, json: {} })
    else await route.fulfill({ json: body })
  })
  await page.goto('/#' + hash)
  await expect(page.locator('.app-layout')).toBeVisible()
}

test('Agents with the provider cards', async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 1056 })
  await open(page, 'agents')
  const cards = page.getByRole('region', { name: 'AI providers' })
  await expect(cards.locator('.quota-row')).toHaveCount(6)
  await expect(cards.locator('.provider-card-model').first()).toBeVisible()
  await page.waitForLoadState('networkidle')
  await page.waitForTimeout(500)
  const height = await page.evaluate(() => document.documentElement.scrollHeight)
  await page.setViewportSize({ width: 1280, height: Math.max(1056, height) })
  await page.waitForTimeout(200)
  await page.screenshot({ path: path.join(assets, 'phleet-dashboard.png') })
})

test('the visual workflow editor', async ({ page }) => {
  await page.setViewportSize({ width: 1600, height: 800 })
  await open(page, 'wf-definitions')
  await page.locator('.instr-row', { has: page.locator('.instr-name', { hasText: new RegExp(`^${design.name}$`) }) }).locator('.wfe-row-edit-btn').click()
  const overlay = page.locator('.wfe-overlay')
  await expect(overlay).toBeVisible()
  await page.waitForLoadState('networkidle')
  // The whole workflow in view, without the minimap, and a delegate open in the inspector.
  await overlay.getByRole('button', { name: 'Toggle minimap' }).click()
  await overlay.locator('.react-flow__node', { hasText: 'Delegate' }).first().click()
  await overlay.getByRole('button', { name: 'Fit view' }).click()
  await page.waitForTimeout(800)
  await page.screenshot({ path: path.join(assets, 'phleet-workflow-editor.jpg'), type: 'jpeg', quality: 90 })
})
