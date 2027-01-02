import { test, expect, type Locator, type Page } from '@playwright/test'
import { FakeFleet, EDITED_DEFINITION, activityCard, configOf, versioned } from './support/fakeFleet'
import { HANDBOOK_VERSIONS, RELEASE_VERSIONS, largeDefinition } from '../src/fixtures/versionFixtures'
import { FakeChat, PIXEL } from './support/fakeChat'
import { WELCOME_GREETING_PROMPT } from '../src/setupWizard'

// What the dashboard's views do, driven through the production App against a substituted
// orchestrator (tests/support/fakeFleet.ts). These pin behaviour, not structure: where the state
// lives is free to change, what a click sends and what the page then shows is not.

async function open(page: Page, hash: string, prepare?: (fleet: FakeFleet) => void, search = '') {
  const fleet = new FakeFleet()
  prepare?.(fleet)
  await fleet.install(page)
  await page.goto(`/${search}#${hash}`)
  await expect(page.locator('.sidenav-item-label', { hasText: 'Agents' })).toBeVisible()
  return fleet
}

const agentRow = (page: Page, name: string): Locator =>
  page.locator('.agent-row', { has: page.locator('.agent-row-name', { hasText: new RegExp(`^${name}$`) }) })
const rowByName = (page: Page, name: string): Locator =>
  page.locator('.instr-row', { has: page.locator('.instr-name', { hasText: new RegExp(`^${name}$`) }) })
const wfRow = (page: Page, type: string): Locator =>
  page.locator('.wf-row', { has: page.locator('.wf-type', { hasText: type }) })
const overflow = (row: Locator): Locator => row.locator('.agent-row-actions').getByTitle('More actions')
const navGroup = (page: Page, label: string): Locator =>
  page.getByRole('navigation', { name: 'Pages' }).getByRole('button', { name: new RegExp(`^${label}( needs attention)?$`) })
const navBadge = (page: Page, label: string): Locator =>
  page.locator('.sidenav-item', { has: page.locator('.sidenav-item-label', { hasText: new RegExp(`^${label}$`) }) }).locator('.sidenav-badge')

test('skills: show counts, version history and sync without discarding the draft', async ({ page }) => {
  const fleet = new FakeFleet()
  await fleet.install(page)
  let agents: string[] = []
  let archived = false
  await page.route('**/api/skills', route => route.fulfill({ json: [
    { name: 'review', description: 'Saved trigger', isActive: !archived, currentVersion: 2, totalVersions: 2,
      currentBytes: 14, agents },
  ] }))
  await page.route('**/api/skills/review', route => {
    if (route.request().method() === 'DELETE') {
      archived = true
      agents = []
      return route.fulfill({ json: { sync: [] } })
    }
    return route.fulfill({ json: {
      name: 'review', isActive: !archived, currentVersion: 2,
      versions: [
        { versionNumber: 2, description: 'Saved trigger', content: 'Saved playbook' },
        { versionNumber: 1, description: 'Old trigger', content: 'Old playbook' },
      ],
    } })
  })
  await page.route('**/api/agents/alpha/skills/review', route => {
    expect(route.request().method()).toBe('PUT')
    agents = ['alpha']
    return route.fulfill({ json: { sync: [{ agent: 'alpha', status: 'synced' }] } })
  })
  await page.goto('/#skills')
  await expect(navBadge(page, 'Skills')).toHaveText('1')
  const row = page.locator('.instr-row').filter({ has: page.getByRole('button', { name: 'review Saved trigger' }) })
  await expect(row).toContainText('14 B')
  await row.getByRole('button', { name: 'review Saved trigger' }).click()
  const trigger = row.getByLabel('Trigger', { exact: true })
  const playbook = row.getByLabel('Playbook Markdown')
  await expect(trigger).toHaveValue('Saved trigger')
  await trigger.fill('Unsaved trigger')
  await playbook.fill('Unsaved playbook')
  await row.getByRole('checkbox', { name: 'alpha' }).click()
  await expect(row.getByRole('checkbox', { name: 'alpha' })).toBeChecked()
  await expect(row.getByRole('status')).toContainText('alpha: Synced')
  await expect(row.getByTitle('alpha')).toHaveText('1 agent')
  await expect(trigger).toHaveValue('Unsaved trigger')
  await expect(playbook).toHaveValue('Unsaved playbook')
  await row.getByRole('button', { name: 'Revert' }).click()
  await expect(playbook).toHaveValue('Saved playbook')
  await row.getByRole('button', { name: /Compare.*v2/i }).click()
  await expect(page.getByRole('dialog')).toBeVisible()
  await page.keyboard.press('Escape')
  await row.getByRole('button', { name: 'archive', exact: true }).click()
  expect(archived).toBe(false)
  await row.getByRole('button', { name: 'confirm archive?' }).click()
  await expect(navBadge(page, 'Skills')).toHaveCount(0)
  await expect(row).toHaveCount(0)
  await page.getByRole('button', { name: 'Show archived (1)' }).click()
  await expect(row.getByLabel('Trigger', { exact: true })).toBeDisabled()
})

test('skills: create, edit and roll back with UTF-8 size validation', async ({ page }) => {
  const fleet = new FakeFleet()
  await fleet.install(page)
  const versions: { versionNumber: number; description: string; content: string }[] = []
  await page.route('**/api/skills', route => {
    if (route.request().method() === 'POST') {
      expect(route.request().postDataJSON()).toEqual({ name: 'review', description: 'First trigger', content: 'First playbook' })
      versions.unshift({ versionNumber: 1, description: 'First trigger', content: 'First playbook' })
      return route.fulfill({ status: 201, json: { name: 'review', version: 1 } })
    }
    return route.fulfill({ json: versions.length === 0 ? [] : [{
      name: 'review', description: versions[0].description, isActive: true, agents: [],
      currentVersion: versions.length, totalVersions: versions.length, currentBytes: versions[0].content.length,
    }] })
  })
  await page.route('**/api/skills/review', route => {
    if (route.request().method() === 'PATCH') {
      expect(route.request().postDataJSON()).toEqual({ description: 'Updated trigger', content: 'Updated playbook' })
      versions.unshift({ versionNumber: 2, ...route.request().postDataJSON() })
      return route.fulfill({ json: { version: 2, sync: [] } })
    }
    return route.fulfill({ json: { currentVersion: versions.length, versions } })
  })
  await page.route('**/api/skills/review/rollback', route => {
    expect(route.request().postDataJSON()).toEqual({ version: 1 })
    versions.unshift({ ...versions[1], versionNumber: 3 })
    return route.fulfill({ json: { version: 3, sync: [] } })
  })
  await page.goto('/#skills')
  await page.getByRole('button', { name: 'New skill' }).click()
  const create = page.getByRole('button', { name: 'Create', exact: true })
  await page.getByLabel('Slug').fill('Bad slug')
  const trigger = page.getByLabel('Trigger', { exact: true })
  const content = page.getByLabel('Playbook Markdown')
  await trigger.fill('First trigger')
  await expect(create).toBeDisabled()
  await page.getByLabel('Slug').fill('review')
  await content.fill('é'.repeat(32769))
  await expect(page.getByText('65,538 / 65,536 bytes')).toBeVisible()
  await expect(create).toBeDisabled()
  await content.fill('First playbook')
  await create.click()
  await expect(trigger).toHaveValue('First trigger')
  await trigger.fill('Updated trigger')
  await content.fill('Updated playbook')
  await page.getByRole('button', { name: 'Save', exact: true }).click()
  await expect(page.getByText('2 versions')).toBeVisible()
  await page.getByRole('button', { name: 'rollback', exact: true }).click()
  expect(versions).toHaveLength(2)
  await page.getByRole('button', { name: 'confirm rollback?' }).click()
  await expect(page.getByText('3 versions')).toBeVisible()
  await expect(content).toHaveValue('First playbook')
})

test('skills: agent config assigns and removes live without saving agent config', async ({ page }) => {
  const fleet = new FakeFleet()
  await fleet.install(page)
  let assigned = false
  const writes: string[] = []
  await page.route('**/api/skills', route => route.fulfill({ json: [
    { name: 'review', description: 'Review a patch', isActive: true, currentVersion: 1,
      totalVersions: 1, currentBytes: 0, agents: assigned ? ['alpha'] : [] },
    { name: 'old', description: 'Archived skill', isActive: false },
  ] }))
  await page.route('**/api/agents/alpha/skills', route => route.fulfill({
    json: { assigned: assigned ? ['review'] : [], status: 'rollout_required' },
  }))
  await page.route('**/api/agents/alpha/skills/review', route => {
    const method = route.request().method()
    writes.push(method)
    assigned = method === 'PUT'
    return route.fulfill({ json: { sync: [{ agent: 'alpha', status: assigned ? 'synced' : 'not_synced' }] } })
  })
  await page.goto('/#agents')
  const alpha = agentRow(page, 'alpha')
  await overflow(alpha).click()
  await alpha.locator('.agent-row-overflow').getByRole('button', { name: 'edit config' }).click()
  const dialog = page.getByRole('dialog')
  await dialog.getByRole('tab', { name: 'Skills', exact: true }).click()
  const panel = dialog.getByRole('tabpanel')
  await expect(panel.getByRole('status')).toHaveText('Rollout required')
  await expect(panel.getByText('Review a patch')).toBeVisible()
  await expect(panel.getByText('Archived skill')).toHaveCount(0)
  const checkbox = panel.getByRole('checkbox', { name: 'review' })
  await checkbox.click()
  await expect(checkbox).toBeChecked()
  await expect(panel.getByRole('status')).toHaveText('Synced')
  await checkbox.click()
  await expect(checkbox).not.toBeChecked()
  await expect(panel.getByRole('status')).toHaveText('Not synced')
  expect(writes).toEqual(['PUT', 'DELETE'])
  expect(fleet.writes('PUT', '/api/agents/alpha/config')).toHaveLength(0)
})

// ── Every view, from its hash route ─────────────────────────────────────────────────────────────

const VIEWS: { hash: string; shows: (page: Page) => Locator }[] = [
  { hash: 'agents', shows: p => agentRow(p, 'alpha') },
  { hash: 'activity', shows: p => p.getByRole('button', { name: 'Live stream', pressed: true }) },
  { hash: 'workflows', shows: p => p.locator('.attention-card', { hasText: 'ReviewWorkflow' }) },
  { hash: 'chat', shows: p => p.locator('.app-main--chat') },
  { hash: 'instructions', shows: p => rowByName(p, 'base') },
  { hash: 'project-contexts', shows: p => rowByName(p, 'fleet') },
  { hash: 'output-styles', shows: p => p.locator('.view-page-title', { hasText: 'Output Styles' }) },
  { hash: 'wf-definitions', shows: p => rowByName(p, 'ReviewWorkflow') },
  { hash: 'schedules', shows: p => p.getByText('nightly-review') },
  { hash: 'namespaces', shows: p => p.locator('.view-page-title', { hasText: 'Namespaces' }) },
  { hash: 'repositories', shows: p => p.getByText('fleet-repo').first() },
  { hash: 'credentials', shows: p => p.locator('.cred-view .view-title', { hasText: 'Credentials' }) },
  { hash: 'memory', shows: p => p.locator('.app-main--memory') },
  { hash: 'alerts', shows: p => p.getByText('No active alerts.') },
  { hash: 'usage', shows: p => p.locator('.view-page-title', { hasText: 'Usage' }) },
]

for (const view of VIEWS) {
  test(`#${view.hash} loads its view`, async ({ page }) => {
    await open(page, view.hash)
    await expect(view.shows(page)).toBeVisible()
    // No view may fall through to the error boundary on the data it is given.
    await expect(page.getByText('The page hit an error and stopped drawing.')).toHaveCount(0)
  })
}

test('the sidenav switches views, keeps the hash in step and counts what was loaded', async ({ page }) => {
  await open(page, 'agents')
  await expect(navBadge(page, 'Agents')).toHaveText('3')
  await expect(navBadge(page, 'Instructions')).toHaveText('3')
  await expect(navBadge(page, 'Projects')).toHaveText('2')
  await expect(navBadge(page, 'Output Styles')).toHaveText('1')
  await expect(navBadge(page, 'Namespaces')).toHaveText('2')
  // One workflow waits on a signal, so the badge counts attention, not the two that run.
  await expect(navBadge(page, 'Workflows')).toHaveText('1')
  await navGroup(page, 'Knowledge').click()
  await page.locator('.sidenav-item-label', { hasText: 'Instructions' }).click()
  await expect(rowByName(page, 'base')).toBeVisible()
  expect(new URL(page.url()).hash).toBe('#instructions')
  await page.evaluate(() => { window.location.hash = '#project-contexts' })
  await expect(rowByName(page, 'fleet')).toBeVisible()
})

test('the sidenav folds its secondary groups, opens the one in use and remembers those opened by hand', async ({ page }) => {
  const item = (label: string) => page.locator('.sidenav-item', { hasText: label })
  await open(page, 'agents')
  for (const label of ['Knowledge', 'Automation', 'Settings']) await expect(navGroup(page, label)).toHaveAttribute('aria-expanded', 'false')
  await expect(item('Memory')).toBeHidden()

  await navGroup(page, 'Knowledge').press('Enter')
  await expect(item('Memory')).toBeVisible()
  await page.reload()
  await expect(item('Memory')).toBeVisible()
  await navGroup(page, 'Knowledge').click()
  await expect(item('Memory')).toBeHidden()
  await page.reload()
  await expect(item('Agents')).toBeVisible()
  await expect(item('Memory')).toBeHidden()

  // A link opens the group of its page; folding it by hand lasts until another page is shown.
  await page.evaluate(() => { window.location.hash = '#wf-definitions' })
  await expect(item('Definitions')).toHaveAttribute('aria-current', 'page')
  await expect(item('Definitions')).toBeVisible()
  await navGroup(page, 'Automation').click()
  await expect(item('Definitions')).toBeHidden()
  await page.evaluate(() => { window.location.hash = '#schedules' })
  await expect(item('Schedules')).toBeVisible()
  await item('Agents').click()
  await expect(item('Schedules')).toBeHidden()
})

for (const keepWired of [true, false]) {
  test(`Telegram edits reuse saved tokens; Co-CTO wiring preselected (keep checked: ${keepWired})`, async ({ page }) => {
    const fleet = await open(page, 'credentials', fixture => { fixture.agents[0].role = 'co-cto' })
    const card = page.locator('.cred-card', { has: page.getByText('Telegram', { exact: true }) })
    await card.getByRole('button', { name: 'Update' }).click()
    const modal = page.locator('.config-modal')
    await expect(modal.getByPlaceholder('Keep current •••abcd')).toHaveValue('')
    await expect(modal.getByText(/notifier|group/i)).toHaveCount(0)
    await expect(modal.getByPlaceholder('123456789', { exact: true })).toHaveValue('1002')

    const wiring = modal.getByRole('checkbox', { name: 'Add Telegram settings to alpha and reprovision it' })
    await expect(wiring).toBeVisible()
    await expect(wiring).toBeChecked()
    if (!keepWired) await wiring.uncheck()
    await modal.getByRole('button', { name: 'Test connection' }).click()
    await modal.getByRole('button', { name: 'Save changes' }).click()
    await expect(modal).toHaveCount(0)
    for (const path of ['validate', 'save']) {
      const writes = fleet.writes('POST', `/api/setup/telegram/${path}`)
      expect(writes.map(w => w.body)).toEqual([{ userId: '1002' }])
    }
    const agentWrites = fleet.calls.filter(call => call.path.startsWith('/api/agents/'))
    expect(agentWrites.map(call => call.path)).toEqual(keepWired ? [
      '/api/agents/alpha/config', '/api/agents/alpha/reprovision',
    ] : [])
    if (keepWired) expect(agentWrites[0].body).toEqual({
      envRefs: ['GH_TOKEN', 'TELEGRAM_CTO_BOT_TOKEN'], telegramUsers: [1001, 1002],
    })
  })
}

test('Telegram save does not reprovision Co-CTO when already wired (offerWiring is false)', async ({ page }) => {
  const fleet = await open(page, 'credentials', fixture => {
    fixture.agents[0].role = 'co-cto'
    fixture.configs.alpha = {
      ...configOf('alpha'),
      envRefs: ['GH_TOKEN', 'TELEGRAM_CTO_BOT_TOKEN'],
      telegramUsers: [1001, 1002],
    }
  })
  const card = page.locator('.cred-card', { has: page.getByText('Telegram', { exact: true }) })
  await card.getByRole('button', { name: 'Update' }).click()
  const modal = page.locator('.config-modal')
  await modal.getByRole('button', { name: 'Test connection' }).click()
  await expect(modal.getByRole('checkbox', { name: 'Add Telegram settings to alpha and reprovision it' })).toHaveCount(0)
  await modal.getByRole('button', { name: 'Save changes' }).click()
  await expect(modal).toHaveCount(0)
  expect(fleet.writes('POST', '/api/setup/telegram/save')).toHaveLength(1)
  expect(fleet.calls.filter(call => call.path.startsWith('/api/agents/'))).toHaveLength(0)
})

test('Telegram save stays disabled while Co-CTO check is pending and does not reprovision if check fails', async ({ page }) => {
  let releaseConfig!: () => void
  const configPending = new Promise<void>(resolve => { releaseConfig = resolve })
  const fleet = await open(page, 'credentials', fixture => { fixture.agents[0].role = 'co-cto' })
  await page.route('**/api/agents/alpha/config', async route => {
    await configPending
    await route.fulfill({ status: 500, contentType: 'application/json', body: JSON.stringify({ error: 'boom' }) })
  })
  const card = page.locator('.cred-card', { has: page.getByText('Telegram', { exact: true }) })
  await card.getByRole('button', { name: 'Update' }).click()
  const modal = page.locator('.config-modal')
  await modal.getByRole('button', { name: 'Test connection' }).click()
  const saveBtn = modal.getByRole('button', { name: 'Save changes' })
  await expect(saveBtn).toBeDisabled()
  await expect(modal.getByRole('checkbox', { name: /Add Telegram settings/ })).toHaveCount(0)

  releaseConfig()
  await expect(saveBtn).toBeEnabled()
  await saveBtn.click()
  await expect(modal).toHaveCount(0)
  expect(fleet.writes('POST', '/api/setup/telegram/save')).toHaveLength(1)
  expect(fleet.calls.filter(call => call.path.startsWith('/api/agents/'))).toHaveLength(0)
})

for (const conflict of [false, true]) {
  test(`Telegram pairing confirms unused bots and ${conflict ? 'falls back to manual on conflict' : 'fills the user ID without saving'}`, async ({ page }) => {
    const fleet = await open(page, 'credentials')
    const requests: unknown[] = []
    await page.route('**/api/setup/telegram/pairing', async route => {
      requests.push(route.request().postDataJSON())
      await route.fulfill({ json: { id: 'sample', botUsername: 'example_bot', privateUrl: 'https://t.me/example_bot?start=pair_example' } })
    })
    await page.route('**/api/setup/telegram/pairing/sample/poll', async route => {
      const body = route.request().postDataJSON()
      requests.push(body)
      if (conflict) await route.fulfill({ status: 409, json: { error: 'bot_in_use' } })
      else await route.fulfill({ json: { userId: '1234', displayName: 'Example owner' } })
    })
    await page.route('**/api/setup/telegram/pairing/sample', route => route.fulfill({ status: 204 }))
    await page.context().route('https://t.me/**', route => route.abort())
    const card = page.locator('.cred-card', { has: page.getByText('Telegram', { exact: true }) })
    await card.getByRole('button', { name: 'Update' }).click()
    const modal = page.locator('.config-modal')
    await modal.getByText('Advanced / manual setup', { exact: true }).click()
    const token = 'synthetic-bot-token'
    await modal.getByPlaceholder('Keep current •••abcd').fill(token)
    const verify = modal.getByRole('button', { name: 'Verify bot token' })
    await expect(verify).toBeDisabled()
    expect(requests).toEqual([])
    await modal.getByRole('checkbox', { name: 'I just created this bot and it is not in use.' }).check()
    await verify.click()
    await modal.getByRole('link', { name: /Open @example_bot/ }).click()
    if (conflict) {
      await expect(modal.getByRole('alert')).toContainText('This bot is already receiving updates')
      await expect(modal.getByPlaceholder('123456789', { exact: true })).toBeVisible()
      expect(requests).toEqual([{ ctoBotToken: token, confirmUnusedBot: true }, { stage: 'private' }])
    } else {
      await expect(modal.getByText('Example owner', { exact: true })).toBeVisible()
      expect(requests).toEqual([{ ctoBotToken: token, confirmUnusedBot: true }, { stage: 'private' }])
      expect(fleet.writes('POST', '/api/setup/telegram/save')).toHaveLength(0)
      await modal.getByRole('button', { name: 'Test connection' }).click()
      await modal.getByRole('button', { name: 'Save changes' }).click()
      await expect(modal).toHaveCount(0)
      expect(fleet.writes('POST', '/api/setup/telegram/save').map(w => w.body)).toEqual([
        { ctoBotToken: token, userId: '1234' },
      ])
    }
  })
}

// ── Agents ──────────────────────────────────────────────────────────────────────────────────────

test('agents: turned-off rows are optional, not idle, and revealed by global search', async ({ page }) => {
  await open(page, 'agents', fleet => {
    fleet.agents.push(
      { ...fleet.agents[0], agentName: 'parked', displayName: 'parked', effectiveStatus: 'not_provisioned' },
      { ...fleet.agents[0], agentName: 'late', displayName: 'late', effectiveStatus: 'stale' },
    )
  })
  const parked = agentRow(page, 'parked')
  const count = page.locator('.view-page-title .section-count')
  const summary = page.locator('.fleet-summary .pill')
  await expect(count).toHaveText('4')
  await expect(summary).toHaveText(['1 working', '1 idle', '1 stale', '1 offline'])
  await expect(agentRow(page, 'gamma')).toBeVisible()
  await expect(agentRow(page, 'late')).toBeVisible()
  await expect(parked).toHaveCount(0)

  await page.getByRole('button', { name: 'Show turned off (1)' }).click()
  await expect(parked).toBeVisible()
  await expect(count).toHaveText('5')
  await expect(summary).toHaveText(['1 working', '1 idle', '1 stale', '1 offline'])
  await page.getByRole('button', { name: 'Hide turned off (1)' }).click()
  await expect(parked).toHaveCount(0)

  await page.getByLabel('Global search').fill('parked')
  await page.locator('.header-search-result', { hasText: 'parked' }).click()
  await expect(parked).toHaveClass(/highlight-flash/)
  await expect(parked).not.toHaveClass(/highlight-flash/)
  await expect(parked).toBeVisible()
})

test('agents: expanding a row loads its task history', async ({ page }) => {
  await open(page, 'agents')
  const alpha = agentRow(page, 'alpha')
  await alpha.locator('.agent-row-summary').click()
  await expect(alpha.getByText('Recent Tasks')).toBeVisible()
  await expect(alpha.getByText('Wrote the release notes')).toBeVisible()
  await alpha.getByText('+1 more').click()
  await expect(alpha.getByText('Reviewed the migration')).toBeVisible()
  await alpha.locator('.agent-row-summary').click()
  await expect(alpha.getByText('Recent Tasks')).toHaveCount(0)
})

test('agents: restart asks first, cancel sends nothing, confirm sends one restart', async ({ page }) => {
  const fleet = await open(page, 'agents')
  const alpha = agentRow(page, 'alpha')
  await alpha.locator('.agent-row-actions').getByTitle('Restart').click()
  await expect(alpha.locator('.row-confirm')).toContainText('Restart alpha? This will interrupt any running task.')
  await alpha.locator('.row-confirm-cancel').click()
  await expect(alpha.locator('.row-confirm')).toHaveCount(0)
  expect(fleet.writes('POST', '/api/agents/alpha/restart')).toHaveLength(0)

  await alpha.locator('.agent-row-actions').getByTitle('Restart').click()
  await alpha.locator('.row-confirm-ok').click()
  await expect(alpha.locator('.row-feedback-success')).toHaveText('Restart triggered')
  expect(fleet.writes('POST', '/api/agents/alpha/restart')).toHaveLength(1)
})

test('agents: reprovision confirm sends it, and a refusal shows the server\'s reason', async ({ page }) => {
  const fleet = await open(page, 'agents')
  const alpha = agentRow(page, 'alpha')
  await alpha.locator('.agent-row-actions').getByTitle('Reprovision').click()
  await expect(alpha.locator('.row-confirm')).toContainText('Reprovision alpha? Container will be recreated.')
  await alpha.locator('.row-confirm-ok').click()
  await expect(alpha.locator('.row-feedback-success')).toHaveText('Reprovisioning...')
  expect(fleet.writes('POST', '/api/agents/alpha/reprovision')).toHaveLength(1)

  fleet.refuse['POST /api/agents/beta/reprovision'] = { status: 409, json: { error: 'secret_proxy_disabled' } }
  const beta = agentRow(page, 'beta')
  await beta.locator('.agent-row-actions').getByTitle('Reprovision').click()
  await beta.locator('.row-confirm-ok').click()
  await expect(beta.locator('.row-feedback-error')).toContainText('secret_proxy_disabled')
})

test('agents: reprovision resumes the session unless a new one is ticked, and asks afresh each time', async ({ page }) => {
  const fleet = await open(page, 'agents')
  const alpha = agentRow(page, 'alpha')
  const choice = alpha.locator('.row-confirm').getByRole('checkbox', { name: 'New session' })

  // The default: the question offers the choice unticked, and the request is the one it always was.
  await alpha.locator('.agent-row-actions').getByTitle('Reprovision').click()
  await expect(choice).not.toBeChecked()
  await expect(alpha.locator('.row-confirm .field-hint'))
    .toHaveText('A new session forgets the conversation. Changed instructions always start a new session.')
  await alpha.locator('.row-confirm-ok').click()
  await expect(alpha.locator('.row-feedback-success')).toHaveText('Reprovisioning...')
  expect(fleet.writes('POST', '/api/agents/alpha/reprovision').map(c => [c.query, c.body])).toEqual([['', null]])

  // Ticked and then cancelled sends nothing, and the next question is back at resume.
  const beta = agentRow(page, 'beta')
  const betaChoice = beta.locator('.row-confirm').getByRole('checkbox', { name: 'New session' })
  await beta.locator('.agent-row-actions').getByTitle('Reprovision').click()
  await betaChoice.check()
  await beta.locator('.row-confirm-cancel').click()
  expect(fleet.writes('POST', '/api/agents/beta/reprovision')).toHaveLength(0)
  await beta.locator('.agent-row-actions').getByTitle('Reprovision').click()
  await expect(betaChoice).not.toBeChecked()

  // Ticked and confirmed asks for a new session.
  await betaChoice.check()
  await beta.locator('.row-confirm-ok').click()
  await expect(beta.locator('.row-feedback-success')).toHaveText('Reprovisioning...')
  expect(fleet.writes('POST', '/api/agents/beta/reprovision').map(c => [c.query, c.body])).toEqual([['', { session: 'fresh' }]])
})

test('agents: cancelling a running task asks first', async ({ page }) => {
  const fleet = await open(page, 'agents')
  const beta = agentRow(page, 'beta')
  await expect(agentRow(page, 'alpha').locator('.agent-row-actions').getByTitle('Cancel task')).toBeDisabled()
  await beta.locator('.agent-row-actions').getByTitle('Cancel task').click()
  await expect(beta.locator('.row-confirm')).toContainText('Cancel all tasks on beta?')
  await beta.getByRole('button', { name: 'Cancel Tasks' }).click()
  await expect(beta.locator('.row-feedback-success')).toHaveText('Cancelled')
  expect(fleet.writes('POST', '/api/agents/beta/cancel')).toHaveLength(1)
})

test('agents: stop needs a second click, start does not', async ({ page }) => {
  const fleet = await open(page, 'agents')
  const alpha = agentRow(page, 'alpha')
  await overflow(alpha).click()
  await alpha.locator('.agent-row-overflow').getByRole('button', { name: 'Stop', exact: true }).click()
  expect(fleet.writes('POST', '/api/agents/alpha/stop')).toHaveLength(0)
  await overflow(alpha).click()
  await alpha.locator('.agent-row-overflow').getByRole('button', { name: 'confirm stop?' }).click()
  await expect(alpha.locator('.row-feedback-success')).toHaveText('Stopped')
  expect(fleet.writes('POST', '/api/agents/alpha/stop')).toHaveLength(1)

  const gamma = agentRow(page, 'gamma')
  await overflow(gamma).click()
  await gamma.locator('.agent-row-overflow').getByRole('button', { name: 'Start', exact: true }).click()
  await expect(gamma.locator('.row-feedback-success')).toHaveText('Started')
  expect(fleet.writes('POST', '/api/agents/gamma/start')).toHaveLength(1)
})

test('agents: delete asks first and the row goes once the server has dropped it', async ({ page }) => {
  const fleet = await open(page, 'agents')
  const alpha = agentRow(page, 'alpha')
  await overflow(alpha).click()
  await alpha.locator('.agent-row-overflow').getByRole('button', { name: 'Delete', exact: true }).click()
  await expect(alpha.locator('.row-confirm')).toContainText('Delete alpha? Container and DB record will be removed.')
  await alpha.locator('.row-confirm-delete-ok').click()
  await expect(alpha).toHaveCount(0)
  expect(fleet.writes('DELETE', '/api/agents/alpha')).toHaveLength(1)
  await expect(navBadge(page, 'Agents')).toHaveText('2')
})

test('agents: a ?delete= link arms the confirmation and ?name= opens a filled create dialog', async ({ page }) => {
  const fleet = await open(page, 'agents', undefined, '?delete=alpha')
  await expect(agentRow(page, 'alpha').locator('.row-confirm')).toContainText('Delete alpha?')
  expect(fleet.writes('DELETE', '/api/agents')).toHaveLength(0)

  await open(page, 'agents', undefined, '?name=zeta&role=qa')
  const dialog = page.locator('.create-agent-modal')
  await expect(dialog.getByPlaceholder('e.g. anew', { exact: true })).toHaveValue('zeta')
  await expect(dialog.getByPlaceholder('e.g. developer')).toHaveValue('qa')
})

test('agents: the config dialog loads, saves what was edited and reports it', async ({ page }) => {
  const fleet = await open(page, 'agents')
  const alpha = agentRow(page, 'alpha')
  await overflow(alpha).click()
  await alpha.locator('.agent-row-overflow').getByRole('button', { name: 'edit config' }).click()
  const dialog = page.locator('.config-modal-sectioned')
  await expect(dialog.locator('.config-modal-title')).toHaveText('Config — alpha')
  await expect(alpha).toHaveClass(/config-editing/)

  await dialog.getByRole('tab', { name: /Advanced/ }).click()
  const memory = dialog.locator('.config-field', { has: page.locator('label', { hasText: 'Memory (MB)' }) }).locator('input')
  await expect(memory).toHaveValue('4096')
  await memory.fill('8192')
  await dialog.getByRole('tab', { name: /Telegram/ }).click()
  await dialog.getByPlaceholder('comma-separated user IDs').fill('1001, 2002')
  await dialog.getByRole('button', { name: 'Save', exact: true }).click()
  await expect(dialog.locator('.config-feedback-success')).toHaveText('Saved')

  const put = fleet.writes('PUT', '/api/agents/alpha/config')
  expect(put).toHaveLength(1)
  expect(put[0].body).toMatchObject({ memoryLimitMb: 8192, model: 'sonnet', projects: ['fleet'], networks: ['fleet-net'] })
  // The allowlist is its own write: only the id that was added is sent.
  expect(fleet.writes('POST', '/api/agents/alpha/telegram-users').map(c => c.body)).toEqual([{ userId: 2002 }])
  expect(fleet.writes('POST', '/api/agents/alpha/reprovision')).toHaveLength(0)

  await dialog.getByTitle('Close').click()
  await expect(dialog).toHaveCount(0)
})

test('agents: manage all schedules loads and saves only changes without reprovision', async ({ page }) => {
  const fleet = await open(page, 'agents', f => { f.configs.alpha = { ...configOf('alpha'), manageAllSchedules: true } })
  const alpha = agentRow(page, 'alpha')
  await overflow(alpha).click()
  await alpha.locator('.agent-row-overflow').getByRole('button', { name: 'edit config' }).click()
  const dialog = page.locator('.config-modal-sectioned')
  await dialog.getByRole('tab', { name: /Advanced/ }).click()
  const toggle = dialog.getByRole('checkbox', { name: 'Manage all Temporal schedules' })
  await expect(toggle).toBeChecked()
  const save = dialog.getByRole('button', { name: 'Save', exact: true })
  await save.click()
  await expect(dialog.locator('.config-feedback-success')).toHaveText('Saved')
  const writes = () => fleet.writes('PUT', '/api/agents/alpha/config')
  expect(writes()[0].body).not.toHaveProperty('manageAllSchedules')

  await toggle.uncheck()
  await save.click()
  await expect(dialog.locator('.config-feedback-success')).toHaveText('Saved')
  expect(writes()[1].body).toMatchObject({ manageAllSchedules: false })

  await save.click()
  await expect(dialog.locator('.config-feedback-success')).toHaveText('Saved')
  expect(writes()).toHaveLength(3)
  expect(writes()[2].body).not.toHaveProperty('manageAllSchedules')
  expect(fleet.writes('POST', '/api/agents/alpha/reprovision')).toHaveLength(0)
})

test('agents: the two cross-chat permissions are off, separate, and each is saved alone (#986)', async ({ page }) => {
  const fleet = await open(page, 'agents')
  const alpha = agentRow(page, 'alpha')
  await overflow(alpha).click()
  await alpha.locator('.agent-row-overflow').getByRole('button', { name: 'edit config' }).click()
  const dialog = page.locator('.config-modal-sectioned')
  await dialog.getByRole('tab', { name: /Advanced/ }).click()
  const search = dialog.getByRole('checkbox', { name: 'Allow search across all chats (opt-in)' })
  const remove = dialog.getByRole('checkbox', { name: 'Allow deleting messages in all chats (opt-in)' })
  await expect(search).not.toBeChecked()
  await expect(remove).not.toBeChecked()
  const writes = () => fleet.writes('PUT', '/api/agents/alpha/config').map(c =>
    Object.fromEntries(Object.entries(c.body as Record<string, unknown>).filter(([key]) => key.startsWith('allowCrossChat'))))
  const save = async (times: number) => {
    await dialog.getByRole('button', { name: 'Save', exact: true }).click()
    await expect.poll(() => writes().length).toBe(times)
    await expect(dialog.locator('.config-feedback-success')).toHaveText('Saved')
  }

  await remove.check()
  await expect(search).not.toBeChecked()
  await save(1)
  await search.check()
  await save(2)
  await remove.uncheck()
  await save(3)
  await save(4)
  expect(writes()).toEqual([{ allowCrossChatDelete: true }, { allowCrossChatSearch: true }, { allowCrossChatDelete: false }, {}])
})

test('agents: save and reprovision needs a second click; a refused save says why and reprovisions nothing', async ({ page }) => {
  const fleet = await open(page, 'agents')
  const alpha = agentRow(page, 'alpha')
  await overflow(alpha).click()
  await alpha.locator('.agent-row-overflow').getByRole('button', { name: 'edit config' }).click()
  const dialog = page.locator('.config-modal-sectioned')
  await dialog.getByRole('button', { name: 'Save & Reprovision' }).click()
  expect(fleet.writes('PUT', '/api/agents/alpha/config')).toHaveLength(0)
  await dialog.getByRole('button', { name: 'confirm reprovision?' }).click()
  await expect(dialog.locator('.config-feedback-success')).toHaveText('Saved & reprovisioning…')
  expect(fleet.writes('PUT', '/api/agents/alpha/config')).toHaveLength(1)
  expect(fleet.writes('POST', '/api/agents/alpha/reprovision')).toHaveLength(1)

  fleet.refuse['PUT /api/agents/alpha/config'] = { status: 400, json: { error: 'Model is required' } }
  await dialog.getByRole('button', { name: 'confirm reprovision?' }).click()
  await expect(dialog.locator('.config-feedback-error')).toContainText('Model is required')
  expect(fleet.writes('POST', '/api/agents/alpha/reprovision')).toHaveLength(1)
})

test('agents: memory project access is its own write and re-reads the list', async ({ page }) => {
  const fleet = await open(page, 'agents')
  const alpha = agentRow(page, 'alpha')
  await overflow(alpha).click()
  await alpha.locator('.agent-row-overflow').getByRole('button', { name: 'edit config' }).click()
  const dialog = page.locator('.config-modal-sectioned')
  await dialog.getByRole('tab', { name: /Projects/ }).click()
  const access = dialog.locator('.config-section-panel[data-section="projects"]')
  await expect(access.getByText('Memory Project Access')).toBeVisible()
  await access.getByPlaceholder(/project/i).last().fill('docs')
  await access.getByRole('button', { name: /^\+?\s*add$/i }).last().click()
  await expect.poll(() => fleet.writes('POST', '/api/agents/alpha/project-access').map(c => c.body)).toEqual([{ project: 'docs' }])
  expect(fleet.projectAccess.alpha).toEqual(['fleet', 'docs'])
  expect(fleet.writes('PUT', '/api/agents/alpha/config')).toHaveLength(0)
})

test('agents: a new agent can be copied from an existing one', async ({ page }) => {
  const fleet = await open(page, 'agents')
  await page.getByRole('button', { name: 'New agent' }).click()
  const dialog = page.locator('.create-agent-modal')
  await expect(dialog.locator('.config-modal-title')).toHaveText('New Agent')
  await dialog.locator('select').first().selectOption('alpha')
  await expect(dialog.getByPlaceholder('e.g. developer')).toHaveValue('developer')
  await dialog.getByPlaceholder('e.g. anew', { exact: true }).fill('delta')
  await dialog.getByRole('button', { name: 'Create', exact: true }).click()
  await expect(dialog.locator('.config-feedback-success')).toHaveText('Agent created — configure and provision when ready')

  const post = fleet.calls.filter(c => c.method === 'POST' && c.path === '/api/agents')
  expect(post).toHaveLength(1)
  expect(post[0].body).toMatchObject({ name: 'delta', role: 'developer', model: 'sonnet', memoryLimitMb: 4096 })
  // The copy carries the source's tools, projects and networks; instruction assignments are not copied.
  expect(JSON.stringify(post[0].body)).toContain('fleet-net')
  expect(fleet.writes('PUT', '/api/agents/delta/config')).toHaveLength(0)
})

test('agents: a create with no name is refused in the dialog and nothing is sent', async ({ page }) => {
  const fleet = await open(page, 'agents')
  await page.getByRole('button', { name: 'New agent' }).click()
  const dialog = page.locator('.create-agent-modal')
  await dialog.getByRole('button', { name: 'Create', exact: true }).click()
  await expect(dialog.locator('.config-feedback-error')).toBeVisible()
  expect(fleet.calls.filter(c => c.method === 'POST' && c.path === '/api/agents')).toHaveLength(0)
})

test('agents: reprovision all asks in the sidenav, then says so and raises an alert', async ({ page }) => {
  const fleet = await open(page, 'agents')
  await page.getByRole('button', { name: 'Reprovision all' }).click()
  await page.locator('.sidenav-confirm-no').click()
  expect(fleet.writes('POST', '/api/agents/reprovision-running')).toHaveLength(0)
  await page.getByRole('button', { name: 'Reprovision all' }).click()
  await page.locator('.sidenav-confirm-yes').click()
  await expect(page.locator('.sidenav-action.success')).toHaveText('All agents reprovisioning…')
  await expect(page.locator('.toast')).toContainText('Reprovision all triggered — agents restarting')
  expect(fleet.writes('POST', '/api/agents/reprovision-running')).toHaveLength(1)
})

test('agents: reprovision all resumes sessions by default and sends nothing more', async ({ page }) => {
  const fleet = await open(page, 'agents')
  await page.getByRole('button', { name: 'Reprovision all' }).click()
  const confirm = page.locator('.sidenav-action-confirm')
  await expect(confirm.getByRole('checkbox', { name: 'New session' })).not.toBeChecked()
  await expect(confirm.locator('.field-hint'))
    .toHaveText('A new session forgets the conversation. Changed instructions always start a new session.')
  await confirm.locator('.sidenav-confirm-yes').click()
  await expect(page.locator('.sidenav-action.success')).toHaveText('All agents reprovisioning…')
  expect(fleet.writes('POST', '/api/agents/reprovision-running').map(c => [c.query, c.body])).toEqual([['', null]])
})

test('agents: reprovision all with a new session ticked asks every agent for one', async ({ page }) => {
  const fleet = await open(page, 'agents')
  const confirm = page.locator('.sidenav-action-confirm')
  const choice = confirm.getByRole('checkbox', { name: 'New session' })

  // Ticked and then refused sends nothing, and the next question is back at resume.
  await page.getByRole('button', { name: 'Reprovision all' }).click()
  await choice.check()
  await confirm.locator('.sidenav-confirm-no').click()
  expect(fleet.writes('POST', '/api/agents/reprovision-running')).toHaveLength(0)
  await page.getByRole('button', { name: 'Reprovision all' }).click()
  await expect(choice).not.toBeChecked()

  await choice.check()
  await confirm.locator('.sidenav-confirm-yes').click()
  await expect(page.locator('.sidenav-action.success')).toHaveText('All agents reprovisioning…')
  expect(fleet.writes('POST', '/api/agents/reprovision-running').map(c => [c.query, c.body])).toEqual([['', { session: 'fresh' }]])
})

test('agents: the log viewer follows the agent\'s stream and closes', async ({ page }) => {
  const fleet = await open(page, 'agents')
  const alpha = agentRow(page, 'alpha')
  await alpha.locator('.agent-row-actions').getByTitle('Logs').click()
  const viewer = page.locator('.log-fullscreen-overlay')
  await expect(viewer.locator('.log-panel-agent')).toHaveText('alpha')
  await expect.poll(() => fleet.logSocket).toBeTruthy()
  fleet.logSocket!.send('2026-11-12T12:00:01Z info: turn started')
  fleet.logSocket!.send('2026-11-12T12:00:02Z error: provider refused')
  await expect(viewer.locator('.log-line')).toHaveCount(2)
  await viewer.locator('.log-filter-btn', { hasText: 'error' }).click()
  await expect(viewer.locator('.log-line')).toHaveCount(1)

  // A .NET log call is several lines on the stream and one entry here: a level or a search keeps all of it.
  fleet.logSocket!.send('2026-11-12T12:00:03.1Z warn: Fleet.Agent.Services.ClaudeExecutor[0]')
  fleet.logSocket!.send('2026-11-12T12:00:03.1Z       claude exited')
  fleet.logSocket!.send('2026-11-12T12:00:03.1Z          at Fleet.Agent.Program.Main() in /app/Program.cs:line 8')
  await viewer.locator('.log-filter-btn', { hasText: 'warn' }).click()
  const entry = viewer.locator('.log-line')
  await expect(entry).toHaveCount(1)
  await expect(entry.locator('.log-level')).toHaveText('WRN')
  await expect(entry.locator('.log-source')).toHaveText('ClaudeExecutor')
  await expect(entry.locator('.log-source')).toHaveAttribute('title', 'Fleet.Agent.Services.ClaudeExecutor[0]')
  await expect(entry).toContainText('claude exited')
  await expect(entry.locator('.log-stack')).toContainText('Program.cs:line 8')
  await viewer.getByLabel('Search logs').fill('claude exited')
  await expect(entry.locator('.log-stack')).toBeVisible()
  await viewer.getByTitle('Close').click()
  await expect(viewer).toHaveCount(0)
})

// ── Activity (#876) ─────────────────────────────────────────────────────────────────────────────

async function openCards(page: Page, prepare?: (fleet: FakeFleet) => void) {
  await page.addInitScript(() => localStorage.setItem('fleet.activity.layout', 'cards'))
  return open(page, 'activity', prepare)
}

const activityRow = (page: Page, title: string): Locator =>
  page.locator('.act-card', { has: page.locator('.act-title', { hasText: new RegExp(`^${title}$`) }) })
const step = (seq: number, kind: 'request' | 'tool' | 'message' | 'result', text: string) =>
  ({ seq, kind, text, truncated: false, at: '2026-11-12T12:00:05Z' })

for (const [device, width] of [['a phone', 320], ['a desktop', 1280]] as const) {
  test(`widgets: every kind of pinned card with the longest text fits its tile on ${device} (#992)`, async ({ page }) => {
    const text = (length: number) => 'W'.repeat(length)
    const tones = ['good', 'warn', 'bad', 'neutral', 'good', 'warn']
    const shared = {
      value: text(32), delta: text(40), progress: 0.4, sparkline: Array.from({ length: 40 }, (_, i) => Math.sin(i / 4) * 1e15),
      segments: Array.from({ length: 8 }, (_, i) => ({ label: text(40), value: i + 0.01 })),
      rows: tones.map(tone => ({ label: text(40), value: text(40), progress: 0.7, tone })),
    }
    const table = {
      columns: ['left', 'center', 'right', 'right'].map(align => ({ label: text(24), align })),
      rows: tones.map(tone => ({ cells: Array(4).fill(text(24)), tone })),
    }
    const widgets = ['metric', 'progress', 'list', 'grid', 'table'].map((layout, i) => ({
      id: layout, title: text(60), subtitle: text(80), accent: 'green', layout, readOnly: false, createdByAgent: 'alpha', updatedAt: '2026-11-12T12:00:00Z',
      payload: layout === 'table' ? { ...shared, table } : shared, pinnedOnDashboard: true, dashboardOrder: i,
    }))
    await page.setViewportSize({ width, height: 900 })
    const fleet = new FakeFleet()
    await fleet.install(page)
    await page.route('**/api/widgets', route => route.fulfill({ json: { widgets } }))
    await page.goto('/#agents')

    const tiles = page.locator('.pinned-widgets .widget-tile')
    await expect(tiles).toHaveCount(5)
    await expect(tiles.locator('.widget-spark')).toHaveCount(5)
    await expect(tiles.locator('.widget-segment-bar span')).toHaveCount(40)
    await expect(tiles.locator('.widget-cell')).toHaveCount(6)
    await expect(tiles.locator('.widget-table tbody tr')).toHaveCount(6)
    const tooWide = await tiles.evaluateAll(all => all.flatMap(tile => {
      const right = tile.getBoundingClientRect().right
      return [tile, ...tile.querySelectorAll('*')]
        .filter(e => e.getBoundingClientRect().right > right + 0.5 || (e instanceof HTMLElement && e.scrollWidth > e.clientWidth + 1 && getComputedStyle(e).display !== 'inline'))
        .map(e => `${tile.getAttribute('data-widget')}: ${e.className}`)
    }))
    expect(tooWide).toEqual([])
    expect(await page.locator('.pinned-widgets').evaluate(strip => strip.getBoundingClientRect().right <= window.innerWidth)).toBe(true)
  })
}

test('widgets: each segment is as wide as its share, however small the others are (#992)', async ({ page }) => {
  const skewed = [999_930, 10, 10, 10, 10, 10, 10, 10]
  const even = [3, 2, 1]
  const widgets = [skewed, even].map((values, i) => ({
    id: `s${i}`, title: 'Storage', accent: 'blue', layout: 'metric', readOnly: false, createdByAgent: 'alpha', updatedAt: '2026-11-12T12:00:00Z',
    payload: { value: '1', segments: values.map(value => ({ label: 'Part', value })) }, pinnedOnDashboard: true, dashboardOrder: i,
  }))
  const fleet = new FakeFleet()
  await fleet.install(page)
  await page.route('**/api/widgets', route => route.fulfill({ json: { widgets } }))
  await page.goto('/#agents')

  const bars = page.locator('.pinned-widgets .widget-segment-bar')
  for (const width of [320, 1280]) {
    await page.setViewportSize({ width, height: 900 })
    await expect(bars).toHaveCount(2)
    for (const [i, values] of [skewed, even].entries()) {
      const drawn = await bars.nth(i).evaluate(bar => [...bar.children].map(e => e.getBoundingClientRect().width / bar.getBoundingClientRect().width))
      const sum = values.reduce((a, b) => a + b)
      expect(drawn).toHaveLength(values.length)
      drawn.forEach((share, n) => expect(share).toBeCloseTo(values[n] / sum, 2))
    }
  }
  await expect(page.locator('.widget-legend-share').nth(7)).toHaveText('<1%')
})

test('activity: a turn is followed from its start to its result, step by step', async ({ page }) => {
  const fleet = await openCards(page)
  await expect(activityRow(page, 'Card 1')).toContainText('beta → alpha')
  await expect(activityRow(page, 'Card 1')).toContainText('2:10')

  fleet.activitySteps[2] = [step(0, 'request', 'Review the change'), step(1, 'tool', 'Read')]
  fleet.pushActivity(2, { title: 'Review', status: 'running', endedAt: null })
  const card = page.getByRole('region', { name: 'Active now' }).locator('.act-card')
  await expect(card).toHaveCount(1)
  await expect(card).toContainText('Read')
  await expect(card.locator('.act-step')).toHaveCount(0)
  await card.locator('.act-head').click()
  await expect(card.locator('.act-step-text')).toHaveText(['Review the change', 'Read'])

  fleet.activitySteps[2].push(step(2, 'message', 'Looks fine so far'), step(3, 'result', 'Approved'))
  fleet.pushActivity(2, { status: 'done', stepCount: 2, endedAt: '2026-11-12T12:01:00Z' })
  await expect(page.getByRole('region', { name: 'Active now' })).toHaveCount(0)
  const ended = page.getByRole('region', { name: 'Earlier' }).locator('.act-card').first()
  await expect(ended.locator('.act-status')).toHaveText('done')
  await expect(ended.locator('.act-step-text')).toHaveText(['Review the change', 'Read', 'Looks fine so far', 'Approved'])
  await expect(ended.locator('.act-note')).toHaveCount(0)
})

test('activity: a run shows its turns, opens its history, and a turn opens its agent\'s logs', async ({ page }) => {
  const run = { origin: 'workflow', namespace: 'fleet', workflowId: 'wf-review-1', runId: 'run-wf-review-1', sender: null } as const
  const fleet = await openCards(page, f => {
    f.activity = [
      activityCard(1, { ...run, kind: 'run', agent: null, title: 'Review of a change', status: 'waiting', endedAt: null }),
      activityCard(2, { ...run, title: 'Its turn' }),
      activityCard(3, { ...run, title: 'Another run\'s turn', runId: 'run-other' }),
    ]
  })
  await activityRow(page, 'Review of a change').locator('.act-head').click()
  const turns = page.getByRole('region', { name: 'Agent turns of this run' })
  await expect(turns.locator('.act-title')).toHaveText(['Its turn'])
  fleet.pushActivity(4, { ...run, title: 'The next turn', status: 'running', endedAt: null })
  await expect(turns.locator('.act-title')).toHaveText(['Its turn', 'The next turn'])

  await page.getByRole('button', { name: 'Run', exact: true }).click()
  const history = page.getByRole('dialog', { name: 'Workflow history' })
  await expect(history).toContainText('ReviewWorkflow')
  await expect(history).toContainText('wf-review-1')
  await page.keyboard.press('Escape')

  await turns.locator('.act-head').first().click()
  await turns.getByRole('button', { name: 'Logs' }).click()
  await expect(page.locator('.log-fullscreen-overlay .log-panel-agent')).toHaveText('alpha')
})

test('activity: the filters and the agent decide what is listed, live cards included', async ({ page }) => {
  const fleet = await openCards(page, f => {
    f.activity = [
      activityCard(1, { origin: 'telegram', title: 'A message' }),
      activityCard(2, { status: 'failed', title: 'A failure' }),
      activityCard(3, { status: 'idle', origin: 'check_in', title: null, agent: 'beta' }),
      activityCard(4, { status: 'running', endedAt: null, origin: 'chat', title: null }),
    ]
  })
  const titles = page.locator('.act-title')
  await expect(titles).toHaveText(['Chat message', 'A failure', 'A message'])
  await page.getByRole('button', { name: 'Errors' }).click()
  await expect(titles).toHaveText(['A failure'])
  await page.getByRole('button', { name: 'Active', exact: true }).click()
  await expect(titles).toHaveText(['Chat message'])
  fleet.pushActivity(5, { title: 'Finished at once' })
  fleet.pushActivity(4, { status: 'done', endedAt: '2026-11-12T12:01:00Z' })
  await expect(page.getByText('Nothing matches.')).toBeVisible()
  await page.getByRole('button', { name: 'All', exact: true }).click()
  await page.getByLabel('Agent').selectOption('beta')
  await expect(titles).toHaveText(['Check-in'])
})

test('activity: after a lost connection a card that ended meanwhile is no longer active (AC8)', async ({ page }) => {
  const fleet = await openCards(page, f => {
    f.activity = [activityCard(1, { title: 'The long one', status: 'running', endedAt: null }),
      ...Array.from({ length: 150 }, (_, i) => activityCard(i + 2))]
    f.activitySteps[1] = [step(0, 'request', 'Do the long one')]
  })
  const pinned = page.getByRole('region', { name: 'Active now' })
  await expect(pinned.locator('.act-title')).toHaveText(['The long one'])
  await pinned.locator('.act-head').click()
  await expect(pinned.locator('.act-step-text')).toHaveText(['Do the long one'])
  await page.getByRole('button', { name: 'Load older' }).click()
  await expect(page.getByRole('region', { name: 'Earlier' }).locator('.act-card')).toHaveCount(150)

  const dropped = fleet.activitySocket!
  fleet.activitySteps[1].push(step(2, 'result', 'It is done'))
  fleet.pushActivity(1, { status: 'done', endedAt: '2026-11-12T13:00:00Z' }, false)
  await dropped.close()

  const row = page.getByRole('region', { name: 'Earlier' }).locator('.act-card').last()
  await expect(row.locator('.act-title')).toHaveText('The long one')
  await expect(row.locator('.act-status')).toHaveText('done')
  await expect(row.locator('.act-step-text')).toHaveText(['Do the long one', 'It is done'])
  await expect(pinned).toHaveCount(0)
})

// ── The strip of agents at work, and the live stream (#889) ──

const workers = (page: Page): Locator => page.getByRole('region', { name: 'Working now' }).getByRole('button')
const stream = (page: Page): Locator => page.getByRole('log', { name: 'Live stream' })
const at = (second: number) => new Date(Date.UTC(2026, 10, 12, 12) + second * 1000).toISOString().replace('.000Z', '+00:00')
const taken = (seq: number, kind: 'tool' | 'result' | 'phase', text: string, second: number) =>
  ({ seq, kind, text, truncated: false, at: at(second) })
const atEnd = (page: Page) => stream(page).evaluate(el => el.scrollHeight - el.scrollTop - el.clientHeight < 2)

test('activity: every agent at work is in the strip, and pressing one shows only what it does', async ({ page }) => {
  const fleet = await openCards(page, f => {
    f.activity = [
      activityCard(1, { title: 'Of alpha', status: 'running', endedAt: null, lastStep: 'Read', startedAt: new Date(Date.now() - 65_000).toISOString() }),
      activityCard(2, { title: 'Of beta', agent: 'beta' }),
    ]
  })
  // alpha by its running turn, beta by its heartbeat alone.
  await expect(workers(page)).toHaveCount(2)
  await expect(workers(page).nth(0)).toContainText(/alphaRead1:0\d/)
  await expect(workers(page).nth(0).locator('.avatar')).toHaveAttribute('data-initials', 'A')
  await expect(workers(page).nth(0).locator('.dot')).toHaveCSS('animation-name', 'pulse')
  await expect(workers(page).nth(1)).toHaveText('betaImplement the review step')

  fleet.pushActivity(1, { lastStep: 'Bash' })
  await expect(workers(page).nth(0)).toContainText('Bash')

  const titles = page.locator('.act-title')
  await workers(page).nth(1).click()
  await expect(titles).toHaveText(['Of beta'])
  await expect(page.getByLabel('Agent')).toHaveValue('beta')
  await expect(workers(page).nth(1)).toHaveAttribute('aria-pressed', 'true')
  // Whoever else is at work stays, with what it does.
  await expect(workers(page).nth(0)).toContainText('Bash')
  await workers(page).nth(1).click()
  await expect(titles).toHaveText(['Of alpha', 'Of beta'])

  fleet.pushAgent('beta', { currentTask: null, reportedStatus: 'idle', effectiveStatus: 'idle' })
  fleet.pushActivity(1, { status: 'done', endedAt: '2026-11-12T12:01:00Z' })
  await expect(workers(page)).toHaveCount(0)
})

test('office: the live roster keeps chat private and jumps to the matching approval', async ({ page }) => {
  await page.emulateMedia({ reducedMotion: 'reduce' })
  const fleet = await open(page, 'office', f => {
    f.activity = [activityCard(1, {
      agent: 'beta', sender: 'alpha', status: 'done', origin: 'workflow',
      namespace: 'fleet', runId: 'run-wf-review-1', workflowId: 'wf-review-1',
    })]
    f.activitySteps[1] = [step(0, 'request', 'Private request'), step(1, 'tool', 'Read manifest')]
    f.activity.push(activityCard(2, { agent: 'beta', origin: 'chat', status: 'running', endedAt: null,
      title: 'private chat title', lastStep: 'private chat text' }))
    f.activity.push(activityCard(3, { agent: 'gamma' }))
    f.activitySteps[3] = [step(1, 'tool', 'Different desk')]
  })
  const office = page.getByRole('region', { name: 'Office' })
  const drawer = office.getByRole('complementary', { name: 'Monitor inspector' })
  const roster = office.getByLabel('Inspect agent')
  await expect(office.getByTitle('Live activity')).toBeVisible()
  await expect(drawer).toHaveCount(0)
  await page.keyboard.press('f')
  await expect(office).toHaveClass(/office-full/)
  await page.keyboard.press('Escape')
  await expect(office).not.toHaveClass(/office-full/)
  await roster.selectOption('beta')
  await expect(drawer.getByRole('tab', { name: 'Activity' })).toHaveAttribute('aria-selected', 'true')
  await expect(drawer.getByRole('tab', { name: 'Chat' })).toHaveCount(0)
  const live = stream(page)
  await expect(live).toContainText('Read manifest')
  await expect(live).not.toContainText('Different desk')
  await expect(live).not.toContainText('Private request')
  await expect(drawer).toContainText('Chatting...')
  await expect(office).not.toContainText('private chat')
  await expect(office).not.toContainText('Implement the review step')
  fleet.pushStep(3, step(2, 'result', 'Other result'))
  fleet.pushStep(1, step(2, 'result', 'Build **passed**'))
  await expect(live.locator('strong')).toHaveText('passed')
  await expect(live).not.toContainText('Other result')
  expect(fleet.logSocket).toBeUndefined()
  await page.keyboard.press('Escape')
  await expect(drawer).toHaveCount(0)
  await roster.selectOption('alpha')
  await expect(drawer).toContainText('Awaiting decision')
  await expect(drawer).toContainText('No recent activity.')
  await drawer.getByRole('tab', { name: 'Logs' }).click()
  await expect.poll(() => fleet.logSocket?.url()).toContain('/ws/logs/alpha')
  fleet.logSocket!.send('2026-11-12T12:00:01Z info: turn started')
  fleet.logSocket!.send('2026-11-12T12:00:02Z error: command failed')
  await drawer.getByRole('button', { name: 'error', exact: true }).click()
  await expect(drawer.locator('.log-line')).toHaveCount(1)
  await expect(drawer.locator('.log-body')).toContainText('command failed')
  await expect(drawer.getByRole('button', { name: 'Review Approval' })).toBeVisible()
  let closed = false
  fleet.logSocket!.onClose(() => { closed = true })
  await drawer.getByRole('tab', { name: 'Activity' }).click()
  await expect.poll(() => closed).toBe(true)
  await drawer.getByRole('button', { name: 'Review Approval' }).click()
  await expect(page).toHaveURL(/#workflows$/)
  const approval = page.locator('.attention-card').filter({ hasText: 'ReviewWorkflow' })
  await expect(approval.getByRole('button', { name: 'Approve' })).toBeVisible()
  await expect(approval).toHaveClass(/highlight-flash/)
})

test('office: fits a desktop without scrolling and toggles unprovisioned desks', async ({ page }) => {
  await page.emulateMedia({ reducedMotion: 'reduce' })
  await page.addInitScript(() => Object.defineProperty(HTMLElement.prototype, 'requestFullscreen', { value: undefined }))
  await open(page, 'office', f => {
    f.agents = Array.from({ length: 21 }, (_, i) => ({
      ...f.agents[i % 3 ? 1 : 0], agentName: 'agent' + i, displayName: 'Agent ' + i,
      effectiveStatus: i === 20 ? 'not_provisioned' : i % 3 ? 'busy' : 'idle',
    }))
  })
  const roster = page.getByLabel('Inspect agent')
  await expect(roster.locator('option')).toHaveCount(21)
  for (const [width,height] of [[1280,800],[1440,900]]) {
    await page.setViewportSize({width,height})
    await expect.poll(() => page.evaluate(() => document.documentElement.scrollHeight)).toBe(height)
  }
  await page.getByRole('button',{name:'Show offline (1)'}).click()
  await expect(roster.locator('option')).toHaveCount(22)
  await page.getByRole('button',{name:'Fullscreen'}).click()
  await expect(page.locator('.office-page')).toHaveCSS('position','fixed')
  await page.keyboard.press('Escape')
  await expect(page.locator('.office-page')).toHaveCSS('position','relative')
})

test('activity: live stream is first and selected by default, shows ordered steps and remembers layout changes', async ({ page }) => {
  const run = { origin: 'workflow', namespace: 'fleet', workflowId: 'wf-review-1', runId: 'run-wf-review-1', sender: null } as const
  const long = Array.from({ length: 12 }, (_, i) => `line ${i + 1}`).join('\n')
  const fleet = await open(page, 'activity', f => {
    f.activity = [
      activityCard(1, { ...run, title: 'Its turn', status: 'running', endedAt: null }),
      activityCard(2, { ...run, kind: 'run', agent: null, title: 'Review of a change', status: 'running', endedAt: null }),
      activityCard(3, { agent: 'beta', status: 'failed' }),
    ]
    f.activitySteps = {
      1: [step(0, 'request', 'Never in the stream'), taken(1, 'tool', 'Read', 2), taken(2, 'tool', long, 3)],
      2: [taken(1, 'phase', 'review', 1)],
      3: [taken(4, 'result', 'It **broke**', 4)],
    }
  })
  const layouts = page.getByRole('group', { name: 'View as' }).getByRole('button')
  await expect(layouts).toHaveText(['Live stream', 'Cards'])
  await expect(layouts.first()).toHaveAttribute('aria-pressed', 'true')
  await expect(page.locator('.act-card')).toHaveCount(0)

  const rows = stream(page).locator('[data-step]')
  await expect(rows).toHaveCount(4)
  await expect(rows.nth(0)).toContainText('Review of a change · review')
  await expect(rows.nth(1)).toContainText('Read')
  await expect(rows.nth(1).locator('.avatar')).toHaveAttribute('data-initials', 'A')
  await expect(rows.nth(2).locator('.avatar')).toHaveCount(0)
  await expect(rows.nth(3).locator('.avatar')).toHaveAttribute('data-initials', 'B')
  await expect(rows.nth(3).locator('.chat-bubble strong')).toHaveText('broke')
  await expect(rows.nth(3).locator('.pill')).toHaveText('failed')
  await expect(stream(page)).not.toContainText('Never in the stream')

  // Three lines of a long call show, and all of them once it is opened.
  const tool = rows.nth(2).getByRole('button', { name: 'line 1' })
  const folded = (await tool.boundingBox())!.height
  expect(folded).toBeLessThan(70)
  await tool.click()
  await expect(tool).toHaveAttribute('aria-expanded', 'true')
  expect((await tool.boundingBox())!.height).toBeGreaterThan(200)
  await tool.click()
  expect((await tool.boundingBox())!.height).toBe(folded)

  fleet.pushStep(1, taken(3, 'result', 'Approved', 5))
  await expect(rows).toHaveCount(5)
  await rows.nth(4).getByRole('button', { name: 'Run' }).click()
  await expect(page.getByRole('dialog', { name: 'Workflow history' })).toContainText('wf-review-1')
  await page.keyboard.press('Escape')

  // The filter and the agent decide here too.
  await page.getByRole('button', { name: 'Errors' }).click()
  await expect(rows).toHaveCount(1)
  await page.getByRole('button', { name: 'All', exact: true }).click()
  await workers(page).filter({ hasText: 'alpha' }).click()
  await expect(rows).toHaveCount(3)

  await page.getByRole('button', { name: 'Cards' }).click()
  await expect(page.locator('.act-card')).toHaveCount(1)
  await page.reload()
  await expect(page.getByRole('button', { name: 'Cards', pressed: true })).toBeVisible()
  await expect(page.locator('.act-card')).toHaveCount(3)
  await page.getByRole('button', { name: 'Live stream' }).click()
  expect(await page.evaluate(() => localStorage.getItem('fleet.activity.layout'))).toBe('stream')
  await page.reload()
  await expect(page.getByRole('button', { name: 'Live stream' })).toHaveAttribute('aria-pressed', 'true')
  await expect(rows).toHaveCount(5)
})

for (const phone of [false, true]) {
  test(`activity: the live stream follows its end, and lets go while older steps are read${phone ? ', on a phone' : ''}`, async ({ page }) => {
    const fleet = await open(page, 'activity', f => {
      f.activity = [activityCard(1, { status: 'running', endedAt: null })]
      f.activitySteps[1] = Array.from({ length: 150 }, (_, i) => taken(i, 'tool', `Tool ${i}`, i))
    })
    if (phone) await page.setViewportSize({ width: 360, height: 740 })
    const rows = stream(page).locator('[data-step]')
    const row = (n: number) => rows.filter({ hasText: new RegExp(`Tool ${n}$`) })
    await expect(rows).toHaveCount(100)
    await expect.poll(() => atEnd(page)).toBe(true)
    // The page itself does not scroll: the end is always on the screen.
    expect(await page.evaluate(() => document.documentElement.scrollHeight <= innerHeight)).toBe(true)
    fleet.pushStep(1, taken(150, 'tool', 'Tool 150', 150))
    await expect(row(150)).toBeInViewport()
    await expect(page.getByRole('button', { name: 'Jump to latest' })).toHaveCount(0)

    await stream(page).evaluate(el => { el.scrollTop = 0 })
    await expect(page.getByRole('button', { name: 'Jump to latest' })).toBeVisible()
    fleet.pushStep(1, taken(151, 'tool', 'Tool 151', 151))
    await expect(rows).toHaveCount(102)
    const before = (await row(50).boundingBox())!.y
    await stream(page).getByRole('button', { name: 'Load older' }).click()
    await expect(rows).toHaveCount(152)
    // Two above it are new, and it has not moved but for the button that is gone from above.
    expect(Math.abs((await row(50).boundingBox())!.y - before)).toBeLessThan(2)
    await expect(stream(page).getByRole('button', { name: 'Load older' })).toHaveCount(0)

    await page.getByRole('button', { name: 'Jump to latest' }).click()
    await expect(row(151)).toBeInViewport()
    await expect(page.getByRole('button', { name: 'Jump to latest' })).toHaveCount(0)
  })
}

test('activity: after a lost connection the live stream has every step once', async ({ page }) => {
  const fleet = await open(page, 'activity', f => {
    f.activity = [activityCard(1, { status: 'running', endedAt: null })]
    f.activitySteps[1] = [taken(1, 'tool', 'Read', 1)]
  })
  const rows = stream(page).locator('[data-step] .act-tool, [data-step] .chat-bubble')
  await expect(rows).toHaveText(['Read'])

  const dropped = fleet.activitySocket!
  fleet.pushStep(1, taken(2, 'tool', 'Bash', 2), false)
  await dropped.close()
  await expect(rows).toHaveText(['Read', 'Bash'])
  await expect.poll(() => fleet.activitySocket !== dropped).toBe(true)
  // The frame of a step that the page has just read.
  fleet.activitySteps[1].pop()
  fleet.pushStep(1, taken(2, 'tool', 'Bash', 2))
  fleet.pushStep(1, taken(3, 'result', 'Done', 3))
  await expect(rows).toHaveText(['Read', 'Bash', 'Done'])
})

// ── Live updates ────────────────────────────────────────────────────────────────────────────────

test('live: a heartbeat on the socket changes the agent\'s card, and a dead agent raises an alert', async ({ page }) => {
  const fleet = await open(page, 'agents')
  await expect.poll(() => fleet.socket).toBeTruthy()
  const alpha = agentRow(page, 'alpha')
  await expect(alpha.locator('.task-idle')).toBeVisible()
  fleet.pushAgent('alpha', { currentTask: 'Answering a live question', reportedStatus: 'busy', effectiveStatus: 'busy' })
  await expect(alpha.locator('.task-active')).toHaveText('Answering a live question')
  await expect(alpha).toHaveClass(/status-busy/)

  fleet.pushAgent('alpha', { currentTask: null, effectiveStatus: 'dead' })
  await expect(page.locator('.toast')).toContainText('alpha is down')
  const settings = navGroup(page, 'Settings')
  await expect(settings).toHaveAccessibleName('Settings needs attention')
  await settings.click()
  await expect(settings).toHaveAccessibleName('Settings')
  await page.locator('.sidenav-item-label', { hasText: 'Alerts' }).click()
  await expect(page.locator('.alert-item')).toContainText('alpha is down')
  await page.getByRole('button', { name: 'Dismiss all' }).click()
  await expect(page.getByText('No active alerts.')).toBeVisible()

  // A socket message for an agent the page has not seen adds its row.
  await page.locator('.sidenav-item-label', { hasText: 'Agents' }).click()
  fleet.pushAgent('epsilon', {})
  await expect(agentRow(page, 'epsilon')).toBeVisible()
  await expect(navBadge(page, 'Agents')).toHaveText('4')
})

test('live: a workflows message replaces the list', async ({ page }) => {
  const fleet = await open(page, 'workflows')
  await expect.poll(() => fleet.socket).toBeTruthy()
  await expect(wfRow(page, 'BuildWorkflow')).toBeVisible()
  fleet.pushWorkflows([fleet.workflows[0]])
  await expect(wfRow(page, 'BuildWorkflow')).toHaveCount(0)
  await expect(page.locator('.attention-card')).toHaveCount(1)
})

test('live: a late workflow refresh cannot restore rows removed by the socket', async ({ page }) => {
  const fleet = await open(page, 'workflows')
  // Wait for the fixture socket, not the removed connected-state UI.
  await expect.poll(() => fleet.socket).toBeTruthy()
  await expect(wfRow(page, 'BuildWorkflow')).toBeVisible()
  const stale = [...fleet.workflows]
  let releaseSnapshot!: () => void
  const held = new Promise<void>(resolve => { releaseSnapshot = resolve })
  await page.route('**/api/workflows', async route => {
    await held
    await route.fulfill({ json: stale })
  })
  try {
    const refresh = page.getByTitle('Refresh workflows', { exact: true })
    await refresh.click()
    await expect(refresh).toBeDisabled()
    fleet.pushWorkflows([fleet.workflows[0]])
    await expect(wfRow(page, 'BuildWorkflow')).toHaveCount(0)
    releaseSnapshot()
    await expect(refresh).toBeEnabled()
    await expect(wfRow(page, 'BuildWorkflow')).toHaveCount(0)
    await expect(page.locator('.attention-card')).toHaveCount(1)

    // A refresh begun after the live update is still allowed to replace the list.
    await page.unroute('**/api/workflows')
    fleet.workflows = stale
    await refresh.click()
    await expect(wfRow(page, 'BuildWorkflow')).toBeVisible()
  } finally {
    releaseSnapshot()
  }
})

// ── Workflows ───────────────────────────────────────────────────────────────────────────────────

test('workflows: a signal goes through the confirm bar and is then reported as sent', async ({ page }) => {
  const fleet = await open(page, 'workflows')
  const card = page.locator('.attention-card', { hasText: 'ReviewWorkflow' })
  await card.getByRole('button', { name: 'Approve' }).click()
  const bar = page.locator('.confirm-bar')
  await expect(bar).toContainText('Approve for ReviewWorkflow')
  await bar.getByRole('button', { name: 'Cancel' }).click()
  await expect(bar).toHaveCount(0)
  expect(fleet.writes('POST', '/api/workflows/fleet/signal/')).toHaveLength(0)

  await card.getByRole('button', { name: 'Approve' }).click()
  await page.locator('.confirm-bar').getByRole('button', { name: 'Confirm' }).click()
  // The run is not waiting for anyone now: it leaves "Waiting for you" for the list, saying what was sent.
  await expect(wfRow(page, 'ReviewWorkflow').locator('.wf-action-success')).toHaveText('Approve sent')
  await expect(card).toHaveCount(0)
  const sent = fleet.writes('POST', '/api/workflows/fleet/signal/wf-review-1')
  expect(sent).toHaveLength(1)
  expect(sent[0].body).toMatchObject({ signalName: 'design-approval', payload: '{"Value":"approved"}', runId: 'run-wf-review-1' })
})

// ── A decision that was sent ────────────────────────────────────────────────────────────────────
// The run keeps its phase until the workflow takes the signal up. Until then its buttons stay away
// on both pages, it is not counted as waiting, and the note that replaces them offers them back.

test('agents view: after a decision the buttons stay away, past the moment the result is shown', async ({ page }) => {
  const fleet = await open(page, 'agents')
  const review = wfRow(page, 'ReviewWorkflow')
  await expect(navBadge(page, 'Workflows')).toHaveText('1')
  await review.getByRole('button', { name: 'Approve' }).click()
  await review.getByRole('button', { name: 'confirm approve?' }).click()
  await expect(review.locator('.wf-decision-sent')).toContainText('Approve sent')
  await expect(review.locator('.wf-decision-sent')).toContainText('waiting for the workflow')
  await expect(review).not.toHaveClass(/wf-row-signal-waiting/)
  // Nothing waits for a person, so the Workflows badge counts the two that run.
  await expect(navBadge(page, 'Workflows')).toHaveText('2')

  // The result of a signal is shown for four seconds. The buttons used to come back after it.
  await page.waitForTimeout(4500)
  await expect(review.locator('.wf-decision-sent')).toContainText('Approve sent')
  await expect(review.getByRole('button', { name: 'Approve' })).toHaveCount(0)
  await expect(review.getByRole('button', { name: 'Reject' })).toHaveCount(0)

  // The same phase reported again changes nothing.
  fleet.pushWorkflows([...fleet.workflows])
  await expect(review.locator('.wf-decision-sent')).toBeVisible()
  await expect(review.getByRole('button', { name: 'Approve' })).toHaveCount(0)

  // The workflows page agrees: the run is in the list, not under "Waiting for you".
  await page.evaluate(() => { window.location.hash = '#workflows' })
  await expect(wfRow(page, 'ReviewWorkflow').locator('.wf-decision-sent')).toContainText('Approve sent')
  await expect(page.locator('.attention-card')).toHaveCount(0)
})

test('agents view: a sent decision ends when the run moves on, and the phase asks again when it returns', async ({ page }) => {
  const fleet = await open(page, 'agents')
  const review = wfRow(page, 'ReviewWorkflow')
  await review.getByRole('button', { name: 'Approve' }).click()
  await review.getByRole('button', { name: 'confirm approve?' }).click()
  await expect(review.locator('.wf-decision-sent')).toBeVisible()

  const [waiting, other] = fleet.workflows as Array<Record<string, unknown>>
  fleet.pushWorkflows([{ ...waiting, phase: 'building' }, other])
  await expect(review.locator('.wf-decision-sent')).toHaveCount(0)
  await expect(review.getByRole('button', { name: 'Approve' })).toHaveCount(0)

  fleet.pushWorkflows([waiting, other])
  await expect(review.getByRole('button', { name: 'Approve' })).toBeVisible()
  await expect(review.locator('.wf-decision-sent')).toHaveCount(0)
  await expect(navBadge(page, 'Workflows')).toHaveText('1')
})

test('agents view: "Send again" brings the buttons back, and a second decision is sent', async ({ page }) => {
  const fleet = await open(page, 'agents')
  const review = wfRow(page, 'ReviewWorkflow')
  await review.getByRole('button', { name: 'Approve' }).click()
  await review.getByRole('button', { name: 'confirm approve?' }).click()
  await review.locator('.wf-decision-sent').getByRole('button', { name: 'Send again' }).click()
  await expect(review.locator('.wf-decision-sent')).toHaveCount(0)
  await expect(navBadge(page, 'Workflows')).toHaveText('1')

  await review.getByRole('button', { name: 'Approve' }).click()
  await review.getByRole('button', { name: 'confirm approve?' }).click()
  await expect(review.locator('.wf-decision-sent')).toContainText('Approve sent')
  expect(fleet.writes('POST', '/api/workflows/fleet/signal/wf-review-1')).toHaveLength(2)
})

test('a decision sent with a comment is named by its button, and one that fails keeps the buttons', async ({ page }) => {
  const refused = 'POST /api/workflows/fleet/signal/wf-review-1'
  const fleet = await open(page, 'workflows', f => { f.refuse[refused] = { status: 500, json: { error: 'temporal unavailable' } } })
  const card = page.locator('.attention-card', { hasText: 'ReviewWorkflow' })
  await card.getByRole('button', { name: 'Approve' }).click()
  await page.locator('.confirm-bar').getByRole('button', { name: 'Confirm' }).click()
  await expect(card.locator('.wf-action-error')).toBeVisible()
  await expect(wfRow(page, 'ReviewWorkflow')).toHaveCount(0)
  await expect(card.getByRole('button', { name: 'Reject' })).toBeVisible({ timeout: 6000 })
  delete fleet.refuse[refused]

  await card.getByRole('button', { name: 'Reject' }).click()
  const dialog = page.getByRole('dialog')
  await dialog.getByPlaceholder('Comment (optional)').fill('needs a rollback plan')
  await dialog.getByRole('button', { name: 'Send', exact: true }).click()
  await expect(wfRow(page, 'ReviewWorkflow').locator('.wf-decision-sent')).toContainText('Reject sent')
  await expect(card).toHaveCount(0)
})

test('workflows: a signal that needs a comment opens the dialog and sends the comment', async ({ page }) => {
  const fleet = await open(page, 'workflows')
  await page.locator('.attention-card', { hasText: 'ReviewWorkflow' }).getByRole('button', { name: 'Reject' }).click()
  const dialog = page.getByRole('dialog')
  await expect(dialog).toBeVisible()
  await dialog.getByPlaceholder('Comment (optional)').fill('needs a rollback plan')
  await dialog.getByRole('button', { name: 'Send', exact: true }).click()
  await expect(dialog).toHaveCount(0)
  await expect.poll(() => fleet.writes('POST', '/api/workflows/fleet/signal/wf-review-1').length).toBe(1)
  const sent = fleet.writes('POST', '/api/workflows/fleet/signal/wf-review-1')[0].body as { signalName: string; payload: string }
  expect(sent.signalName).toBe('design-approval')
  // The comment travels inside the payload, beside the button's own value.
  expect(JSON.parse(sent.payload)).toEqual({ Value: 'rejected', Comment: 'needs a rollback plan' })
})

test('workflows: cancel and kill go through the confirm bar with the run id', async ({ page }) => {
  const fleet = await open(page, 'workflows')
  const row = wfRow(page, 'BuildWorkflow')
  await row.locator('.wf-actions-desktop').getByTitle('More actions').click()
  await row.locator('.wf-more-menu').getByRole('button', { name: 'cancel' }).click()
  await expect(page.locator('.confirm-bar')).toContainText('Cancel workflow "BuildWorkflow"?')
  await page.locator('.confirm-bar').getByRole('button', { name: 'Cancel' }).click()
  expect(fleet.writes('POST', '/api/workflows/fleet/cancel/')).toHaveLength(0)

  await row.locator('.wf-actions-desktop').getByTitle('More actions').click()
  await row.locator('.wf-more-menu').getByRole('button', { name: 'cancel' }).click()
  await page.locator('.confirm-bar').getByRole('button', { name: 'Confirm' }).click()
  await expect(row.locator('.wf-action-success')).toHaveText('Cancel sent')
  const cancel = fleet.writes('POST', '/api/workflows/fleet/cancel/wf-build-2')
  expect(cancel).toHaveLength(1)
  expect(cancel[0].query).toBe('?runId=run-wf-build-2')
})

test('workflows: a refused kill shows the reason on the row', async ({ page }) => {
  const fleet = await open(page, 'workflows', f => {
    f.refuse['POST /api/workflows/fleet/terminate/wf-build-2'] = { status: 500, json: { error: 'temporal unavailable' } }
  })
  const row = wfRow(page, 'BuildWorkflow')
  await row.locator('.wf-actions-desktop').getByTitle('More actions').click()
  await row.locator('.wf-more-menu').getByRole('button', { name: 'kill' }).click()
  await expect(page.locator('.confirm-bar')).toContainText('Terminate workflow "BuildWorkflow"?')
  await page.locator('.confirm-bar').getByRole('button', { name: 'Confirm' }).click()
  await expect(row.locator('.wf-action-error')).toContainText('temporal unavailable')
  expect(fleet.writes('POST', '/api/workflows/fleet/terminate/wf-build-2')).toHaveLength(1)
})

test('workflows: clicking a type opens its history, and completed runs list on demand', async ({ page }) => {
  await open(page, 'workflows')
  await wfRow(page, 'BuildWorkflow').locator('.wf-type').click()
  const detail = page.locator('.wf-detail-modal')
  await expect(detail.locator('.wf-detail-id')).toHaveText('wf-build-2')
  await expect(detail.locator('.wf-ev')).toHaveCount(2)
  await expect(detail.locator('.wf-ev-agent')).toHaveText('→ beta')
  await detail.locator('.wf-detail-close').click()
  await expect(detail).toHaveCount(0)

  await page.locator('.completed-header').click()
  await expect(page.locator('.wf-row-muted')).toContainText('BuildWorkflow')
})

test('workflows: history steps through visible runs without losing filters or the chosen tab', async ({ page }) => {
  const fleet = await open(page, 'workflows', f => {
    const run = { ...f.workflows[1], workflowType: 'ReviewWorkflow' }
    f.workflows = [run, { ...run, namespace: 'other', workflowId: 'hidden' },
      { ...run, workflowId: 'second', runId: 'run-second' }]
    f.completed.push({ ...f.completed[0], workflowType: 'ReviewWorkflow', workflowId: 'failed', runId: 'run-failed', status: 'Failed' })
  })
  await page.locator('.ns-filters').getByText('fleet', { exact: true }).click()
  await page.locator('.completed-header').click()
  await page.locator('.completed-filters').getByText('Failed').click()
  await expect(page.locator('.wf-row-muted')).toContainText('failed')
  await page.locator('.wf-type-clickable').first().click()
  const dialog = page.getByRole('dialog', { name: 'Workflow history' })
  const previous = dialog.getByRole('button', { name: 'Previous run' })
  const next = dialog.getByRole('button', { name: 'Next run' })
  const position = dialog.getByRole('group', { name: 'Run navigation' })
  await expect(position).toHaveText('1 / 3')
  await expect(previous).toBeDisabled()
  await dialog.locator('.wff-card[data-step-type="sleep"]').click()
  await expect(dialog.getByLabel('Step inspection')).toBeVisible()
  await next.click()
  await expect(dialog.locator('.wf-detail-id')).toHaveText('second')
  await expect(dialog.getByLabel('Step inspection')).toHaveCount(0)
  await expect(dialog.getByRole('tab', { name: 'Graph' })).toHaveAttribute('aria-selected', 'true')
  await dialog.getByRole('tab', { name: 'Timeline' }).click()
  await next.click()
  await expect(dialog.locator('.wf-detail-id')).toHaveText('failed')
  await expect(position).toHaveText('3 / 3')
  await expect(next).toBeDisabled()
  await previous.click()
  await expect(position).toHaveText('2 / 3')
  await expect(dialog.getByRole('tab', { name: 'Timeline' })).toHaveAttribute('aria-selected', 'true')
  fleet.pushWorkflows(fleet.workflows.map(run => ({ ...run, runId: 'replacement' })))
  await expect(position).toHaveText('— / 3')
  await expect(previous).toBeDisabled()
  await expect(next).toBeDisabled()
  await page.keyboard.press('Escape')
  await expect(dialog).toHaveCount(0)
  await expect(page.locator('.ns-filters .active')).toHaveText('fleet')
  await expect(page.locator('.completed-filters .active')).toHaveText('Failed')
})

test('workflow canvas: clicking Start after a step reopens Run info', async ({ page }) => {
  await open(page, 'workflows')
  await page.route('**/api/workflow-definitions/BuildWorkflow', route => route.fulfill({
    json: { definition: JSON.stringify({ type: 'sequence', steps: [{ type: 'sleep', name: 'Pause', seconds: 60 }] }) },
  }))
  await page.route('**/api/workflows/fleet/history/wf-build-2?*', route => route.fulfill({
    json: [{ eventId: 1, eventType: 'WorkflowStarted', timestamp: '2026-12-14T10:00:00Z', inputSummary: '{"IssueNumber":7}' }],
  }))

  await wfRow(page, 'BuildWorkflow').locator('.wf-type').click()
  const dialog = page.getByRole('dialog', { name: 'Workflow history' })
  const start = dialog.getByRole('button', { name: 'Start', exact: true })
  const runInfo = dialog.getByRole('complementary', { name: 'Run info' })
  await expect(runInfo).toHaveCount(0)
  await start.click()
  await expect(runInfo).toContainText('IssueNumber')
  await page.keyboard.press('Escape')
  await expect(start).toBeFocused()
  await dialog.locator('[data-step-name="Pause"]').click()
  await expect(dialog.getByRole('complementary', { name: 'Step inspection' })).toContainText('Pause')
  await expect(runInfo).toHaveCount(0)
  await expect(start).toHaveAttribute('aria-pressed', 'false')
  await start.click()
  await expect(runInfo).toContainText('IssueNumber')
  await expect(start).toHaveAttribute('aria-pressed', 'true')
})

test('workflows: a step that starts a workflow shows where it goes and opens a known definition (#812)', async ({ page }) => {
  await open(page, 'workflows')
  await page.route('**/api/workflow-definitions/BuildWorkflow', route => route.fulfill({
    json: { definition: JSON.stringify({ type: 'sequence', steps: [
      { type: 'fire_and_forget', name: 'Kick review', workflowType: 'ReviewWorkflow', taskQueue: '{{input.Queue}}',
        ignoreFailure: true, args: { Prompt: 'Review #{{input.IssueNumber}}' } },
      { type: 'child_workflow', name: 'Compiled child', workflowType: 'CompiledWorkflow' },
    ] }) },
  }))
  await page.route('**/api/workflows/fleet/history/wf-build-2?*', route => route.fulfill({
    json: [{ eventId: 1, eventType: 'WorkflowStarted', timestamp: '2026-12-14T10:00:00Z', inputSummary: '{"IssueNumber":7,"Queue":"queue1"}' }],
  }))

  await wfRow(page, 'BuildWorkflow').locator('.wf-type').click()
  const dialog = page.getByRole('dialog', { name: 'Workflow history' })
  const inspection = dialog.getByRole('complementary', { name: 'Step inspection' })
  await dialog.locator('[data-step-name="Compiled child"]').click()
  await expect(inspection).toContainText('CompiledWorkflow')
  await expect(inspection.getByRole('button', { name: 'Open definition' })).toHaveCount(0)

  await dialog.locator('[data-step-name="Kick review"]').click()
  await expect(inspection).toContainText('Task queue')
  await expect(inspection).toContainText('queue1')
  await expect(inspection).toContainText('Ignore failure')
  await expect(inspection.locator('.wf-insp-arg')).toHaveText(['PromptReview #7'])
  await inspection.getByRole('button', { name: 'Open definition' }).click()
  await expect(dialog).toHaveCount(0)
  await expect(page.locator('.wfe-overlay')).toBeVisible()
})

test('workflows: a completed cross-namespace start keeps its resolved target, arguments and Open definition (#812)', async ({ page }) => {
  await open(page, 'workflows')
  await page.route('**/api/workflow-definitions/BuildWorkflow', route => route.fulfill({
    json: { definition: JSON.stringify({ type: 'sequence', steps: [
      { type: 'cross_namespace_start', name: 'Hand off', workflowType: '{{input.Kind}}Workflow', namespace: 'ns1',
        taskQueue: 'queue1', args: { Prompt: 'Review #{{input.IssueNumber}}' } },
    ] }) },
  }))
  await page.route('**/api/workflows/fleet/history/wf-build-2?*', route => route.fulfill({
    json: [
      { eventId: 1, eventType: 'WorkflowStarted', timestamp: '2026-12-14T10:00:00Z', inputSummary: '{"IssueNumber":7,"Kind":"Review"}' },
      { eventId: 2, eventType: 'ActivityScheduled', timestamp: '2026-12-14T10:00:01Z', activityType: 'StartCrossNamespaceWorkflow' },
      { eventId: 3, eventType: 'ActivityCompleted', timestamp: '2026-12-14T10:00:02Z', activityType: 'StartCrossNamespaceWorkflow', scheduledEventId: 2 },
    ],
  }))

  await wfRow(page, 'BuildWorkflow').locator('.wf-type').click()
  const dialog = page.getByRole('dialog', { name: 'Workflow history' })
  await dialog.locator('[data-step-name="Hand off"]').click()
  const inspection = dialog.getByRole('complementary', { name: 'Step inspection' })
  await expect(inspection).toContainText('completed', { ignoreCase: true })
  await expect(inspection).toContainText('ReviewWorkflow')
  await expect(inspection).not.toContainText('{{input.Kind}}')
  await expect(inspection.locator('.wf-insp-arg')).toHaveText(['PromptReview #7'])
  await inspection.getByRole('button', { name: 'Open definition' }).click()
  await expect(dialog).toHaveCount(0)
  await expect(page.locator('.wfe-overlay')).toBeVisible()
})

test('wf-definitions: a step that starts a stored workflow links to it, and the link opens its editor (#812)', async ({ page }) => {
  await open(page, 'wf-definitions', fleet => fleet.definitions.push({
    name: 'LauncherWorkflow', namespace: 'fleet', taskQueue: 'fleet', version: 1, isActive: true, updatedAt: '2026-12-14T10:00:00Z',
    definition: JSON.stringify({ type: 'sequence', steps: [{ type: 'fire_and_forget', workflowType: 'ReviewWorkflow' }] }), versions: [],
  }))
  await rowByName(page, 'LauncherWorkflow').locator('.wfe-row-edit-btn').click()
  const overlay = page.locator('.wfe-overlay')
  await overlay.locator('.wff-card[data-step-type="fire_and_forget"]').click()
  const link = overlay.locator('.wfe-config-panel').getByRole('link', { name: 'Open definition' })
  await expect(link).toHaveAttribute('href', '#wf-definitions/ReviewWorkflow')
  await expect(link).toHaveAttribute('target', '_blank')

  const tab = await page.context().newPage()
  await new FakeFleet().install(tab)
  await tab.goto('/#wf-definitions/ReviewWorkflow')
  await expect(tab.locator('.wfe-overlay .wff-card[data-step-type="sleep"]')).toBeVisible()
  await expect(tab).toHaveURL(/#wf-definitions$/)
})

test('agents view: its workflow rows confirm on the second click', async ({ page }) => {
  const fleet = await open(page, 'agents')
  const review = wfRow(page, 'ReviewWorkflow')
  await review.getByRole('button', { name: 'Approve' }).click()
  expect(fleet.writes('POST', '/api/workflows/fleet/signal/')).toHaveLength(0)
  await review.getByRole('button', { name: 'confirm approve?' }).click()
  await expect(review.locator('.wf-action-success')).toHaveText('Approve sent')
  expect(fleet.writes('POST', '/api/workflows/fleet/signal/wf-review-1')).toHaveLength(1)

  const build = wfRow(page, 'BuildWorkflow')
  await expect(build.locator('.wf-agent-badge')).toHaveText('beta')
  await build.getByTitle('More actions').click()
  await build.locator('.wf-more-menu').getByRole('button', { name: 'restart' }).click()
  expect(fleet.writes('POST', '/api/workflows/fleet/restart/')).toHaveLength(0)
  await build.locator('.wf-more-menu').getByRole('button', { name: 'confirm restart?' }).click()
  await expect(build.locator('.wf-action-success')).toHaveText('Restarted')
  const restart = fleet.writes('POST', '/api/workflows/fleet/restart/wf-build-2')
  expect(restart).toHaveLength(1)
  expect(restart[0].query).toBe('?runId=run-wf-build-2&terminateExisting=true')
})

test('dialogs are announced as dialogs, take focus, and close on Escape', async ({ page }) => {
  await open(page, 'agents')
  await page.getByRole('button', { name: 'New agent' }).click()
  const create = page.getByRole('dialog', { name: 'New Agent' })
  await expect(create).toBeVisible()
  await expect(create).toBeFocused()
  await page.keyboard.press('Escape')
  await expect(create).toHaveCount(0)

  await wfRow(page, 'BuildWorkflow').locator('.wf-type').click()
  const history = page.getByRole('dialog', { name: 'Workflow history' })
  await expect(history.locator('.wf-ev')).toHaveCount(2)
  await page.keyboard.press('Escape')
  await expect(history).toHaveCount(0)

  const alpha = agentRow(page, 'alpha')
  await overflow(alpha).click()
  await alpha.locator('.agent-row-overflow').getByRole('button', { name: 'edit config' }).click()
  const config = page.getByRole('dialog', { name: 'Config — alpha' })
  await expect(config).toBeVisible()
  // A click on the backdrop still closes it, as before.
  await page.locator('.config-modal-overlay').click({ position: { x: 5, y: 5 } })
  await expect(config).toHaveCount(0)
})

// ── Instructions and project contexts: the same versioned editor ────────────────────────────────

const VERSIONED = [
  { hash: 'instructions', api: '/api/instructions', name: 'base', current: 'base v2 content', added: 'New instruction',
    newName: 'e.g. my-instruction', newContent: 'Instruction content…', other: 'reviewer' },
  { hash: 'project-contexts', api: '/api/project-contexts', name: 'fleet', current: 'fleet context v2', added: 'New project context',
    newName: 'e.g. my-project', newContent: 'Project context content…', other: 'docs' },
] as const

for (const kind of VERSIONED) {
  test(`${kind.hash}: open, edit, save a new version`, async ({ page }) => {
    const fleet = await open(page, kind.hash)
    const row = rowByName(page, kind.name)
    await row.locator('.instr-header').click()
    const editor = row.locator('textarea.instr-editor')
    await expect(editor).toHaveValue(kind.current)
    const save = row.getByRole('button', { name: 'Save', exact: true })
    await expect(save).toBeDisabled()
    await editor.fill('rewritten content')
    await row.getByPlaceholder('reason (optional)').fill('tighten the wording')
    await save.click()
    await expect(row.locator('.instr-save-row .config-feedback-success')).toHaveText('Saved')

    expect(fleet.writes('POST', `${kind.api}/${kind.name}/versions`).map(c => c.body))
      .toEqual([{ content: 'rewritten content', reason: 'tighten the wording' }])
    // The row re-reads itself: the new version is current, and the reason field is cleared.
    await expect(row.locator('.instr-version-item.current .instr-version-num')).toHaveText('v3')
    await expect(row.locator('.instr-header .instr-version')).toHaveText('v3')
    await expect(row.getByPlaceholder('reason (optional)')).toHaveValue('')
    await expect(save).toBeDisabled()
  })

  // #810: Preview renders the unsaved draft as markdown; Edit brings back the same text, still unsaved.
  test(`${kind.hash}: preview renders the draft as markdown, and Edit keeps it`, async ({ page }) => {
    const fleet = await open(page, kind.hash)
    const row = rowByName(page, kind.name)
    await row.locator('.instr-header').click()
    const toggle = row.locator('.md-editor-toggle')
    const editor = row.locator('textarea.instr-editor')
    await expect(toggle.getByRole('button', { name: 'Edit', exact: true })).toHaveAttribute('aria-pressed', 'true')
    await editor.fill('# Draft heading\n\n- first point')

    await toggle.getByRole('button', { name: 'Preview', exact: true }).click()
    await expect(editor).toHaveCount(0)
    const preview = row.locator('.md-editor-preview')
    await expect(preview.getByRole('heading', { name: 'Draft heading' })).toBeVisible()
    await expect(preview.getByRole('listitem')).toHaveText('first point')

    await toggle.getByRole('button', { name: 'Edit', exact: true }).click()
    await expect(editor).toHaveValue('# Draft heading\n\n- first point')
    await expect(row.getByRole('button', { name: 'Save', exact: true })).toBeEnabled()
    expect(fleet.writes('POST', `${kind.api}/${kind.name}/versions`)).toHaveLength(0)
  })

  test(`${kind.hash}: choosing a version shows its comparison, and rollback needs a second click`, async ({ page }) => {
    const fleet = await open(page, kind.hash)
    const row = rowByName(page, kind.name)
    await row.locator('.instr-header').click()
    const v2 = row.locator('.instr-version-item', { has: page.locator('.instr-version-num', { hasText: /^v2$/ }) })
    const v1 = row.locator('.instr-version-item', { has: page.locator('.instr-version-num', { hasText: /^v1$/ }) })
    // A press on the row opens the comparison on what that version changed.
    await v2.locator('.instr-version-meta').click()
    const comparison = page.getByRole('dialog', { name: `Compare versions of ${kind.name}` })
    await expect(comparison.getByRole('status')).toContainText('v1 → v2')
    await expect(comparison.locator('del.vc-row')).toHaveText(/-.*\bv1\b/)
    await expect(comparison.locator('ins.vc-row')).toHaveText(/\+.*\bv2\b/)
    await page.keyboard.press('Escape')
    await expect(comparison).toHaveCount(0)

    // The row's rollback is still its own button: it does not open the comparison.
    await v1.getByRole('button', { name: 'rollback' }).click()
    await expect(comparison).toHaveCount(0)
    expect(fleet.writes('POST', `${kind.api}/${kind.name}/rollback/`)).toHaveLength(0)
    await v1.getByRole('button', { name: 'confirm rollback?' }).click()
    await expect(row.locator('.instr-save-row .config-feedback-success')).toHaveText('Rolled back to v1')
    expect(fleet.writes('POST', `${kind.api}/${kind.name}/rollback/1`)).toHaveLength(1)
    await expect(row.locator('.instr-version-item.current .instr-version-num')).toHaveText('v1')
  })

  test(`${kind.hash}: disable needs a second click, and a new one is created from the form`, async ({ page }) => {
    const fleet = await open(page, kind.hash)
    const row = rowByName(page, kind.other)
    await row.getByRole('button', { name: 'disable', exact: true }).click()
    expect(fleet.writes('POST', `${kind.api}/${kind.other}/toggle-active`)).toHaveLength(0)
    await row.getByRole('button', { name: 'confirm disable?' }).click()
    await expect.poll(() => fleet.writes('POST', `${kind.api}/${kind.other}/toggle-active`).map(c => c.body)).toEqual([{ isActive: false }])
    // Inactive rows leave the default list.
    await expect(row).toHaveCount(0)

    await page.getByRole('button', { name: kind.added }).click()
    const form = page.locator('.wfd-new-form')
    await form.getByPlaceholder(kind.newName).fill('brand-new')
    await form.getByPlaceholder(kind.newContent).fill('first content')
    await form.getByRole('button', { name: 'Create', exact: true }).click()
    await expect(form).toHaveCount(0)
    await expect(rowByName(page, 'brand-new')).toBeVisible()
    const created = fleet.calls.filter(c => c.method === 'POST' && c.path === kind.api)
    expect(created).toHaveLength(1)
    expect(created[0].body).toMatchObject({ name: 'brand-new', content: 'first content' })
  })

  test(`${kind.hash}: a refused save keeps the draft and shows the reason`, async ({ page }) => {
    const fleet = await open(page, kind.hash, f => {
      f.refuse[`POST ${kind.api}/${kind.name}/versions`] = { status: 400, json: { error: 'content is required' } }
    })
    const row = rowByName(page, kind.name)
    await row.locator('.instr-header').click()
    await row.locator('textarea.instr-editor').fill('a draft the server refuses')
    await row.getByRole('button', { name: 'Save', exact: true }).click()
    await expect(row.locator('.instr-save-row .config-feedback-error')).toContainText('content is required')
    await expect(row.locator('textarea.instr-editor')).toHaveValue('a draft the server refuses')
    expect(fleet.writes('POST', `${kind.api}/${kind.name}/versions`)).toHaveLength(1)
  })

  test(`${kind.hash}: an unsaved draft and the open row survive a visit to another view`, async ({ page }) => {
    await open(page, kind.hash)
    const row = rowByName(page, kind.name)
    await row.locator('.instr-header').click()
    await row.locator('textarea.instr-editor').fill('half-written draft')
    await page.locator('.sidenav-item-label', { hasText: /^Agents$/ }).click()
    await expect(agentRow(page, 'alpha')).toBeVisible()
    await page.evaluate(h => { window.location.hash = h }, `#${kind.hash}`)
    await expect(rowByName(page, kind.name).locator('textarea.instr-editor')).toHaveValue('half-written draft')
  })
}

test('instructions: a version deploys to its agent on the second click', async ({ page }) => {
  const fleet = await open(page, 'instructions')
  const row = rowByName(page, 'base')
  await row.locator('.instr-header').click()
  const v1 = row.locator('.instr-version-item', { has: page.locator('.instr-version-num', { hasText: /^v1$/ }) })
  await v1.getByRole('button', { name: 'deploy to alpha', exact: true }).click()
  // A press on the deploy button is not a press on the row: no comparison opens.
  await expect(page.getByRole('dialog')).toHaveCount(0)
  expect(fleet.writes('POST', '/api/agents/alpha/restart-with-version')).toHaveLength(0)
  await v1.getByRole('button', { name: 'confirm deploy to alpha?' }).click()
  await expect(v1.locator('.instr-deploy-success')).toHaveText('Deployed to alpha')
  expect(fleet.writes('POST', '/api/agents/alpha/restart-with-version').map(c => c.body))
    .toEqual([{ instructionName: 'base', versionNumber: 1 }])
})

test('instructions: archived rows show on request', async ({ page }) => {
  await open(page, 'instructions')
  await expect(rowByName(page, 'retired')).toHaveCount(0)
  await page.getByRole('button', { name: 'Show archived (1)' }).click()
  await expect(rowByName(page, 'retired')).toBeVisible()
})

// ── Workflow definitions ────────────────────────────────────────────────────────────────────────

test('wf-definitions: open, edit, save the next version', async ({ page }) => {
  const fleet = await open(page, 'wf-definitions')
  const row = rowByName(page, 'ReviewWorkflow')
  await row.locator('.instr-header').click()
  const editor = row.locator('textarea.instr-editor')
  await expect(editor).toHaveValue(/"seconds": 60/)
  const save = row.getByRole('button', { name: 'Save v4' })
  await expect(save).toBeDisabled()
  await editor.fill(EDITED_DEFINITION)
  await row.getByPlaceholder('reason (optional)').fill('wait longer')
  await expect(save).toBeEnabled()
  await save.click()
  await expect(row.locator('.instr-save-row .config-feedback-success')).toHaveText('Saved')
  expect(fleet.writes('PUT', '/api/workflow-definitions/ReviewWorkflow').map(c => c.body))
    .toEqual([{ definition: EDITED_DEFINITION, reason: 'wait longer' }])
  await expect(row.locator('.instr-header .instr-version')).toHaveText('v4')
  await expect(row.getByRole('button', { name: 'Save v5' })).toBeDisabled()
  // A reason stands on the version it was given for: the one this save made, not the one it replaced.
  await expect(versionRow(row, 4).locator('.instr-version-reason')).toHaveText('wait longer')
  await expect(versionRow(row, 3).locator('.instr-version-reason')).toHaveText('shorter wait')
  await expect(versionRow(row, 2).locator('.instr-version-reason')).toHaveCount(0)
})

test('wf-definitions: invalid JSON blocks the save', async ({ page }) => {
  const fleet = await open(page, 'wf-definitions')
  const row = rowByName(page, 'ReviewWorkflow')
  await row.locator('.instr-header').click()
  await row.locator('textarea.instr-editor').fill('{ not json')
  await expect(row.locator('.wfd-validation-item.blocking')).toContainText('JSON parse error')
  await expect(row.getByRole('button', { name: 'Save v4' })).toBeDisabled()
  expect(fleet.writes('PUT', '/api/workflow-definitions/')).toHaveLength(0)
})

test('wf-definitions: rollback and disable each need a second click', async ({ page }) => {
  const fleet = await open(page, 'wf-definitions')
  const row = rowByName(page, 'ReviewWorkflow')
  await row.locator('.instr-header').click()
  const v2 = row.locator('.instr-version-item', { has: page.locator('.instr-version-num', { hasText: /^v2$/ }) })
  await v2.getByRole('button', { name: 'rollback' }).click()
  await expect(page.getByRole('dialog')).toHaveCount(0)
  expect(fleet.writes('PUT', '/api/workflow-definitions/ReviewWorkflow')).toHaveLength(0)
  await v2.getByRole('button', { name: /confirm/ }).click()
  await expect(row.locator('.instr-save-row .config-feedback-success')).toHaveText('Rolled back to v2')
  const rollback = fleet.writes('PUT', '/api/workflow-definitions/ReviewWorkflow')
  expect(rollback).toHaveLength(1)
  expect(rollback[0].body).toMatchObject({ reason: 'Rollback to v2' })
  expect(String((rollback[0].body as { definition: string }).definition)).toContain('"seconds": 30')

  await row.locator('.wfd-toggle-btn').click()
  expect(fleet.writes('POST', '/api/workflow-definitions/ReviewWorkflow/toggle-active')).toHaveLength(0)
  await row.locator('.wfd-toggle-btn').click()
  await expect.poll(() => fleet.writes('POST', '/api/workflow-definitions/ReviewWorkflow/toggle-active').map(c => c.body))
    .toEqual([{ isActive: false }])
})

test('wf-definitions: search filters the list, and the count reaches the sidenav once loaded', async ({ page }) => {
  await open(page, 'wf-definitions')
  await expect(navBadge(page, 'Definitions')).toHaveText('1')
  await page.getByPlaceholder('Search definitions…').fill('nothing-like-it')
  await expect(rowByName(page, 'ReviewWorkflow')).toHaveCount(0)
  await page.getByPlaceholder('Search definitions…').fill('review')
  await expect(rowByName(page, 'ReviewWorkflow')).toBeVisible()
})

test('workflow canvas: create, resolve a linked issue and keep edits through direction changes', async ({ page }) => {
  const fleet = await open(page, 'wf-definitions')
  await page.getByRole('button', { name: 'Visual editor', exact: true }).click()
  const editor = page.locator('.wfe-editor')
  await editor.getByPlaceholder('WorkflowName').fill('PlanWorkflow')
  await expect(editor.locator('.wfe-config-panel, .wff-minimap')).toHaveCount(0)
  await editor.locator('.wff-add').click()
  const picker = editor.locator('.wff-popover')
  await expect(picker.locator('.wff-popover-item')).toHaveCount(6)
  await picker.getByText('More (13)', { exact: false }).click()
  await expect(picker.locator('.wff-popover-item')).toHaveCount(13)
  await expect(picker.getByText('Sequence', { exact: true })).toBeVisible()
  await picker.locator('input').fill('Run Agent')
  await picker.getByText('Run Agent', { exact: true }).click()
  await expect(editor.locator('.wfe-issues')).toHaveText('2 issues')
  await expect(editor.locator('.wfe-save-btn')).toBeDisabled()
  await page.keyboard.press('Escape')
  await editor.locator('.wfe-issues').click()
  await editor.locator('.wfe-validation-item').filter({ hasText: 'target' }).click()
  await expect(editor.locator('.wff-card.is-selected')).toBeVisible()
  await editor.getByPlaceholder('agent name or {{expr}}').fill('agent1')
  await editor.getByPlaceholder('task description…').fill('Draft a plan')
  await expect(editor.getByText('retryOnIncomplete')).toBeHidden()
  await editor.getByRole('button', { name: /Advanced/ }).click()
  await editor.getByPlaceholder('optional vars key').fill('plan')
  await editor.getByLabel('Close step inspector').click()
  await editor.getByLabel('Toggle layout direction').click()
  await editor.locator('.wff-card').click()
  await expect(editor.getByPlaceholder('task description…')).toHaveValue('Draft a plan')
  await expect(editor.locator('.wfe-issues')).toHaveText('No problems')
  await editor.locator('.wfe-save-btn').click()
  const endpoint = '/api/workflow-definitions'
  await expect.poll(() => fleet.writes('POST', endpoint).length).toBe(1)
  expect(JSON.parse((fleet.writes('POST', endpoint)[0].body as { definition: string }).definition))
    .toEqual({ type: 'sequence', steps: [{ type: 'delegate', target: 'agent1', instruction: 'Draft a plan', outputVar: 'plan' }] })
})

const canvasFixture = {
  type: 'sequence', steps: [
    { type: 'wait_for_signal', signalName: 'decision', name: 'Review plan',
      notifyStep: { target: 'reviewer', instruction: 'Check the plan' } },
    { type: 'branch', name: 'Decision', on: '{{vars.decision}}', cases: {
      Approved: { type: 'delegate', name: 'Publish', target: 'agent1', instruction: 'Publish' },
      Revise: { type: 'sequence', name: 'Revision', steps: [{ type: 'sleep', seconds: 90 }] },
      Rejected: { type: 'fail', message: 'Review declined' },
    }, default: { type: 'sequence', steps: [] } },
  ],
}

test('workflow canvas: edit a specific no-op case without changing its sibling', async ({ page }) => {
  const cases = { Yes: { type: 'noop' }, yes: { type: 'noop' } }
  const fleet = await open(page, 'wf-definitions', f => {
    f.definitions[0].definition = JSON.stringify({ type: 'sequence', steps: [{ type: 'branch', on: '{{input.answer}}', cases }] })
  })
  await rowByName(page, 'ReviewWorkflow').locator('.wfe-row-edit-btn').click()
  const editor = page.locator('.wfe-editor')
  await editor.getByLabel('Insert step on yes', { exact: true }).click()
  await editor.locator('.wff-popover-input').fill('sleep')
  await editor.locator('.wff-popover-item').first().click()
  await editor.locator('.wfe-config-panel input[type=number]').fill('45')
  await editor.getByLabel('Close step inspector').click()
  await editor.locator('.wfe-save-btn').click()
  const endpoint = '/api/workflow-definitions/ReviewWorkflow'
  await expect.poll(() => fleet.writes('PUT', endpoint).length).toBe(1)
  expect(JSON.parse((fleet.writes('PUT', endpoint)[0].body as { definition: string }).definition).steps[0].cases)
    .toEqual({ Yes: cases.Yes, yes: { type: 'sequence', steps: [{ type: 'sleep', seconds: 45 }, cases.yes] } })
})

test('workflow canvas: Escape commits a pending branch rename and returns focus to the card', async ({ page }) => {
  await open(page, 'wf-definitions', f => { f.definitions[0].definition = JSON.stringify(canvasFixture) })
  await rowByName(page, 'ReviewWorkflow').locator('.wfe-row-edit-btn').click()
  const card = page.locator('.wff-card.is-branch')
  await card.click()
  const key = page.locator('.wfe-branch-key').first()
  await key.fill('Accepted')
  await key.press('Escape')
  await expect(page.locator('.wfe-config-panel-wrap')).toHaveCount(0)
  await expect(card).toBeFocused()
  await expect(card.locator('.wff-port')).toHaveText(['Accepted', 'Revise', 'Rejected', 'default'])
  await card.click()
  await expect(key).toHaveValue('Accepted')
})

test('workflow canvas: Split closes the inspector and protects JSON until reset or apply', async ({ page }) => {
  const fleet = await open(page, 'wf-definitions')
  await rowByName(page, 'ReviewWorkflow').locator('.wfe-row-edit-btn').click()
  const editor = page.locator('.wfe-editor')
  await editor.getByRole('button', { name: 'More', exact: true }).click()
  await editor.locator('.wfe-view-btn', { hasText: 'split' }).click()
  const json = editor.locator('.wfe-json-editor')
  const original = await json.inputValue()
  const draft = JSON.stringify({ type: 'sequence', steps: [{ type: 'sleep', seconds: 193 }] })
  const endpoint = '/api/workflow-definitions/ReviewWorkflow'
  for (const action of ['Reset', 'Apply to canvas']) {
    await editor.locator('.wff-card[data-step-type="sleep"]').first().click()
    await expect(editor.locator('.wfe-config-panel input[type=number]')).toBeVisible()
    await json.fill(draft)
    await expect(editor.locator('.wfe-config-panel-wrap')).toHaveCount(0)
    await expect(json).toBeFocused()
    await expect(editor.locator('.wfe-canvas-flow')).toHaveAttribute('inert', '')
    await json.press('Control+s')
    await editor.locator('.wfe-save-btn').click()
    await expect(editor.locator('.wfe-save-btn')).toHaveText('Apply or reset the JSON edits first')
    await expect(json).toHaveValue(draft)
    expect(fleet.writes('PUT', endpoint)).toHaveLength(0)
    await editor.getByRole('button', { name: action, exact: true }).click()
    if (action === 'Reset') await expect(json).toHaveValue(original)
  }
  await editor.locator('.wfe-save-btn').click()
  await expect.poll(() => fleet.writes('PUT', endpoint).length).toBe(1)
  expect(JSON.parse((fleet.writes('PUT', endpoint)[0].body as { definition: string }).definition)).toEqual(JSON.parse(draft))
})

test('workflow canvas: live history is read-only and restores focus without moving the viewport', async ({ page }) => {
  await open(page, 'workflows')
  await page.route('**/api/workflow-definitions/BuildWorkflow', route => route.fulfill({
    json: { definition: JSON.stringify(canvasFixture) },
  }))
  await page.route('**/api/workflows/fleet/history/wf-build-2?*', route => route.fulfill({
    json: [{ eventId: 1, eventType: 'ActivityScheduled', timestamp: '2026-12-14T10:00:00Z',
      activityType: 'DelegateToAgent', agent: 'agent1' }],
  }))
  await wfRow(page, 'BuildWorkflow').locator('.wf-type').click()
  const dialog = page.getByRole('dialog', { name: 'Workflow history' })
  const card = dialog.locator('[data-step-name="Publish"]')
  await expect(card.locator('.wff-exec-pill')).toContainText('running')
  await expect(dialog.locator('.wf-detail-inspector, .wff-add, .wff-edge-add-btn, .wff-card-actions, button.wff-placeholder')).toHaveCount(0)
  await card.click()
  await expect(dialog.getByLabel('Step inspection')).toContainText('ActivityScheduled')
  const view = dialog.locator('.react-flow__viewport')
  const transform = await view.getAttribute('style')
  await page.keyboard.press('Escape')
  await expect(dialog.getByLabel('Step inspection')).toHaveCount(0)
  await expect(card).toBeFocused()
  await expect(view).toHaveAttribute('style', transform!)
})

for (const width of [1440, 390]) {
  test(`workflow canvas: graph and drawer at ${width}px in light and dark`, async ({ page }, info) => {
    await open(page, 'wf-definitions', f => { f.definitions[0].definition = JSON.stringify(canvasFixture) })
    await rowByName(page, 'ReviewWorkflow').locator('.wfe-row-edit-btn').click()
    const editor = page.locator('.wfe-editor')
    await page.setViewportSize({ width, height: 900 })
    await expect(editor.locator('.wff-port')).toHaveText(['Approved', 'Revise', 'Rejected', 'default'])
    await expect(editor.locator('.wff-edge-pill')).toHaveText(['notify', 'Approved', 'Revise', 'Rejected', 'default'])
    if (width < 500) await editor.getByLabel('Toggle layout direction').click()
    for (const theme of ['light', 'dark']) {
      await page.evaluate(t => document.documentElement.setAttribute('data-theme', t), theme)
      await editor.locator('.wff-search-input').fill('branch')
      await editor.locator('.wff-search-input').press('Enter')
      await expect(editor.locator('.wfe-config-panel')).toBeVisible()
      await editor.locator('.wff-search-input').fill('')
      await expect(editor.locator('.wff-card.is-branch.is-selected')).toBeInViewport()
      await page.waitForTimeout(350) // Let the animated search pan finish before capturing the canvas.
      for (const state of ['drawer', 'graph']) {
        if (state === 'graph') await editor.getByLabel('Close step inspector').click()
        await expect(editor.locator('.wff-toolbar')).toBeInViewport({ ratio: 1 })
        expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true)
        await info.attach(`${theme}-${state}`, { body: await editor.screenshot({ path: info.outputPath(`${theme}-${state}.png`) }),
          contentType: 'image/png' })
      }
    }
  })
}

test('workflow canvas: visual editor renders flow graph, inserts via wire +, supports undo and editable JSON', async ({ page }) => {
  const fleet = await open(page, 'wf-definitions')
  await rowByName(page, 'ReviewWorkflow').locator('.wfe-row-edit-btn').click()
  const overlay = page.locator('.wfe-overlay')
  await expect(overlay).toBeVisible()
  await expect(overlay.locator('.wff-terminal-start')).toBeVisible()
  await expect(overlay.locator('.wff-card[data-step-type="sleep"]')).toBeVisible()

  // Toggle LR -> TB layout direction
  const dirBtn = overlay.getByRole('button', { name: 'Toggle layout direction' })
  await expect(dirBtn).toContainText('LR')
  await dirBtn.click()
  await expect(dirBtn).toContainText('TB')

  // Insert a Fail step via inline wire + button
  await overlay.locator('.wff-edge-add-btn').first().click({ force: true })
  const popover = overlay.locator('.wff-popover')
  await expect(popover).toBeVisible()
  await popover.locator('.wff-popover-input').fill('fail')
  await popover.locator('.wff-popover-item').first().click()
  await expect(overlay.locator('.wff-card[data-step-type="fail"]')).toBeVisible()

  // Undo removes the inserted Fail step
  await overlay.getByRole('button', { name: 'Undo' }).click()
  await expect(overlay.locator('.wff-card[data-step-type="fail"]')).toHaveCount(0)

  // Editable JSON applies back to canvas and saves
  await overlay.getByRole('button', { name: 'More', exact: true }).click()
  await overlay.locator('.wfe-view-btn', { hasText: 'json' }).click()
  const jsonEditor = overlay.locator('.wfe-json-editor')
  await jsonEditor.fill(JSON.stringify({ type: 'sequence', steps: [{ type: 'sleep', seconds: 90 }] }, null, 2))
  await overlay.getByRole('button', { name: 'Apply to canvas' }).click()
  await overlay.getByRole('button', { name: 'More', exact: true }).click()
  await overlay.locator('.wfe-view-btn', { hasText: 'visual' }).click()
  await expect(overlay.locator('.wff-card[data-step-type="sleep"]')).toContainText('90s')

  await overlay.getByRole('button', { name: 'Save v4' }).click()
  await expect.poll(() => fleet.writes('PUT', '/api/workflow-definitions/ReviewWorkflow').length).toBe(1)
  const savedDef = String((fleet.writes('PUT', '/api/workflow-definitions/ReviewWorkflow')[0].body as { definition: string }).definition)
  expect(savedDef).toContain('"seconds": 90')
})

test('workflows: UWE workflow opens live execution graph overlay with timeline switch and edit shortcut', async ({ page }) => {
  await open(page, 'workflows')
  await page.locator('.attention-card', { hasText: 'ReviewWorkflow' }).locator('.attention-wf-type').click()
  const modal = page.locator('.wf-detail-modal')
  await expect(modal).toBeVisible()
  await expect(modal).toHaveClass(/wf-detail-modal--graph/)
  await expect(modal.getByRole('tab', { name: 'Graph' })).toHaveAttribute('aria-selected', 'true')
  await expect(modal.locator('.wff-card[data-step-type="sleep"]')).toBeVisible()
  await expect(modal.locator('.wff-exec-legend')).toBeVisible()

  // Switch to Timeline and back to Graph
  await modal.getByRole('tab', { name: 'Timeline' }).click()
  await expect(modal.locator('.wf-detail-body')).toBeVisible()
  await modal.getByRole('tab', { name: 'Graph' }).click()
  await expect(modal).toHaveClass(/wf-detail-modal--graph/)
  await expect(modal.locator('.wff-card[data-step-type="sleep"]')).toBeVisible()

  // Edit definition opens the visual editor overlay
  await modal.getByRole('button', { name: 'Edit definition' }).click()
  await expect(page.locator('.wfe-overlay')).toBeVisible()
  await expect(page.locator('.wfe-def-name')).toHaveText('ReviewWorkflow')
})

test('workflow canvas: editor JSON reports a wrong field type in place, and Ctrl+S never saves over unapplied JSON', async ({ page }) => {
  const fleet = await open(page, 'wf-definitions')
  await rowByName(page, 'ReviewWorkflow').locator('.wfe-row-edit-btn').click()
  const overlay = page.locator('.wfe-overlay')
  await overlay.getByRole('button', { name: 'More', exact: true }).click()
  await overlay.locator('.wfe-view-btn', { hasText: 'json' }).click()
  const jsonEditor = overlay.locator('.wfe-json-editor')

  // Valid JSON with a wrong field type: shown inline, and the draft cannot reach the canvas.
  await jsonEditor.fill(JSON.stringify({ type: 'sequence', steps: [{ type: 'delegate', target: 42, instruction: 'x' }] }, null, 2))
  await expect(overlay.locator('.wfe-json-error')).toHaveText('root.steps[0]: "target" must be a string')
  await expect(overlay.getByRole('button', { name: 'Apply to canvas' })).toBeDisabled()

  // A valid draft not yet applied: Ctrl+S and Save both refuse, and the draft and editor stay.
  await jsonEditor.fill(JSON.stringify({ type: 'sequence', steps: [{ type: 'sleep', seconds: 90 }] }, null, 2))
  await jsonEditor.press('Control+s')
  const save = overlay.locator('.wfe-save-btn')
  await expect(save).toHaveText('Apply or reset the JSON edits first')
  await save.click()
  await expect(save).toHaveText('Apply or reset the JSON edits first')
  expect(fleet.writes('PUT', '/api/workflow-definitions/ReviewWorkflow')).toHaveLength(0)
  await expect(overlay).toBeVisible()
  await expect(jsonEditor).toHaveValue(/"seconds": 90/)

  // Once applied, Ctrl+S saves what the draft said.
  await overlay.getByRole('button', { name: 'Apply to canvas' }).click()
  await jsonEditor.press('Control+s')
  await expect.poll(() => fleet.writes('PUT', '/api/workflow-definitions/ReviewWorkflow').length).toBe(1)
  const savedDef = String((fleet.writes('PUT', '/api/workflow-definitions/ReviewWorkflow')[0].body as { definition: string }).definition)
  expect(savedDef).toContain('"seconds": 90')
})

test('workflows: a run started before its definition was last saved opens on the Timeline', async ({ page }) => {
  await open(page, 'workflows', fleet => { fleet.definitions[0].updatedAt = '2026-11-12T13:00:00Z' })
  await page.locator('.attention-card', { hasText: 'ReviewWorkflow' }).locator('.attention-wf-type').click()
  const modal = page.locator('.wf-detail-modal')
  await expect(modal.getByRole('tab', { name: 'Timeline' })).toHaveAttribute('aria-selected', 'true')
  await expect(modal).not.toHaveClass(/wf-detail-modal--graph/)
  await expect(modal.locator('.wf-detail-body')).toBeVisible()

  // The graph stays one click away, and says it is drawn from the current definition.
  const graphTab = modal.getByRole('tab', { name: 'Graph' })
  await expect(graphTab).toHaveAttribute('title', /changed after this run started/)
  await graphTab.click()
  await expect(modal).toHaveClass(/wf-detail-modal--graph/)
})

// ── Comparing versions ──────────────────────────────────────────────────────────────────────────
// One comparison for the three pages that keep versions. It opens over the page from a history
// row, on what that version changed, and either side can then be any version.

const versionRow = (row: Locator, version: number): Locator =>
  row.locator('.instr-version-item', { has: row.page().locator('.instr-version-num', { hasText: new RegExp(`^v${version}$`) }) })
/** How many comparisons the page has computed: each one is recorded on its performance timeline. */
const comparisonsComputed = (page: Page) => page.evaluate(() => performance.getEntriesByName('version-compare').length)

const TEXT_COMPARED = [
  { hash: 'instructions', name: 'base', seed: (f: FakeFleet) => { f.instructions[0] = versioned('base', HANDBOOK_VERSIONS, ['alpha']) } },
  { hash: 'project-contexts', name: 'fleet', seed: (f: FakeFleet) => { f.contexts[0] = versioned('fleet', HANDBOOK_VERSIONS, ['alpha']) } },
] as const

for (const kind of TEXT_COMPARED) {
  test(`${kind.hash}: a version is compared with the one before it, with the current one, or with any other`, async ({ page }) => {
    const fleet = await open(page, kind.hash, kind.seed)
    const row = rowByName(page, kind.name)
    await row.locator('.instr-header').click()
    await versionRow(row, 3).getByRole('button', { name: 'Compare v3' }).click()

    // It opens on what v3 changed: v2 against v3, each with its date, author and reason.
    const comparison = page.getByRole('dialog', { name: `Compare versions of ${kind.name}` })
    const older = comparison.getByLabel('Older version')
    const newer = comparison.getByLabel('Newer version')
    const summary = comparison.getByRole('status')
    await expect(older).toHaveValue('2')
    await expect(newer).toHaveValue('3')
    await expect(summary).toHaveText(/v2 → v3\s*\+4\s*-4\s*2 changes/)
    await expect(comparison.getByRole('button', { name: 'What v3 changed' })).toHaveAttribute('aria-pressed', 'true')
    await expect(comparison.locator('.vc-side').first()).toContainText('owner')
    await expect(comparison.locator('.vc-side').first()).toContainText('revision 2')
    await expect(comparison.locator('.vc-side').last()).toContainText('revision 3')

    // Only the changes are drawn. Three replaced lines are one change: removed, then added, each
    // marked by a sign as well as a colour, with the words that changed picked out.
    await expect(comparison.locator('del.vc-row')).toHaveCount(4)
    await expect(comparison.locator('ins.vc-row')).toHaveCount(4)
    await expect(comparison.locator('del.vc-row').first()).toHaveText(/^20\s*-\s*A review answers one question/)
    await expect(comparison.locator('ins.vc-row').first()).toHaveText(/^20\s*\+\s*A review answers two questions/)
    await expect(comparison.locator('del.vc-row').first().locator('mark')).toHaveText(['one question'])
    await expect(comparison.locator('ins.vc-row').first().locator('mark')).toHaveText(['two questions', 'correct, and is it '])
    // Three lines of context around a change, and the rest folded until it is asked for.
    await expect(comparison.getByText('## Reviews', { exact: true })).toBeVisible()
    await expect(comparison.getByText('# Working agreement')).toHaveCount(0)
    await expect(comparison.locator('.vc-fold').first()).toContainText('16 unchanged lines')
    await comparison.getByRole('button', { name: 'Show all 16 unchanged lines' }).click()
    await expect(comparison.getByText('# Working agreement')).toBeVisible()
    await expect(comparison.locator('.vc-fold')).toHaveCount(2)

    // The steps go from change to change, bring it into view and mark it.
    const next = comparison.getByRole('button', { name: 'Next change' })
    await expect(comparison.getByRole('button', { name: 'Previous change' })).toBeDisabled()
    await next.click()
    await expect(summary).toContainText('Change 1 of 2')
    await expect(comparison.locator('.vc-at')).toHaveCount(6)
    await next.click()
    await expect(summary).toContainText('Change 2 of 2')
    await expect(comparison.locator('.vc-at')).toHaveCount(2)
    await expect(comparison.locator('.vc-at').first()).toBeInViewport()
    await expect(next).toBeDisabled()
    await comparison.getByRole('button', { name: 'Previous change' }).click()
    await expect(summary).toContainText('Change 1 of 2')

    // One press compares the same version with the one in use.
    await comparison.getByRole('button', { name: 'Against current' }).click()
    await expect(older).toHaveValue('3')
    await expect(newer).toHaveValue('4')
    await expect(summary).toHaveText(/v3 → v4\s*\+0\s*-1\s*1 change$/)
    await expect(comparison.locator('del.vc-row')).toHaveText(/No headings in short answers/)

    // Any two versions: each side is chosen freely, and a pair chosen backwards is put in order.
    await newer.selectOption('2')
    await expect(older).toHaveValue('2')
    await expect(newer).toHaveValue('3')
    await older.selectOption('1')
    await expect(summary).toContainText('v1 → v3')
    await older.selectOption('4')
    await expect(older).toHaveValue('3')
    await expect(newer).toHaveValue('4')
    await expect(summary).toContainText('v3 → v4')
    // Against nothing, every line is an added one.
    await older.selectOption({ label: 'nothing' })
    await expect(summary).toHaveText(/nothing → v4\s*\+39\s*-0\s*1 change$/)
    await expect(comparison.locator('.vc-side').first()).toContainText('Before the first version')
    await expect(comparison.locator('del.vc-row')).toHaveCount(0)
    await expect(comparison.locator('ins.vc-row')).toHaveCount(39)
    await comparison.getByRole('button', { name: 'What v3 changed' }).click()
    await expect(summary).toContainText('v2 → v3')

    // Closing puts the focus back on the row it was opened from, and nothing was written.
    const computed = await comparisonsComputed(page)
    await comparison.getByRole('button', { name: 'Close' }).click()
    await expect(comparison).toHaveCount(0)
    await expect(versionRow(row, 3).getByRole('button', { name: 'Compare v3' })).toBeFocused()
    expect(fleet.calls).toHaveLength(0)

    // With the versions still loaded, the editor beside them is typed in and nothing is compared.
    await row.locator('textarea.instr-editor').pressSequentially(' and a few more words')
    await expect(row.getByRole('button', { name: 'Save', exact: true })).toBeEnabled()
    expect(await comparisonsComputed(page)).toBe(computed)
  })

  test(`${kind.hash}: the oldest version is compared with nothing, and a press on the row opens it too`, async ({ page }) => {
    await open(page, kind.hash, kind.seed)
    const row = rowByName(page, kind.name)
    await row.locator('.instr-header').click()
    await versionRow(row, 1).locator('.instr-version-meta').click()
    const comparison = page.getByRole('dialog', { name: `Compare versions of ${kind.name}` })
    await expect(comparison.getByLabel('Older version')).toHaveValue('')
    await expect(comparison.getByRole('status')).toHaveText(/nothing → v1\s*\+39\s*-0/)
    await expect(comparison.locator('.vc-note')).toHaveCount(0)
    // The dialog has the focus, so Escape reaches it; it goes back to the row's own button.
    await expect(comparison).toBeFocused()
    await page.keyboard.press('Escape')
    await expect(comparison).toHaveCount(0)
    await expect(versionRow(row, 1).getByRole('button', { name: 'Compare v1' })).toBeFocused()

    // The current version is compared with the one before it, and has no "against current".
    await versionRow(row, 4).getByRole('button', { name: 'Compare v4' }).click()
    await expect(comparison.getByRole('status')).toContainText('v3 → v4')
    await expect(comparison.getByLabel('Newer version').locator('option:checked')).toHaveText('v4 (current)')
    await expect(comparison.getByRole('button', { name: 'Against current' })).toBeDisabled()
    // The same version on both sides is said, not drawn as an empty comparison.
    await comparison.getByLabel('Older version').selectOption('4')
    await expect(comparison.locator('.vc-note')).toHaveText('v4 is on both sides: there is nothing to compare.')
  })

  test(`${kind.hash}: the oldest version kept, when earlier ones are gone, does not claim to have written every line`, async ({ page }) => {
    // Only the newest versions are kept: here v1 and v2 have been dropped.
    await open(page, kind.hash, f => {
      kind.seed(f)
      const kept = kind.hash === 'instructions' ? f.instructions[0] : f.contexts[0]
      kept.versions = kept.versions.filter(v => v.versionNumber > 2)
    })
    const row = rowByName(page, kind.name)
    await row.locator('.instr-header').click()
    await versionRow(row, 3).getByRole('button', { name: 'Compare v3' }).click()
    const comparison = page.getByRole('dialog', { name: `Compare versions of ${kind.name}` })
    await expect(comparison.getByRole('status')).toContainText('nothing → v3')
    await expect(comparison.locator('.vc-note')).toHaveText('Versions before v3 are not kept, so every line of v3 shows as added, not only what it changed.')
    // With the one before it kept, the note goes.
    await comparison.getByLabel('Newer version').selectOption('4')
    await comparison.getByLabel('Older version').selectOption({ label: 'nothing' })
    await expect(comparison.getByRole('status')).toContainText('nothing → v4')
    await expect(comparison.locator('.vc-note')).toHaveCount(0)
  })
}

/** A definition as the orchestrator sends it: every version one line of JSON, the history newest first. */
function releaseDefinition(fleet: FakeFleet, versions: string[]) {
  const [current, ...history] = versions.map((definition, i) => ({ version: i + 1, definition })).reverse()
  fleet.definitions[0] = {
    ...fleet.definitions[0], version: current.version, definition: current.definition,
    createdAt: RELEASE_CREATED, createdBy: 'creator',
    // A history row is stamped with the write that replaced its version.
    versions: history.map(v => ({ ...v, reason: `reason for v${v.version + 1}`, createdAt: releaseWritten(v.version + 1), createdBy: `author-of-v${v.version + 1}` })),
  }
}
const RELEASE_CREATED = '2026-11-01T08:30:00Z'
/** When the write that made `version` happened: a different day for each. */
const releaseWritten = (version: number) => `2026-11-${10 + version}T12:00:00Z`

test('wf-definitions: a one-line definition is laid out and compared line by line', async ({ page }) => {
  const fleet = await open(page, 'wf-definitions', f => releaseDefinition(f, RELEASE_VERSIONS))
  const row = rowByName(page, 'ReviewWorkflow')
  await row.locator('.instr-header').click()
  // The version in use is a row of the history like the others.
  await versionRow(row, 3).getByRole('button', { name: 'Compare v3' }).click()

  const comparison = page.getByRole('dialog', { name: 'Compare versions of ReviewWorkflow' })
  const older = comparison.getByLabel('Older version')
  const newer = comparison.getByLabel('Newer version')
  const summary = comparison.getByRole('status')
  await expect(older).toHaveValue('2')
  await expect(newer.locator('option:checked')).toHaveText('v3 (current)')
  // v3 moved two steps into a loop: the loop's own six lines are the change, not the steps inside it.
  await expect(summary).toHaveText(/v2 → v3\s*\+6\s*-0\s*2 changes/)
  await expect(comparison.locator('ins.vc-row')).toHaveText([/\+\s*\{$/, /"type": "loop",$/, /"maxIterations": 3,$/, /"steps": \[$/, /\+\s*\]$/, /\+\s*\},$/])
  await expect(comparison.locator('del.vc-row')).toHaveCount(0)
  await expect(comparison.locator('.vc-note')).toHaveCount(0)
  // Each version carries the reason and the author of the write that made it.
  await expect(comparison.locator('.vc-side').last()).toContainText('reason for v3')
  await expect(comparison.locator('.vc-side').last()).toContainText('author-of-v3')
  await expect(comparison.locator('.vc-side').first()).toContainText('reason for v2')
  await expect(comparison.getByRole('button', { name: 'Against current' })).toBeDisabled()

  // A long fold opens twenty lines at a time from either end, or all at once.
  const fold = comparison.locator('.vc-fold').first()
  await expect(fold).toContainText('25 unchanged lines')
  await expect(comparison.getByText('"type": "sequence",')).toHaveCount(0)
  await fold.getByRole('button', { name: 'Show the last 20 of 25 unchanged lines' }).click()
  await expect(fold).toContainText('5 unchanged lines')
  await expect(comparison.getByText('"type": "sequence",')).toHaveCount(0)
  await fold.getByRole('button', { name: 'Show all 5 unchanged lines' }).click()
  await expect(comparison.getByText('"type": "sequence",')).toBeVisible()

  await comparison.getByRole('button', { name: 'Next change' }).click()
  await expect(summary).toContainText('Change 1 of 2')
  await expect(comparison.locator('.vc-at')).toHaveCount(4)

  // Another pair: v1 against v3 also has the longer review, with the number that changed picked out.
  await older.selectOption('1')
  await expect(summary).toContainText('v1 → v3')
  await expect(comparison.locator('del.vc-row')).toHaveText(/-\s*"timeoutMinutes": 45,/)
  await expect(comparison.locator('del.vc-row mark')).toHaveText('45')
  await expect(comparison.locator('ins.vc-row mark').first()).toHaveText('60')

  await page.keyboard.press('Escape')
  await expect(comparison).toHaveCount(0)
  await expect(versionRow(row, 3).getByRole('button', { name: 'Compare v3' })).toBeFocused()

  // From an older row: what it changed, then the same version against the current one.
  await versionRow(row, 2).locator('.instr-version-meta').click()
  await expect(summary).toContainText('v1 → v2')
  await comparison.getByRole('button', { name: 'Against current' }).click()
  await expect(summary).toContainText('v2 → v3')
  await comparison.getByRole('button', { name: 'Close' }).click()
  await expect(versionRow(row, 2).getByRole('button', { name: 'Compare v2' })).toBeFocused()
  expect(fleet.calls).toHaveLength(0)
})

test('wf-definitions: a history row and the comparison’s header say the same of a version', async ({ page }) => {
  await open(page, 'wf-definitions', f => releaseDefinition(f, RELEASE_VERSIONS))
  const row = rowByName(page, 'ReviewWorkflow')
  await row.locator('.instr-header').click()
  const comparison = page.getByRole('dialog', { name: 'Compare versions of ReviewWorkflow' })
  // The date as this browser prints it, whatever its time zone.
  const printed = (iso: string) => page.evaluate(d => new Date(d).toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' }), iso)

  // Each version is described by the write that made it; the first, by the definition's own creation, and it has no reason.
  const versions = [
    { version: 3, written: releaseWritten(3), author: 'author-of-v3', reasons: ['reason for v3'] },
    { version: 2, written: releaseWritten(2), author: 'author-of-v2', reasons: ['reason for v2'] },
    { version: 1, written: RELEASE_CREATED, author: 'creator', reasons: [] },
  ]
  for (const { version, written, author, reasons } of versions) {
    const item = versionRow(row, version)
    const date = await item.locator('.instr-version-meta span').first().getAttribute('title')
    expect(date).toBe(await printed(written))
    await expect(item.locator('.instr-version-meta span')).toHaveText([/ago$/, author])
    await expect(item.locator('.instr-version-reason')).toHaveText(reasons)

    // The comparison opens with that version as its newer side, and says of it what the row says.
    await item.getByRole('button', { name: `Compare v${version}` }).click()
    await expect(comparison.getByLabel('Newer version')).toHaveValue(String(version))
    const side = comparison.locator('.vc-side').last()
    await expect(side.locator('.vc-side-facts')).toHaveText(`${date} · ${author}`)
    await expect(side.locator('.vc-side-reason')).toHaveText(reasons)
    await page.keyboard.press('Escape')
    await expect(comparison).toHaveCount(0)
  }
})

test('wf-definitions: a version that is not JSON is compared as plain text, and the comparison says so', async ({ page }) => {
  await open(page, 'wf-definitions', f => releaseDefinition(f, ['{ "type": "sequence", not json', RELEASE_VERSIONS[0]]))
  const row = rowByName(page, 'ReviewWorkflow')
  await row.locator('.instr-header').click()
  await versionRow(row, 2).getByRole('button', { name: 'Compare v2' }).click()
  const comparison = page.getByRole('dialog', { name: 'Compare versions of ReviewWorkflow' })
  await expect(comparison.locator('.vc-note-warn')).toHaveText('v1 is not valid JSON, so the two versions are compared as plain text.')
  await expect(comparison.getByRole('status')).toHaveText(/v1 → v2\s*\+1\s*-1/)
})

test('wf-definitions: a definition of 240,000 characters compares at once, and redrawing the page behind computes nothing', async ({ page }) => {
  const fleet = await open(page, 'wf-definitions', f => releaseDefinition(f, [largeDefinition(), largeDefinition(true)]))
  const row = rowByName(page, 'ReviewWorkflow')
  await row.locator('.instr-header').click()
  const editor = row.locator('textarea.instr-editor')
  await expect(editor).toHaveValue(/release-approval/)
  await versionRow(row, 2).getByRole('button', { name: 'Compare v2' }).click()

  const comparison = page.getByRole('dialog', { name: 'Compare versions of ReviewWorkflow' })
  await expect(comparison.getByRole('status')).toHaveText(/v1 → v2\s*\+13\s*-30\s*6 changes/)
  // Seven thousand lines, of which the changes and their context are drawn.
  expect(await comparison.locator('.vc-row').count()).toBeLessThan(200)
  await expect(comparison.locator('ins.vc-row mark', { hasText: 'every' })).toHaveCount(1)
  const times = await page.evaluate(() => performance.getEntriesByName('version-compare').map(e => e.duration))
  expect(times.length).toBeGreaterThan(0)
  for (const time of times) expect(time).toBeLessThan(1000)

  // The page behind the dialog redraws: its editor changes, heartbeats arrive. None of it compares again.
  const computed = times.length
  for (const draft of ['{ not json', '{ "type": "noop" }', '{ still not json']) {
    await editor.fill(draft)
    await expect(editor).toHaveValue(draft)
  }
  await expect(row.locator('.wfd-validation-item.blocking')).toContainText('JSON parse error')
  for (let beat = 0; beat < 5; beat++) fleet.pushAgent('alpha', { currentTask: `task ${beat}` })
  await page.waitForTimeout(700)
  expect(await comparisonsComputed(page)).toBe(computed)

  // A new pair is a new comparison; the same pair again is not.
  await comparison.getByLabel('Older version').selectOption({ label: 'nothing' })
  await expect(comparison.getByRole('status')).toContainText('nothing → v2')
  // Every one of its seven thousand lines is drawn as added, and the page is still answering.
  await expect(comparison.locator('del.vc-row, div.vc-row')).toHaveCount(0)
  expect(await comparison.locator('ins.vc-row').count()).toBeGreaterThan(5000)
  const afterNewPair = await comparisonsComputed(page)
  expect(afterNewPair).toBeGreaterThan(computed)
  await comparison.getByRole('button', { name: 'Next change' }).click()
  await expect(comparison.getByRole('status')).toContainText('Change 1 of 1')
  expect(await comparisonsComputed(page)).toBe(afterNewPair)

  // Closed, there is no comparison at all: typing in the editor computes none.
  await page.keyboard.press('Escape')
  await expect(comparison).toHaveCount(0)
  await editor.pressSequentially('abc')
  await expect(editor).toHaveValue('{ still not jsonabc')
  expect(await comparisonsComputed(page)).toBe(afterNewPair)
})

test.describe('comparing versions on a phone', () => {
  test.use({ viewport: { width: 390, height: 844 } })

  test('the comparison takes the screen, and its lines wrap instead of scrolling sideways', async ({ page }) => {
    const long = 'This rule is one very long line of prose, as real instructions have, and it goes on well past any screen. '.repeat(7)
    const fleet = new FakeFleet()
    fleet.instructions[0] = versioned('base', [`# Rules\n\n${long}\n`, `# Rules\n\n${long.replace('goes on', 'runs on')}\n`], ['alpha'])
    await fleet.install(page)
    await page.goto('/#instructions')
    const row = rowByName(page, 'base')
    await row.locator('.instr-header').click()
    await versionRow(row, 2).getByRole('button', { name: 'Compare v2' }).click()
    const comparison = page.getByRole('dialog', { name: 'Compare versions of base' })
    await expect(comparison.locator('ins.vc-row mark').first()).toHaveText('runs')

    // A sheet from the bottom edge, as wide as the screen.
    const box = (await comparison.boundingBox())!
    expect([box.x, box.width, box.y + box.height]).toEqual([0, 390, 844])
    const widths = await page.evaluate(() => {
      const body = document.querySelector('.vc-body')!
      return { page: document.documentElement.scrollWidth, screen: window.innerWidth, body: body.scrollWidth, bodyBox: body.clientWidth }
    })
    expect(widths.page).toBeLessThanOrEqual(widths.screen)
    expect(widths.body).toBeLessThanOrEqual(widths.bodyBox)
    // The long line is drawn on many rows of the screen, not one.
    expect((await comparison.locator('ins.vc-row').first().boundingBox())!.height).toBeGreaterThan(100)
    // Every control is still there to press.
    for (const name of ['What v2 changed', 'Against current', 'Previous change', 'Next change', 'Close']) {
      await expect(comparison.getByRole('button', { name })).toBeInViewport()
    }
  })
})

// First-run wizard over mocked APIs, including the agent refresh before the first heartbeat.
async function openFirstRun(page: Page, chatAvailable?: boolean) {
  const fleet = new FakeFleet()
  fleet.agents = []
  const chat = new FakeChat()
  chat.agents = [{ agentName: 'cto', displayName: 'CTO', replySupported: true }]
  fleet.refuse['GET /api/setup/status'] = { status: 200, json: {
    telegram: { configured: false },
    gitHub: { configured: false },
    chatAvailable,
    providers: { claude: { connected: true, expired: false, expiresAt: null } },
  } }
  fleet.refuse['GET /api/agent-templates/cto'] = { status: 200, json: {
    tools: [{ toolName: 'Read' }], mcpEndpoints: [],
    instructions: [{ name: 'base', loadOrder: 1 }, { name: 'co-cto', loadOrder: 2 }],
  } }
  await fleet.install(page)
  await chat.install(page)
  return { fleet, chat }
}

test('first-run: waits through the first agent refresh and opens Chat with one greeting', async ({ page }) => {
  const { fleet, chat } = await openFirstRun(page, true)
  await page.goto('/')
  await page.getByRole('button', { name: 'Continue' }).click()
  await page.getByRole('button', { name: 'Skip for now' }).click()
  const refreshed = page.waitForResponse(async response => {
    if (!response.url().endsWith('/api/agents') || response.request().method() !== 'GET') return false
    const list = await response.json() as { agentName: string }[]
    return list.some(agent => agent.agentName === 'cto')
  })
  await page.getByRole('button', { name: 'Launch agent' }).click()
  await refreshed
  await expect(page.getByText('Waiting for first heartbeat…')).toBeVisible()
  await expect(page.getByRole('button', { name: 'Start chatting' })).toHaveCount(0)
  expect(fleet.writes('POST', '/api/agents')[0].body).toMatchObject({
    instructions: [{ instructionName: 'base', loadOrder: 1 }, { instructionName: 'co-cto', loadOrder: 2 }],
  })
  expect(fleet.writes('PUT', '/api/agents')).toHaveLength(0)

  fleet.pushAgent('cto', { effectiveStatus: 'idle' })
  await page.getByRole('button', { name: 'Start chatting' }).click()
  await expect(page.locator('.chat-thread-title')).toHaveText('CTO')
  const greeting = () => chat.writes('POST', /c-cto\/submissions$/)
  await expect.poll(() => greeting().map(call => (call.body as { text: string }).text)).toEqual([WELCOME_GREETING_PROMPT])
})

test('first-run: a provider is connected from the browser in step 1, by keyboard, without a terminal', async ({ page }) => {
  const { fleet } = await openFirstRun(page, true)
  const status = (connected: boolean) => ({ status: 200, json: {
    telegram: { configured: false }, gitHub: { configured: false }, chatAvailable: true,
    providers: { codex: { connected, expired: false, expiresAt: null } },
  } })
  fleet.refuse['GET /api/setup/status'] = status(false)
  let stage = 'paste'
  const sent: unknown[] = []
  await page.route(url => url.pathname.startsWith('/api/setup/providers/relogin'), async route => {
    const request = route.request()
    if (request.method() === 'POST') {
      sent.push(request.postDataJSON())
      if (!request.url().endsWith('/code')) return route.fulfill({ json: { id: 'attempt-first', stage: 'starting' } })
      stage = 'saved'
      fleet.refuse['GET /api/setup/status'] = status(true)
      return route.fulfill({ status: 204 })
    }
    if (request.method() === 'DELETE') return route.fulfill({ status: 204 })
    await route.fulfill({ json: { id: 'attempt-first', stage, url: 'https://example.test/authorize' } })
  })
  await page.goto('/')
  const card = page.locator('.wizard-option', { hasText: 'Codex (OpenAI)' })
  await expect(card.getByText('phleet auth codex')).toBeVisible()
  await expect(page.getByRole('button', { name: 'Continue' })).toBeDisabled()

  await card.getByRole('button', { name: 'Browser sign-in' }).press('Enter')
  const dialog = page.getByRole('dialog', { name: 'Browser sign-in to Codex (OpenAI)' })
  await expect(dialog.getByRole('link', { name: 'Open provider sign-in' })).toBeVisible()
  await dialog.getByLabel('Authorization code').fill('synthetic-code')
  await dialog.getByLabel('Authorization code').press('Enter')
  await expect(card.locator('.wizard-badge')).toHaveText('✓ Connected')
  expect(sent).toEqual([{ provider: 'codex' }, { code: 'synthetic-code' }])

  // Connecting the provider does not take the dialog away before it says how the sign-in ended.
  await expect(dialog.getByRole('status')).toContainText('Broadcasting update…')
  stage = 'broadcast'
  await expect(dialog.getByRole('status')).toContainText('Update broadcast')
  await dialog.getByRole('button', { name: 'Close' }).press('Enter')
  await expect(dialog).toHaveCount(0)
  await expect(card.getByRole('button', { name: /^Codex/ })).toHaveAttribute('aria-pressed', 'true')
  await page.getByRole('button', { name: 'Continue' }).click()
  await expect(page.getByRole('button', { name: 'Skip for now' })).toBeVisible()
})

test('first-run: retry template fetch, then recover a saved agent without creating it again', async ({ page }) => {
  const { fleet } = await openFirstRun(page, true)
  const template = fleet.refuse['GET /api/agent-templates/cto']
  fleet.refuse['GET /api/agent-templates/cto'] = { status: 503, json: { error: 'Unavailable' } }
  fleet.refuse['POST /api/agents'] = { status: 207, json: { message: 'Saved but startup failed.', agentName: 'cto' } }
  await page.goto('/')
  await page.getByRole('button', { name: 'Continue' }).click()
  await page.getByRole('button', { name: 'Skip for now' }).click()
  await expect(page.getByRole('button', { name: 'Launch agent' })).toBeDisabled()
  await expect(page.getByRole('alert')).toContainText('Could not load the Co-CTO template.')
  fleet.refuse['GET /api/agent-templates/cto'] = template
  await page.getByRole('button', { name: 'Retry template' }).click()
  await page.getByRole('button', { name: 'Launch agent' }).click()
  fleet.pushAgent('cto', { effectiveStatus: 'dead' })
  await expect(page.getByRole('alert')).toHaveText('Saved but startup failed.')
  await expect(page.getByRole('button', { name: 'Launch agent' })).toHaveCount(0)
  await page.getByRole('button', { name: 'Open dashboard' }).click()
  await expect(agentRow(page, 'cto')).toBeVisible()
  expect(fleet.writes('POST', '/api/agents')).toHaveLength(1)
})

test('first-run: the Co-CTO is assigned the active projects imported in Step 2, or the default when they cannot be read', async ({ page }) => {
  const { fleet } = await openFirstRun(page, true)
  fleet.refuse['GET /api/projects'] = { status: 200, json: {
    projects: [
      { name: 'web-app', description: null, currentVersion: 1, isActive: true, agents: [], repositories: ['acme/web-app'] },
      { name: 'old-site', description: null, currentVersion: 1, isActive: false, agents: [], repositories: [] },
    ],
    repositories: [], agents: [],
  } }
  await page.goto('/')
  await page.getByRole('button', { name: 'Continue' }).click()
  await page.getByRole('button', { name: 'Skip for now' }).click()
  await expect(page.locator('.wizard-summary-pills')).toContainText('Projects: fleet, web-app')
  await page.getByRole('button', { name: 'Launch agent' }).click()
  await expect.poll(() => fleet.writes('POST', '/api/agents').length).toBe(1)
  expect(fleet.writes('POST', '/api/agents')[0].body).toMatchObject({ projects: ['fleet', 'web-app'] })
})

test('first-run: a failed project read does not block launch and keeps the default project', async ({ page }) => {
  const { fleet } = await openFirstRun(page, true)
  fleet.refuse['GET /api/projects'] = { status: 503, json: { error: 'Unavailable' } }
  await page.goto('/')
  await page.getByRole('button', { name: 'Continue' }).click()
  await page.getByRole('button', { name: 'Skip for now' }).click()
  await expect(page.locator('.wizard-summary-pills')).toContainText('Projects: fleet')
  await page.getByRole('button', { name: 'Launch agent' }).click()
  await expect.poll(() => fleet.writes('POST', '/api/agents').length).toBe(1)
  expect(fleet.writes('POST', '/api/agents')[0].body).toMatchObject({ projects: ['fleet'] })
})

// Holds GET /api/projects until released, counting reads (#791).
async function slowProjects(page: Page, json: unknown) {
  let release = () => {}
  const released = new Promise<void>(resolve => { release = resolve })
  const state = { reads: 0, release }
  await page.route('**/api/projects', async route => {
    state.reads++
    await released
    await route.fulfill({ json })
  })
  return state
}

test('first-run: Launch during a slow project read waits for that same read, and sends what it answered', async ({ page }) => {
  const { fleet } = await openFirstRun(page, true)
  const projects = await slowProjects(page, { projects: [
    { name: 'fleet', description: null, currentVersion: 1, isActive: false, agents: [], repositories: [] },
    { name: 'web-app', description: null, currentVersion: 1, isActive: true, agents: [], repositories: ['acme/web-app'] },
  ], repositories: [], agents: [] })
  await page.goto('/')
  await page.getByRole('button', { name: 'Continue' }).click()
  await page.getByRole('button', { name: 'Skip for now' }).click()
  await expect(page.locator('.wizard-summary-pills')).toContainText('Projects: fleet')
  await page.getByRole('button', { name: 'Launch agent' }).click()
  expect(fleet.writes('POST', '/api/agents')).toHaveLength(0)
  projects.release()
  await expect.poll(() => fleet.writes('POST', '/api/agents').length).toBe(1)
  expect(fleet.writes('POST', '/api/agents')[0].body).toMatchObject({ projects: ['web-app'] })
  expect(projects.reads).toBe(1)
})

test('first-run: while Launch waits for the projects the form is gone, so a double click creates one agent', async ({ page }) => {
  const { fleet } = await openFirstRun(page, true)
  const projects = await slowProjects(page, { projects: [], repositories: [], agents: [] })
  await page.goto('/')
  await page.getByRole('button', { name: 'Continue' }).click()
  await page.getByRole('button', { name: 'Skip for now' }).click()
  await page.getByRole('button', { name: 'Launch agent' }).dblclick()
  await expect(page.getByRole('button', { name: 'Launch agent' })).toHaveCount(0)
  await expect(page.locator('#wizard-agent-name')).toHaveCount(0)
  projects.release()
  await expect.poll(() => fleet.writes('POST', '/api/agents').length).toBe(1)
  await expect(page.getByText('Waiting for first heartbeat…')).toBeVisible()
  expect(fleet.writes('POST', '/api/agents')).toHaveLength(1)
  expect(fleet.writes('POST', '/api/agents')[0].body).toMatchObject({ name: 'cto', projects: ['fleet'] })
})

test('first-run: saved Telegram tokens without a running fleet-telegram say how to start it', async ({ page }) => {
  const { fleet } = await openFirstRun(page, true)
  const status = (serviceRunning: boolean) => ({ status: 200, json: {
    telegram: { configured: true, serviceRunning },
    gitHub: { configured: false }, chatAvailable: true,
    providers: { claude: { connected: true, expired: false, expiresAt: null } },
  } })
  fleet.refuse['GET /api/setup/status'] = status(false)
  await page.goto('/')
  await page.getByRole('button', { name: 'Continue' }).click()
  const card = page.locator('.wizard-integration-card', { hasText: 'Telegram' })
  await expect(card.locator('.wizard-badge')).toHaveText('Not running')
  await expect(card.getByRole('status')).toContainText('phleet enable telegram')

  fleet.refuse['GET /api/setup/status'] = status(true)
  await page.reload()
  await page.getByRole('button', { name: 'Continue' }).click()
  await expect(card.locator('.wizard-badge')).toHaveText('✓ Connected')
  await expect(card.getByRole('status')).toHaveCount(0)
})

test('first-run: the boot note allows for the first provider CLI download', async ({ page }) => {
  await openFirstRun(page, true)
  await page.goto('/')
  await page.getByRole('button', { name: 'Continue' }).click()
  await page.getByRole('button', { name: 'Skip for now' }).click()
  await page.getByRole('button', { name: 'Launch agent' }).click()
  await expect(page.getByText('The first container boot downloads the provider CLI and usually takes 15–60 seconds.')).toBeVisible()
})

test('first-run: unknown Web Chat availability does not allow skipping Telegram', async ({ page }) => {
  await openFirstRun(page)
  await page.goto('/')
  await page.getByRole('button', { name: 'Continue' }).click()
  await expect(page.getByRole('heading', { name: 'Optional integrations' })).toBeVisible()
  await expect(page.getByRole('button', { name: 'Continue' })).toBeDisabled()
  await expect(page.getByRole('button', { name: 'Skip for now' })).toHaveCount(0)
})

// ── Chat ────────────────────────────────────────────────────────────────────────────────────────

async function openChat(page: Page, hash: string, prepare?: (chat: FakeChat) => void, seen?: Record<string, number>) {
  const fleet = new FakeFleet()
  const chat = new FakeChat()
  prepare?.(chat)
  await fleet.install(page)
  await chat.install(page)
  if (seen) await page.addInitScript(kept => { window.localStorage.setItem('fleet.chat.seen', JSON.stringify(kept)) }, seen)
  await page.goto(`/#${hash}`)
  // The frame, not the sidebar: on a phone the sidebar is not on screen.
  await expect(page.locator('.app-main')).toBeVisible()
  return { fleet, chat }
}

const chatAgent = (page: Page, name: string): Locator =>
  page.locator('.chat-agent', { has: page.locator('.chat-agent-name', { hasText: new RegExp(`^${name}$`) }) })

const moreActions = (row: Locator): Locator => row.getByRole('button', { name: 'More actions', exact: true })
const menuItem = (row: Locator, name: string): Locator => row.locator('.chat-more-menu').getByRole('button', { name, exact: true })

/** Open the `···` menu of a message (#996) and press one of its items. */
async function choose(row: Locator, name: string) {
  await row.hover()
  await moreActions(row).click()
  await menuItem(row, name).click()
}

/** What the `···` menu of a message has, from the top; it is closed again. */
async function offered(row: Locator): Promise<string[]> {
  await row.hover()
  if (await moreActions(row).count() === 0) return []
  await moreActions(row).click()
  const names = await row.locator('.chat-more-menu button').allTextContents()
  await row.page().keyboard.press('Escape')
  return names
}

/** A finished exchange: a message and its answer. */
function exchange(chat: FakeChat, agent: string, id: string, question: string, answer: string) {
  chat.push(agent, 'submission.text', id, { text: question })
  chat.push(agent, 'turn.started', id)
  chat.push(agent, 'turn.final', id, { text: answer, completion: 'completed' })
}

test('chat: a thread that moved on is marked in the navigation and the list; opening it clears the mark', async ({ page }) => {
  await openChat(page, 'agents', chat => {
    exchange(chat, 'alpha', 's1', 'first', 'answer one')
    exchange(chat, 'beta', 's1', 'hello', 'answer two')
  }, { alpha: 3, beta: 1 })

  // Beta's thread stands at 3 and this browser showed 1 of it: one thread with news.
  await expect(navBadge(page, 'Chat')).toHaveText('1')
  await expect(page).toHaveTitle(/^\(1\) /)

  await page.locator('.sidenav-item', { hasText: 'Chat' }).click()
  await expect(chatAgent(page, 'Beta').locator('.chat-agent-new')).toBeVisible()
  await expect(chatAgent(page, 'Alpha').locator('.chat-agent-new')).toHaveCount(0)
  // A line of each thread, and how each agent is doing, from the fleet, one hover away.
  await expect(chatAgent(page, 'Beta').locator('.chat-agent-caption')).toHaveText('answer two')
  await expect(chatAgent(page, 'Alpha').locator('.chat-agent-caption')).toHaveText('answer one')
  await expect(chatAgent(page, 'Beta')).toHaveAttribute('title', 'Working: Implement the review step')
  await expect(chatAgent(page, 'Alpha')).toHaveAttribute('title', 'Idle')

  await chatAgent(page, 'Beta').click()
  await expect(page.locator('.chat-bubble--agent')).toHaveText(/answer two/)
  await expect(navBadge(page, 'Chat')).toHaveCount(0)
  await expect(page).not.toHaveTitle(/^\(/)
  expect(await page.evaluate(() => JSON.parse(window.localStorage.getItem('fleet.chat.owner.seen')!))).toMatchObject({ beta: 3 })
  expect(await page.evaluate(() => window.localStorage.getItem('fleet.chat.seen'))).toBeNull()
})

test('chat: a browser that never opened chat does not start with every old thread marked', async ({ page }) => {
  await openChat(page, 'agents', chat => exchange(chat, 'alpha', 's1', 'old', 'older'))
  await expect(page.locator('.sidenav-item', { hasText: 'Chat' })).toBeVisible()
  await expect.poll(() => page.evaluate(() => window.localStorage.getItem('fleet.chat.owner.seen'))).toBe('{"alpha":3}')
  expect(await page.evaluate(() => window.localStorage.getItem('fleet.chat.seen'))).toBeNull()
  await expect(navBadge(page, 'Chat')).toHaveCount(0)
})

test('chat: sidebar sorts by most recent activity with alphabetical fallback and promotes on live send without losing selection', async ({ page }) => {
  const older = new Date(Date.now() - 10 * 60_000).toISOString()
  const newer = new Date(Date.now() - 5 * 60_000).toISOString()
  await openChat(page, 'chat/alpha', chat => {
    chat.agents = [
      { agentName: 'alpha', displayName: 'Alpha', replySupported: true },
      { agentName: 'beta', displayName: 'Beta', replySupported: true },
      { agentName: 'zeta', displayName: 'Zeta', replySupported: true },
      { agentName: 'delta', displayName: 'Delta', replySupported: true },
    ]
    chat.push('alpha', 'turn.final', 's1', { text: 'older', completion: 'completed' }, older)
    chat.push('beta', 'turn.final', 's2', { text: 'newest', completion: 'completed' }, newer)
  })

  // Beta (5m ago) first, Alpha (10m ago) second, then inactive agents (Delta, Zeta) alphabetically.
  await expect(page.locator('.chat-agent .chat-agent-name')).toHaveText(['Beta', 'Alpha', 'Delta', 'Zeta'])
  await expect(chatAgent(page, 'Alpha')).toHaveAttribute('aria-current', 'true')

  // Sending a new message to Alpha promotes Alpha to the top while keeping it selected.
  const input = page.getByLabel('Message Alpha')
  await input.fill('fresh message')
  await input.press('Enter')

  await expect(page.locator('.chat-bubble--you')).toHaveText('You: fresh message')
  await expect(page.locator('.chat-agent .chat-agent-name')).toHaveText(['Alpha', 'Beta', 'Delta', 'Zeta'])
  await expect(chatAgent(page, 'Alpha')).toHaveAttribute('aria-current', 'true')
})

test('chat: prompt starters fill an editable DM draft without sending and disappear after sending', async ({ page }) => {
  const { chat } = await openChat(page, 'chat/alpha')
  const chips = page.getByRole('group', { name: 'Prompt starters' }).getByRole('button')
  await expect(chips).toHaveCount(3)
  await chips.getByText('Help me plan my next task.').click()
  const input = page.getByLabel('Message Alpha')
  await expect(input).toBeFocused()
  await expect(input).toHaveValue('Help me plan my next task.')
  expect(chat.writes('POST', /\/submissions$/)).toHaveLength(0)
  await input.fill('Help me plan my next task: testing.')
  await input.press('Enter')
  await expect(page.locator('.chat-bubble--you')).toContainText('testing.')
  await expect(input).toHaveValue('')
  await expect(chips).toHaveCount(0)
})

test('chat: prompt starters mention room participants without submitting', async ({ page }) => {
  const { chat } = await openChat(page, 'chat/room%3AR1', c => { c.rooms.R1 = release() })
  const chips = page.locator('.chat-starters button')
  await expect(chips).toHaveText([/^@alpha /, /^@beta /, /^@all /])
  await chips.nth(1).click()
  const input = page.getByLabel('Message Release')
  await expect(input).toBeFocused()
  await expect(input).toHaveValue('@beta flag any blockers.')
  expect(chat.writes('POST', /\/submissions$/)).toHaveLength(0)
})

test('chat: prompt starters stay hidden for offline agents and disconnected threads', async ({ page }) => {
  const { chat } = await openChat(page, 'chat/gamma', c => {
    c.agents.push({ agentName: 'gamma', displayName: 'Gamma' })
  })
  await expect(page.locator('.chat-empty-hint')).toContainText('Gamma is offline')
  await expect(page.locator('.chat-starters')).toHaveCount(0)
  await chatAgent(page, 'Alpha').click()
  await expect(page.locator('.chat-starters')).toBeVisible()
  await chat.disconnect('c-alpha')
  await expect(page.locator('.chat-status--warn')).toBeVisible()
  await expect(page.locator('.chat-starters')).toHaveCount(0)
})

test('chat: Enter sends; a running turn shows its tools and can be stopped; the answer replaces it', async ({ page }) => {
  const { chat } = await openChat(page, 'chat/alpha')
  const input = page.getByLabel('Message Alpha')
  await input.fill('count the tests')
  await input.press('Shift+Enter')
  await input.pressSequentially('and the files')
  await input.press('Enter')

  await expect(page.locator('.chat-bubble--you')).toHaveText('You: count the tests\nand the files')
  await expect(input).toHaveValue('')
  const sent = chat.writes('POST', /\/submissions$/)
  expect(sent).toHaveLength(1)
  expect(sent[0].body).toMatchObject({ type: 'create', text: 'count the tests\nand the files' })
  expect(sent[0].body).not.toHaveProperty('attachments')
  const id = (sent[0].body as { submissionId: string }).submissionId

  chat.push('alpha', 'turn.started', id)
  chat.push('alpha', 'turn.progress', id, { activity: 'tool', toolName: 'Grep' })
  chat.push('alpha', 'turn.progress', id, { activity: 'tool', toolName: 'Read' })
  chat.push('alpha', 'turn.progress', id, { activity: 'tool', toolName: 'Read' })
  const card = page.locator('.chat-turn--live')
  await expect(card.locator('.act-head')).toContainText('Alpha is using Read…')
  // What the agent says between tools shows while the turn still runs, apart from the answer.
  chat.push('alpha', 'turn.message', id, { text: 'Counting them now.' })
  await expect(card.locator('.act-step .act-step-text')).toHaveText(['Grep', 'Read ×2', /^Counting them now\./])
  await expect(card.locator('.act-head')).toContainText('4 steps')
  await expect(page.locator('.chat-bubble--agent')).toHaveCount(0)

  await page.getByRole('button', { name: 'Stop' }).click()
  await expect.poll(() => chat.writes('POST', /:cancel$/).length).toBe(1)

  chat.push('alpha', 'turn.final', id, { text: 'There are **330** tests.', completion: 'completed' })
  await expect(card).toHaveCount(0)
  await expect(page.locator('.chat-bubble--agent strong')).toHaveText('330')
  await expect(page.getByRole('button', { name: 'Stop' })).toHaveCount(0)
})

// ── the turn's card (#876) ──────────────────────────────────────────────────

const turnCard = (page: Page): Locator => page.locator('.chat-turn')

test('chat: a turn’s card closes to one line above every ending, and opens again after a reload (AC16)', async ({ page }) => {
  const { chat } = await openChat(page, 'chat/alpha')
  // The fake chat service streams only to a page that is attached; the real one replays.
  await expect(page.locator('.chat-status--live')).toBeVisible()
  const minute = (m: number) => new Date(Date.UTC(2026, 10, 12, 12, m)).toISOString()
  const endings: [string, Record<string, unknown>, string][] = [
    ['turn.final', { text: 'Here you are.', completion: 'completed' }, 'Here you are.'],
    ['turn.error', { message: 'It broke.' }, 'It broke.'],
    ['turn.canceled', { reason: 'user' }, 'Stopped.'],
    ['turn.outcome_unknown', { reason: 'turn_reaped' }, 'The outcome could not be confirmed'],
  ]
  for (const [i, [kind, payload]] of endings.entries()) {
    const id = `s${i}`
    chat.push('alpha', 'submission.text', id, { text: `question ${i}` }, minute(0))
    chat.push('alpha', 'turn.started', id, {}, minute(0))
    chat.push('alpha', 'turn.message', id, { text: `Looking at ${i}.` }, minute(1))
    chat.push('alpha', 'turn.progress', id, { activity: 'tool', toolName: 'Read' }, minute(1))
    await expect(page.locator('.chat-turn--live .act-step')).toHaveCount(2)
    // One the reader closed and opened again closes with its turn like any other.
    await page.locator('.chat-turn--live .act-head').click()
    await expect(page.locator('.act-step')).toHaveCount(0)
    await page.locator('.chat-turn--live .act-head').click()
    await expect(page.locator('.act-step')).toHaveCount(2)
    chat.push('alpha', kind, id, payload, minute(2))
    await expect(page.locator('.chat-turn--live')).toHaveCount(0)
    await expect(turnCard(page)).toHaveCount(i + 1)
    await expect(page.locator('.act-step')).toHaveCount(0)
  }
  // A turn that did nothing on the way leaves no line.
  exchange(chat, 'alpha', 's9', 'and this?', 'At once.')
  await expect(needleBubble(page, 'At once.')).toBeVisible()

  await page.reload()
  await expect(needleBubble(page, 'At once.')).toBeVisible()
  await expect(turnCard(page).locator('.chat-turn-count')).toHaveText(['2 steps', '2 steps', '2 steps', '2 steps'])
  await expect(turnCard(page).locator('.chat-turn-time')).toHaveText(['2:00', '2:00', '2:00', '2:00'])
  await expect(page.locator('.act-step')).toHaveCount(0)
  for (const [i, [, , said]] of endings.entries()) {
    const card = turnCard(page).nth(i)
    await expect(card.locator('xpath=following-sibling::*[1]')).toContainText(said)
    await card.locator('.act-head').click()
    await expect(card.locator('.act-step .act-step-text')).toHaveText([new RegExp(`^Looking at ${i}\\.`), 'Read'])
    await card.locator('.act-head').click()
    await expect(card.locator('.act-step')).toHaveCount(0)
  }
})

test('chat: a card opened at the end of a thread is not scrolled away by what arrives next', async ({ page }) => {
  const { chat } = await openChat(page, 'chat/alpha', c => {
    c.push('alpha', 'submission.text', 's1', { text: 'go' })
    c.push('alpha', 'turn.started', 's1')
    for (let i = 0; i < 80; i++) c.push('alpha', 'turn.progress', 's1', { activity: 'tool', toolName: `Tool${i}` })
    c.push('alpha', 'turn.final', 's1', { text: 'Done.', completion: 'completed' })
  })
  await turnCard(page).locator('.act-head').click()
  await expect(page.locator('.act-step')).toHaveCount(80)
  await expect(page.locator('.chat-status--live')).toBeVisible()
  chat.push('alpha', 'turn.recovered_answer', '', { text: 'By the way.', proactive: true })
  await expect(page.getByRole('button', { name: 'New messages' })).toBeVisible()
  await expect(turnCard(page).locator('.act-head')).toBeInViewport()
  // Closed again, the thread is at its end and follows what arrives.
  await turnCard(page).locator('.act-head').click()
  await expect(page.locator('.chat-latest')).toHaveCount(0)
})

test('chat: an older turn whose tools expired still opens to its messages', async ({ page }) => {
  await openChat(page, 'chat/alpha', c => {
    c.push('alpha', 'submission.text', 's1', { text: 'fix it' }, '2026-11-01T12:00:00Z')
    c.push('alpha', 'turn.started', 's1', {}, '2026-11-01T12:00:00Z')
    c.push('alpha', 'turn.message', 's1', { text: 'Reading it first.' }, '2026-11-01T12:00:05Z')
    c.push('alpha', 'turn.progress', 's1', { activity: 'tool', toolName: 'Read' }, '2026-11-01T12:00:05Z')
    c.push('alpha', 'turn.final', 's1', { text: 'Fixed.', completion: 'completed' }, '2026-11-01T12:02:10Z')
    c.events['c-alpha'] = c.events['c-alpha'].filter(e => e.kind !== 'turn.progress')
  })
  await expect(turnCard(page).locator('.chat-turn-count')).toHaveText('1 message')
  await expect(turnCard(page).locator('.chat-turn-time')).toHaveText('2:10')
  await turnCard(page).locator('.act-head').click()
  await expect(page.locator('.act-step .act-step-text')).toHaveText(/^Reading it first\./)
})

test('chat: a member’s page never asks for the fleet’s activity, and a thread shows no step of another (AC17)', async ({ page }) => {
  const fleet = new FakeFleet()
  const chat = new FakeChat()
  await fleet.install(page)
  await chat.install(page)
  await page.route('**/api/auth/session', route => route.fulfill({ json: {
    authRequired: true, signedIn: true, kind: 'browser', userId: 'u_m1', displayName: 'Member One', role: 'member', allowedAgents: ['alpha', 'beta'], deviceId: 'd2',
  } }))
  const asked: string[] = []
  page.on('request', request => asked.push(new URL(request.url()).pathname))
  chat.push('alpha', 'submission.text', 's1', { text: 'go' })
  chat.push('alpha', 'turn.started', 's1')
  chat.push('alpha', 'turn.message', 's1', { text: 'Only in alpha.' })
  chat.push('alpha', 'turn.progress', 's1', { activity: 'tool', toolName: 'Grep' })
  chat.push('beta', 'submission.text', 's1', { text: 'go on' })
  chat.push('beta', 'turn.started', 's1')
  chat.push('beta', 'turn.progress', 's1', { activity: 'tool', toolName: 'Edit' })

  await page.goto('/#chat/alpha')
  await expect(page.locator('.member-main')).toBeVisible()
  await expect(page.locator('.act-step .act-step-text')).toHaveText([/^Only in alpha\./, 'Grep'])
  await chatAgent(page, 'Beta').click()
  await expect(page.locator('.act-step .act-step-text')).toHaveText(['Edit'])
  await expect(page.locator('.chat-turn .act-head')).toContainText('Beta is using Edit…')
  await expect(page.locator('.chat-status--live')).toBeVisible()
  // Alpha goes on underneath: nothing of it comes here.
  chat.push('alpha', 'turn.progress', 's1', { activity: 'tool', toolName: 'Bash' })
  chat.push('beta', 'turn.final', 's1', { text: 'Edited.', completion: 'completed' })
  await expect(turnCard(page).locator('.act-head')).toContainText('1 step')
  await turnCard(page).locator('.act-head').click()
  await expect(page.locator('.act-step .act-step-text')).toHaveText(['Edit'])

  expect(asked).toContain('/api/chat/agents')
  expect(asked.filter(path => path.includes('activity') && path.startsWith('/api'))).toEqual([])
  expect(fleet.activitySocket).toBeUndefined()
})

test('chat: a search match or a quote inside a closed card opens it and scrolls to it (AC18)', async ({ page }) => {
  const { chat } = await openChat(page, 'chat/alpha', c => {
    const turn = (i: number, said: string, tools: number) => {
      c.push('alpha', 'submission.text', `s${i}`, { text: `question ${i}` })
      c.push('alpha', 'turn.started', `s${i}`)
      c.push('alpha', 'turn.message', `s${i}`, { text: said })
      for (let n = 0; n < tools; n++) c.push('alpha', 'turn.progress', `s${i}`, { activity: 'tool', toolName: n % 2 ? 'Read' : 'Bash' })
      c.push('alpha', 'turn.final', `s${i}`, { text: `answer ${i}`, completion: 'completed' })
    }
    // The first turn is so long that a window around its message ends before the turn does.
    turn(1, 'the early needle', 70)
    for (let i = 2; i <= 60; i++) turn(i, i === 50 ? 'the late needle' : `step of ${i}`, 1)
  })
  await expect(needleBubble(page, 'answer 60')).toBeVisible()
  await expect(page.locator('.act-step')).toHaveCount(0)
  await page.getByRole('button', { name: 'Search this chat' }).click()
  const input = page.getByRole('searchbox', { name: 'Search this chat' })
  await input.fill('needle')
  await input.press('Enter')

  const said = (text: string) => page.locator('.act-step', { hasText: text })
  await expect(page.locator('.chat-search-count')).toHaveText('1 of 2')
  await expect(said('the late needle')).toBeInViewport()
  await expect(page.locator('.chat-row--flash')).toContainText('the late needle')
  await expect(page.locator('.act-card.is-open')).toHaveCount(1)

  await page.getByRole('button', { name: 'Older match' }).click()
  await expect(said('the early needle')).toBeInViewport()
  const early = page.locator('.act-card', { has: said('the early needle') })
  await expect(page.locator('.chat-turn--live')).toHaveCount(0)
  await expect(early.locator('.act-head')).toHaveText(/^\d+\+ steps$/)
  // Reading on to where the turn ends leaves the card open.
  await page.locator('.chat-scroll').evaluate(el => { el.scrollTop = el.scrollHeight })
  await expect(needleBubble(page, 'answer 1')).toHaveCount(1)
  await expect(early.locator('.act-head')).toContainText('71 steps')
  await expect(said('the early needle')).toHaveCount(1)
  await page.getByRole('button', { name: 'Close search' }).click()

  // A reply to what was said inside a turn: its quote opens that turn.
  chat.push('alpha', 'submission.text', 's90', { text: 'why that?', replyToEventId: `c-alpha-e${chat.events['c-alpha'].find(e => (e.payload as { text?: string }).text === 'step of 55')!.seq}` })
  const latest = page.getByRole('button', { name: /Jump to latest|Latest|New messages/ })
  if (await latest.count()) await latest.click()
  await expect(said('step of 55')).toHaveCount(0)
  await page.locator('.chat-quote', { hasText: 'step of 55' }).click()
  await expect(said('step of 55')).toBeInViewport()
})

test('chat: a picture is reserved, sent up with its own token, named by the message, and shown from the thread', async ({ page }) => {
  const { chat } = await openChat(page, 'chat/alpha')
  await page.locator('#chat-file-picker').setInputFiles({ name: 'shot.png', mimeType: 'image/png', buffer: PIXEL })
  await expect(page.locator('.chat-draft-file img')).toBeVisible()
  // A picture alone is a message.
  await page.getByRole('button', { name: 'Send' }).click()

  await expect(page.locator('.chat-row--you .chat-picture img')).toHaveAttribute('src', '/v1/attachments/att-1/content')
  await expect(page.locator('.chat-draft-file')).toHaveCount(0)

  const reserve = chat.writes('POST', /\/attachments$/)
  expect(reserve).toHaveLength(1)
  expect(reserve[0].body).toMatchObject({ kind: 'image', contentType: 'image/png', byteSize: PIXEL.length, fileName: 'shot.png' })
  expect((reserve[0].body as { sha256: string }).sha256).toMatch(/^[0-9a-f]{64}$/)
  const upload = chat.writes('PUT', /\/content$/)
  expect(upload.map(u => [u.path, u.headers.authorization, u.headers['content-type'], u.body])).toEqual([
    ['/v1/attachments/att-1/content', 'Bearer token-att-1', 'image/png', PIXEL.length],
  ])
  expect(chat.writes('POST', /\/submissions$/)[0].body).toMatchObject({ text: '', attachments: [{ attachmentId: 'att-1', kind: 'image' }] })
})

test('chat: a file that is not a picture goes up as a file and is shown as a link that saves it', async ({ page }) => {
  const { chat } = await openChat(page, 'chat/alpha')
  await page.locator('#chat-file-picker').setInputFiles({ name: 'notes.pdf', mimeType: 'application/pdf', buffer: Buffer.from('%PDF-1.7 notes') })
  // Named, not drawn, before it is sent.
  await expect(page.locator('.chat-draft-file--named')).toContainText('notes.pdf')
  await page.getByLabel('Message Alpha').fill('read this')
  await page.getByRole('button', { name: 'Send' }).click()

  const link = page.locator('.chat-row--you a.chat-file')
  await expect(link).toContainText('notes.pdf')
  expect(chat.writes('POST', /\/attachments$/)[0].body).toMatchObject({ kind: 'file', fileName: 'notes.pdf', byteSize: 14 })
  expect(chat.writes('POST', /\/submissions$/)[0].body).toMatchObject({ text: 'read this', attachments: [{ attachmentId: 'att-1', kind: 'file' }] })
  await expect(link).toHaveAttribute('href', '/v1/attachments/att-1/content')
  await expect(link).toHaveAttribute('download', 'notes.pdf')
  // It is never drawn in the page.
  await expect(page.locator('.chat-row--you .chat-picture')).toHaveCount(0)
})

test('chat: files in messages and answers show by their type: a picture, a player with a save link, or a card; a gone one says so', async ({ page }) => {
  const files = (prefix: string) => [
    { attachmentId: `${prefix}img`, kind: 'image', contentType: 'image/png', byteSize: PIXEL.length, fileName: 'shot.png' },
    { attachmentId: `${prefix}vid`, kind: 'video', contentType: 'video/mp4', byteSize: 2048, fileName: 'clip.mp4' },
    { attachmentId: `${prefix}aud`, kind: 'audio', contentType: 'audio/mpeg', byteSize: 4096, fileName: 'note.mp3' },
    { attachmentId: `${prefix}pdf`, kind: 'document', contentType: 'application/pdf', byteSize: 14, fileName: 'notes.pdf' },
    { attachmentId: `${prefix}bin`, kind: 'other', contentType: 'application/octet-stream', byteSize: 3, fileName: 'data.bin' },
  ]
  const { chat } = await openChat(page, 'chat/alpha', c => {
    for (const id of ['uvid', 'uaud', 'avid', 'aaud']) c.heldFiles.add(id)
    c.push('alpha', 'submission.text', 's1', { text: 'mine', attachments: files('u') })
    c.push('alpha', 'turn.started', 's1')
    c.push('alpha', 'turn.final', 's1', { text: 'theirs', completion: 'completed', attachments: files('a') })
  })

  for (const [side, prefix] of [['you', 'u'], ['agent', 'a']]) {
    const row = page.locator(`.chat-row--${side}`)
    const path = (id: string) => `/v1/attachments/${prefix}${id}/content`
    await expect(row.locator('.chat-picture img')).toHaveAttribute('src', path('img'))
    const video = row.locator('video')
    await expect(video).toHaveAttribute('src', path('vid'))
    await expect(video).toHaveAttribute('controls', '')
    await expect(video).toHaveAttribute('playsinline', '')
    await expect(video).toHaveAttribute('preload', 'metadata')
    const audio = row.locator('audio')
    await expect(audio).toHaveAttribute('src', path('aud'))
    await expect(audio).toHaveAttribute('controls', '')
    await expect(audio).toHaveAttribute('preload', 'metadata')
    // A player comes with a link that saves the file; a PDF and anything else are only that link.
    await expect(row.locator('a.chat-media-save')).toHaveCount(2)
    await expect(row.locator('a.chat-media-save').first()).toHaveAttribute('download', 'clip.mp4')
    await expect(row.locator('a.chat-media-save').last()).toHaveAttribute('download', 'note.mp3')
    await expect(row.locator('a.chat-file')).toHaveText([/notes\.pdf/, /data\.bin/])
    await expect(row.locator('a.chat-file').first()).toHaveAttribute('href', path('pdf'))
  }

  // A file the chat service no longer has is said to be gone, in place of its player.
  chat.goneFiles.add('gvid')
  chat.push('alpha', 'submission.text', 's2', { text: 'again' })
  chat.push('alpha', 'turn.final', 's2', {
    text: 'an old one', completion: 'completed',
    attachments: [{ attachmentId: 'gvid', kind: 'video', contentType: 'video/webm', byteSize: 9, fileName: 'old.webm' }],
  })
  await expect(page.locator('.chat-row--agent .chat-file--gone')).toHaveText('old.webm is no longer available')
  await expect(page.locator('video[src="/v1/attachments/gvid/content"]')).toHaveCount(0)
})

test('chat: loaded images open in a keyboard-accessible gallery with explicit download', async ({ page }) => {
  const { chat } = await openChat(page, 'chat/alpha')
  await expect(page.getByText('No messages yet.')).toBeVisible()
  const png = await page.evaluate(() => {
    const canvas = document.createElement('canvas')
    canvas.width = 1600
    canvas.height = 1200
    const context = canvas.getContext('2d')!
    context.fillStyle = '#2356a1'
    context.fillRect(0, 0, canvas.width, canvas.height)
    return canvas.toDataURL().split(',')[1]
  })
  await page.route('**/v1/attachments/diagram/content', route => route.fulfill({
    contentType: 'image/png', headers: { 'Content-Disposition': 'attachment; filename="diagram.png"' },
    body: Buffer.from(png, 'base64'),
  }))
  const image = (attachmentId: string) => ({
    attachmentId, kind: 'image', contentType: 'image/png', byteSize: 2048, fileName: `${attachmentId}.png`,
  })
  chat.goneFiles.add('expired')
  chat.heldFiles.add('pending')
  chat.push('alpha', 'submission.text', 's1', { text: 'Diagram', attachments: [image('diagram'), image('expired')] })
  chat.push('alpha', 'turn.final', 's1', {
    text: 'Reply', completion: 'completed', attachments: [image('reply'), image('pending')],
  })
  await expect(page.getByText('expired.png is no longer available')).toBeVisible()
  await expect.poll(() => page.getByRole('img', { name: 'reply.png' }).evaluate(img =>
    (img as HTMLImageElement).naturalWidth)).toBeGreaterThan(0)
  const opener = page.getByRole('button', { name: 'View diagram.png' })
  const downloads: string[] = []
  page.on('download', file => downloads.push(file.suggestedFilename()))
  await opener.click()

  const dialog = page.getByRole('dialog', { name: 'Image viewer' })
  const stage = dialog.locator('.chat-lightbox-stage')
  const displayed = dialog.getByRole('img')
  const close = dialog.getByRole('button', { name: 'Close image viewer' })
  const size = () => displayed.evaluate(img => img.getBoundingClientRect().width)
  await expect(close).toBeFocused()
  await expect(dialog).toHaveAttribute('aria-modal', 'true')
  await expect(dialog.getByText('1 / 2')).toBeVisible()
  await expect(dialog.getByText('2 KB')).toBeVisible()
  expect(downloads).toEqual([])
  const save = dialog.getByRole('link', { name: 'Download diagram.png' })
  await expect(save).toHaveAttribute('download', 'diagram.png')
  await expect(save).toHaveAttribute('href', '/v1/attachments/diagram/content')

  const fitted = await size()
  expect(fitted).toBeLessThan(1600)
  await dialog.getByRole('button', { name: 'Zoom in' }).click()
  await expect.poll(size).toBeGreaterThan(fitted)
  const box = (await stage.boundingBox())!
  const scroll = () => stage.evaluate(el => el.scrollTop)
  const beforeDrag = await scroll()
  await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2)
  await page.mouse.down()
  await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2 - 90, { steps: 4 })
  await page.mouse.up()
  await expect.poll(scroll).toBeGreaterThan(beforeDrag)
  await dialog.getByRole('button', { name: 'Zoom out' }).click()
  await expect.poll(size).toBeCloseTo(fitted, 0)
  await dialog.getByRole('button', { name: 'Actual size' }).click()
  await expect.poll(size).toBe(1600)
  await page.keyboard.press('0')
  await expect.poll(size).toBeCloseTo(fitted, 0)
  await displayed.dblclick()
  await expect.poll(size).toBeGreaterThan(fitted)
  await displayed.dblclick()
  await expect.poll(size).toBeCloseTo(fitted, 0)
  await displayed.hover()
  await page.keyboard.down('Control')
  await page.mouse.wheel(0, -120)
  await page.keyboard.up('Control')
  await expect.poll(size).toBeGreaterThan(fitted)

  await dialog.getByRole('button', { name: 'Next image' }).click()
  await expect(dialog.getByText('2 / 2')).toBeVisible()
  await expect(displayed).toHaveAttribute('alt', 'reply.png')
  await page.keyboard.press('ArrowLeft')
  await expect(displayed).toHaveAttribute('alt', 'diagram.png')
  await expect.poll(size).toBeCloseTo(fitted, 0)
  await page.keyboard.press('ArrowRight')
  await expect(displayed).toHaveAttribute('alt', 'reply.png')
  await dialog.getByRole('button', { name: 'Previous image' }).click()
  await expect(displayed).toHaveAttribute('alt', 'diagram.png')
  await page.keyboard.press('Escape')
  await expect(dialog).toHaveCount(0)
  await expect(opener).toBeFocused()

  await opener.click()
  await close.click()
  await expect(dialog).toHaveCount(0)
  await opener.click()
  await stage.click({ position: { x: 2, y: 2 } })
  await expect(dialog).toHaveCount(0)
  await expect(opener).toBeFocused()
})

test('chat: a deployment with files off says so once and stops offering them; the words are kept', async ({ page }) => {
  const { chat } = await openChat(page, 'chat/alpha', c => { c.filesOn = false })
  await page.getByLabel('Message Alpha').fill('look at this')
  await page.locator('#chat-file-picker').setInputFiles({ name: 'shot.png', mimeType: 'image/png', buffer: PIXEL })
  await page.getByRole('button', { name: 'Send' }).click()

  await expect(page.locator('.chat-meta--error')).toContainText('files in chat switched off')
  await expect(page.getByRole('button', { name: 'Attach files' })).toHaveCount(0)
  // Nothing was sent without its picture, and the failed message can be taken back out.
  expect(chat.writes('POST', /\/submissions$/)).toHaveLength(0)
  await expect(page.locator('.chat-bubble--failed')).toHaveText('You: look at this')
})

test('chat: replying to an answer names it to the chat service and shows what was answered above the reply', async ({ page }) => {
  const { chat } = await openChat(page, 'chat/alpha', c => exchange(c, 'alpha', 's1', 'is it broken?', 'Yes. Want me to open a PR?'))

  await page.locator('.chat-row--agent').hover()
  await page.locator('.chat-row--agent').getByRole('button', { name: 'Reply', exact: true }).click()
  await expect(page.locator('.chat-replying')).toContainText('Replying to Alpha')
  await expect(page.locator('.chat-replying-quote')).toHaveText('Yes. Want me to open a PR?')
  // The cursor is where the answer goes.
  await expect(page.getByLabel('Message Alpha')).toBeFocused()

  await page.keyboard.type('yes please')
  await page.keyboard.press('Enter')

  const reply = page.locator('.chat-row--you').last()
  await expect(reply.locator('.chat-quote-who')).toHaveText('Alpha')
  await expect(reply.locator('.chat-quote-text')).toHaveText('Yes. Want me to open a PR?')
  await expect(page.locator('.chat-replying')).toHaveCount(0)
  // The answer's event id (the third event of the thread), not its text, is what is sent.
  expect(chat.writes('POST', /\/submissions$/)[0].body).toMatchObject({ text: 'yes please', replyToEventId: 'c-alpha-e3' })

  // Escape takes a started reply back.
  await page.locator('.chat-row--agent').hover()
  await page.locator('.chat-row--agent').getByRole('button', { name: 'Reply', exact: true }).click()
  await page.keyboard.press('Escape')
  await expect(page.locator('.chat-replying')).toHaveCount(0)
})

test('chat: an incompatible runtime has no Reply action but still accepts a new message', async ({ page }) => {
  const { chat } = await openChat(page, 'chat/alpha', c => {
    c.agents[0].replySupported = false
    exchange(c, 'alpha', 's1', 'an earlier question', 'an earlier answer')
  })
  await expect(page.locator('.chat-row--agent')).toBeVisible()
  await expect(page.getByRole('button', { name: 'Reply', exact: true })).toHaveCount(0)
  await page.locator('.chat-composer textarea').fill('a new message')
  await page.getByRole('button', { name: 'Send', exact: true }).click()
  await expect.poll(() => chat.writes('POST', /\/submissions$/).length).toBe(1)
  expect((chat.writes('POST', /\/submissions$/)[0].body as { replyToEventId?: string }).replyToEventId ?? null).toBeNull()
})

test('chat: a long thread opens at its end and reads older messages above without moving what is on screen', async ({ page }) => {
  const { chat } = await openChat(page, 'chat/alpha', c => {
    // 150 exchanges, two events each: seqs 1..300.
    for (let i = 1; i <= 150; i++) {
      c.push('alpha', 'submission.text', `s${i}`, { text: `question ${i}` })
      c.push('alpha', 'turn.final', `s${i}`, { text: `answer ${i}`, completion: 'completed' })
    }
  })
  const bubble = (text: string) => page.locator('.chat-bubble', { hasText: new RegExp(`: ${text}$`) })
  await expect(bubble('answer 150')).toBeVisible()
  // Only the newest page was read: exchanges 101 to 150.
  await expect(bubble('question 101')).toHaveCount(1)
  await expect(bubble('question 100')).toHaveCount(0)
  const reads = () => chat.calls.filter(c => c.method === 'GET' && c.path.endsWith('/events')).map(c => c.search)
  expect(reads()[0]).toBe('?beforeSeq=301&limit=100')

  // Read a little way up, then ask for the page above: what was on screen stays where it was.
  const log = page.locator('.chat-scroll')
  await log.evaluate(el => { el.scrollTop = 400 })
  // scrollTop changes before onScroll records the reading position and unpins the tail.
  await expect(page.locator('.chat-latest')).toBeVisible()
  const anchor = bubble('question 103')
  const before = (await anchor.boundingBox())!.y
  await page.evaluate(() => (document.querySelector('.chat-older button') as HTMLButtonElement).click())
  await expect(bubble('question 51')).toHaveCount(1)
  expect(Math.abs((await anchor.boundingBox())!.y - before)).toBeLessThan(3)
  expect(reads()).toContain('?beforeSeq=201&limit=100')

  // Up to the start: then there is nothing above and no control for it.
  await page.evaluate(() => (document.querySelector('.chat-older button') as HTMLButtonElement).click())
  await expect(bubble('question 1')).toHaveCount(1)
  await expect(page.locator('.chat-older')).toHaveCount(0)
  await expect(page.locator('.chat-bubble--you')).toHaveCount(150)

  // A message arriving now is followed only by a reader at the bottom; this one is not yanked down.
  await log.evaluate(el => { el.scrollTop = 0 })
  chat.push('alpha', 'turn.final', 's150', { text: 'one more', completion: 'completed' })
  await expect(page.getByRole('button', { name: 'New messages' })).toBeVisible()
  expect(await log.evaluate(el => el.scrollTop)).toBeLessThan(50)
})

test('chat: search finds a message, jumps to an old one around it, and returns to the live end', async ({ page }) => {
  const { chat } = await openChat(page, 'chat/alpha', c => {
    // 150 exchanges, two events each: seqs 1..300. Two of them mention a needle.
    for (let i = 1; i <= 150; i++) {
      const question = i === 20 ? 'find the needle here' : i === 130 ? 'another NEEDLE' : `question ${i}`
      c.push('alpha', 'submission.text', `s${i}`, { text: question })
      c.push('alpha', 'turn.final', `s${i}`, { text: `answer ${i}`, completion: 'completed' })
    }
  })
  const bubble = (text: string) => page.locator('.chat-bubble', { hasText: new RegExp(`: ${text}$`) })
  await expect(bubble('answer 150')).toBeVisible()

  // Ctrl+F from the composer opens this search, not the browser's.
  await page.getByLabel('Message Alpha').press('Control+f')
  const input = page.getByRole('searchbox', { name: 'Search this chat' })
  await expect(input).toBeFocused()
  await input.fill('needle')
  await input.press('Enter')

  // The newest match is on the page already: shown where it is.
  await expect(page.locator('.chat-search-count')).toHaveText('1 of 2')
  await expect(bubble('another NEEDLE')).toBeInViewport()
  await expect(page.getByRole('button', { name: 'Jump to latest' })).toHaveCount(0)
  const reads = () => chat.calls.filter(c => c.method === 'GET' && c.path.endsWith('/events')).map(c => c.search)

  // The older match is not: the stretch around it is read, shown, and the match lit.
  await page.getByRole('button', { name: 'Older match' }).click()
  await expect(page.locator('.chat-search-count')).toHaveText('2 of 2')
  await expect(bubble('find the needle here')).toBeInViewport()
  await expect(page.locator('.chat-row--flash')).toContainText('find the needle here')
  expect(reads()).toContain('?aroundSeq=39&limit=100')
  await expect(bubble('answer 150')).toHaveCount(0)
  await expect(page.getByRole('button', { name: 'Jump to latest' })).toBeVisible()
  await expect(page.getByRole('button', { name: 'Older match' })).toBeDisabled()

  // Back to the newer match: it is in the live end's page, so the stretch is left.
  await page.getByRole('button', { name: 'Newer match' }).click()
  await expect(bubble('another NEEDLE')).toBeInViewport()
  await expect(page.getByRole('button', { name: 'Jump to latest' })).toHaveCount(0)

  // Down from the old stretch, page by page, until it meets the live end: one thread again.
  await page.getByRole('button', { name: 'Older match' }).click()
  await expect(bubble('find the needle here')).toBeInViewport()
  await expect(async () => {
    await page.evaluate(() => [...document.querySelectorAll('.chat-older button')]
      .find(b => b.textContent === 'Load newer messages')?.dispatchEvent(new MouseEvent('click', { bubbles: true })))
    await expect(page.getByRole('button', { name: 'Jump to latest' })).toHaveCount(0, { timeout: 500 })
  }).toPass({ timeout: 10_000 })
  await expect(page.locator('.chat-bubble--you')).toHaveCount(150)
  expect(reads().filter(r => r.startsWith('?afterSeq=')).length).toBeGreaterThan(1)

  await page.getByRole('button', { name: 'Close search' }).click()
  await expect(page.getByRole('search')).toHaveCount(0)
})

test('chat: Jump to latest leaves an old stretch for the live end at its bottom', async ({ page }) => {
  await openChat(page, 'chat/alpha', c => {
    for (let i = 1; i <= 150; i++) {
      c.push('alpha', 'submission.text', `s${i}`, { text: i === 5 ? 'the early bird' : `question ${i}` })
      c.push('alpha', 'turn.final', `s${i}`, { text: `answer ${i}`, completion: 'completed' })
    }
  })
  const bubble = (text: string) => page.locator('.chat-bubble', { hasText: new RegExp(`: ${text}$`) })
  await page.getByRole('button', { name: 'Search this chat' }).click()
  await page.getByRole('searchbox', { name: 'Search this chat' }).fill('early bird')
  await page.getByRole('searchbox', { name: 'Search this chat' }).press('Enter')
  await expect(bubble('the early bird')).toBeInViewport()
  await expect(bubble('answer 150')).toHaveCount(0)

  await page.getByRole('button', { name: 'Jump to latest' }).click()
  await expect(bubble('answer 150')).toBeInViewport()
  await expect(page.getByRole('button', { name: 'Jump to latest' })).toHaveCount(0)
  const log = page.locator('.chat-scroll')
  expect(await log.evaluate(el => el.scrollHeight - el.scrollTop - el.clientHeight)).toBeLessThan(40)
})

/** A thread of 150 exchanges with a needle in three of them: one on the live page, two further up. */
function manyNeedles(c: FakeChat) {
  for (let i = 1; i <= 150; i++) {
    const question = i === 130 ? 'needle on the live page' : i === 70 ? 'needle in the middle' : i === 20 ? 'needle near the start' : `question ${i}`
    c.push('alpha', 'submission.text', `s${i}`, { text: question })
    c.push('alpha', 'turn.final', `s${i}`, { text: `answer ${i}`, completion: 'completed' })
  }
}

async function openNeedles(page: Page) {
  const opened = await openChat(page, 'chat/alpha', manyNeedles)
  await page.getByRole('button', { name: 'Search this chat' }).click()
  const input = page.getByRole('searchbox', { name: 'Search this chat' })
  await input.fill('needle')
  await input.press('Enter')
  await expect(page.locator('.chat-search-count')).toHaveText('1 of 3')
  return opened
}

const needleBubble = (page: Page, text: string) => page.locator('.chat-bubble', { hasText: new RegExp(`: ${text}$`) })

test('chat: a slow jump to an old match does not undo pressing Newer', async ({ page }) => {
  const { chat } = await openNeedles(page)
  let release = () => {}
  chat.aroundGate = new Promise<void>(resolve => { release = resolve })

  await page.getByRole('button', { name: 'Older match' }).click()
  await expect.poll(() => chat.calls.some(c => c.search.startsWith('?aroundSeq='))).toBe(true)
  await page.getByRole('button', { name: 'Newer match' }).click()
  await expect(page.locator('.chat-search-count')).toHaveText('1 of 3')
  await expect(needleBubble(page, 'needle on the live page')).toBeInViewport()

  release()
  // Give the held answer every chance to land; the choice made after it stands.
  await page.waitForTimeout(300)
  await expect(page.getByRole('button', { name: 'Jump to latest' })).toHaveCount(0)
  await expect(needleBubble(page, 'needle in the middle')).toHaveCount(0)
  await expect(page.locator('.chat-search-count')).toHaveText('1 of 3')
})

test('chat: a slow jump to an old match does not undo Jump to latest', async ({ page }) => {
  const { chat } = await openNeedles(page)
  await page.getByRole('button', { name: 'Older match' }).click()
  await expect(needleBubble(page, 'needle in the middle')).toBeInViewport()
  await expect(page.getByRole('button', { name: 'Jump to latest' })).toBeVisible()

  let release = () => {}
  chat.aroundGate = new Promise<void>(resolve => { release = resolve })
  const reads = () => chat.calls.filter(c => c.search.startsWith('?aroundSeq=')).length
  const before = reads()
  await page.getByRole('button', { name: 'Older match' }).click()
  await expect.poll(reads).toBe(before + 1)
  await page.getByRole('button', { name: 'Jump to latest' }).click()
  await expect(needleBubble(page, 'answer 150')).toBeInViewport()

  release()
  await page.waitForTimeout(300)
  await expect(page.getByRole('button', { name: 'Jump to latest' })).toHaveCount(0)
  await expect(needleBubble(page, 'needle near the start')).toHaveCount(0)
  await expect(needleBubble(page, 'answer 150')).toBeInViewport()
})

test('chat: closing search, or searching again, drops a jump still on its way', async ({ page }) => {
  for (const leave of ['close', 'search again'] as const) {
    const { chat } = await openNeedles(page)
    let release = () => {}
    chat.aroundGate = new Promise<void>(resolve => { release = resolve })
    await page.getByRole('button', { name: 'Older match' }).click()
    await expect.poll(() => chat.calls.some(c => c.search.startsWith('?aroundSeq='))).toBe(true)

    if (leave === 'close') {
      await page.getByRole('button', { name: 'Close search' }).click()
    } else {
      const input = page.getByRole('searchbox', { name: 'Search this chat' })
      await input.fill('nothing matches this')
      await input.press('Enter')
      await expect(page.locator('.chat-search-count')).toHaveText('No results')
    }

    release()
    await page.waitForTimeout(300)
    await expect(page.getByRole('button', { name: 'Jump to latest' })).toHaveCount(0)
    await expect(needleBubble(page, 'needle in the middle')).toHaveCount(0)
    await expect(needleBubble(page, 'answer 150')).toHaveCount(1)
    await page.goto('about:blank')
  }
})

test('chat: Latest while the next page of matches is on its way leaves the arrows working', async ({ page }) => {
  const { chat } = await openChat(page, 'chat/alpha', c => {
    for (let i = 1; i <= 150; i++) {
      c.push('alpha', 'submission.text', `s${i}`, { text: `question ${i}` })
      c.push('alpha', 'turn.final', `s${i}`, { text: `answer ${i}`, completion: 'completed' })
    }
  })
  await page.getByRole('button', { name: 'Search this chat' }).click()
  const input = page.getByRole('searchbox', { name: 'Search this chat' })
  await input.fill('question')
  await input.press('Enter')
  await expect(page.locator('.chat-search-count')).toHaveText('1 of 20+')
  // Enter on the same words moves up one match; the first page holds 20.
  for (let i = 2; i <= 20; i++) {
    await input.press('Enter')
    await expect(page.locator('.chat-search-count')).toHaveText(`${i} of 20+`)
  }

  let release = () => {}
  chat.searchGate = new Promise<void>(resolve => { release = resolve })
  await page.getByRole('button', { name: 'Older match' }).click()
  await expect.poll(() => chat.calls.some(c => c.path.endsWith('/search') && c.search.includes('beforeSeq='))).toBe(true)
  await page.getByRole('button', { name: /^(Latest|New messages)$/ }).click()
  release()

  // The page arrives: kept, and the arrows work again — the view stays at the end it was sent to.
  await expect(page.locator('.chat-search-count')).toHaveText(/^21 of \d+/)
  await expect(page.getByRole('button', { name: 'Newer match' })).toBeEnabled()
  await expect(page.getByRole('button', { name: 'Older match' })).toBeEnabled()
  await expect(page.locator('.chat-bubble', { hasText: /: answer 150$/ })).toBeInViewport()
  await page.getByRole('button', { name: 'Newer match' }).click()
  await expect(page.locator('.chat-search-count')).toHaveText(/^20 of /)
})

test('chat: opener and child have separate stream identities, retained on reload, and share local drafts', async ({ page }) => {
  const key = 'fleet.chat.clientInstanceId'
  const { chat } = await openChat(page, 'chat/alpha')
  await expect(page.locator('.chat-status--live')).toBeVisible()
  const first = await page.evaluate(k => sessionStorage.getItem(k), key)
  expect(first).toBeTruthy()
  expect(await page.evaluate(k => localStorage.getItem(k), key)).toBeNull()
  await page.getByLabel('Message Alpha').fill('unsent draft')
  expect(await page.evaluate(() => localStorage.getItem('fleet.chat.owner.draft.alpha'))).toBe('unsent draft')

  const popup = page.waitForEvent('popup')
  await page.evaluate(() => { window.open('about:blank') })
  const other = await popup
  // A child initially inherits a copy of its opener's session storage.
  expect(await other.evaluate(k => sessionStorage.getItem(k), key)).toBe(first)
  const { chat: otherChat } = await openChat(other, 'chat/alpha')
  await expect(other.locator('.chat-status--live')).toBeVisible()
  const second = await other.evaluate(k => sessionStorage.getItem(k), key)
  expect(second).toBeTruthy()
  expect(second).not.toBe(first)
  expect(otherChat.writes('POST', /^\/v1\/conversations$/)[0].body).toMatchObject({ clientInstanceId: second })
  await expect(other.getByLabel('Message Alpha')).toHaveValue('unsent draft')
  await other.reload()
  await expect(other.locator('.chat-status--live')).toBeVisible()
  expect(await other.evaluate(k => sessionStorage.getItem(k), key)).toBe(second)

  await page.reload()
  await expect(page.locator('.chat-status--live')).toBeVisible()
  expect(await page.evaluate(k => sessionStorage.getItem(k), key)).toBe(first)
  expect(chat.writes('POST', /^\/v1\/conversations$/).map(call => call.body))
    .toMatchObject([{ clientInstanceId: first }, { clientInstanceId: first }])
})

test('chat: blocked session storage keeps a single in-memory identity across threads', async ({ page }) => {
  await page.addInitScript(() => Object.defineProperty(window, 'sessionStorage', {
    get() { throw new Error('storage blocked') },
  }))
  const { chat } = await openChat(page, 'chat/alpha')
  await expect(page.locator('.chat-status--live')).toBeVisible()
  await chatAgent(page, 'Beta').click()
  await expect(page.getByLabel('Message Beta')).toBeEnabled()
  const ids = chat.writes('POST', /^\/v1\/conversations$/).map(call => (call.body as { clientInstanceId: string }).clientInstanceId)
  expect(ids[0]).toBeTruthy()
  expect(ids).toEqual([ids[0], ids[0]])
})

test('chat: what was typed and not sent is still there after a reload', async ({ page }) => {
  await openChat(page, 'chat/alpha')
  await page.getByLabel('Message Alpha').fill('half a thought')
  await page.reload()
  await expect(page.getByLabel('Message Alpha')).toHaveValue('half a thought')
})

// The browser's microphone, recorder and audio element, replaced: what the page asked of them is
// kept on `window.__speech`.
async function fakeSpeechBrowser(page: Page) {
  await page.addInitScript(() => {
    type Handler = ((event?: unknown) => void) | null
    const speech = { denied: false, failStart: false, tracksStopped: 0, played: [] as string[], paused: [] as string[], revoked: [] as string[],
      audios: [] as Array<{ src: string; onended: Handler }> }
    Object.assign(window, { __speech: speech })
    Object.defineProperty(navigator, 'mediaDevices', { configurable: true, value: {
      getUserMedia: async () => {
        if (speech.denied) throw new DOMException('denied', 'NotAllowedError')
        // As a browser's: stopping a track that has stopped does nothing.
        const track = { stopped: false, stop() { if (!this.stopped) { this.stopped = true; speech.tracksStopped++ } } }
        return { getTracks: () => [track] }
      },
    } })
    class FakeRecorder {
      state = 'inactive'
      mimeType = 'audio/webm'
      ondataavailable: Handler = null
      onstop: Handler = null
      start() { if (speech.failStart) throw new DOMException('cannot start', 'NotSupportedError'); this.state = 'recording' }
      stop() {
        if (this.state === 'inactive') return
        this.state = 'inactive'
        setTimeout(() => { this.ondataavailable?.({ data: new Blob(['voice'], { type: 'audio/webm' }) }); this.onstop?.() }, 0)
      }
    }
    class FakeAudio {
      src: string
      onended: Handler = null
      onerror: Handler = null
      constructor(src: string) { this.src = src; speech.audios.push(this) }
      play() { speech.played.push(this.src); return Promise.resolve() }
      pause() { speech.paused.push(this.src) }
    }
    Object.assign(window, { MediaRecorder: FakeRecorder, Audio: FakeAudio })
    const revoke = URL.revokeObjectURL.bind(URL)
    URL.revokeObjectURL = url => { speech.revoked.push(url); revoke(url) }
  })
}

type SpeechSeen = { tracksStopped: number; played: string[]; paused: string[]; revoked: string[] }
const speechSeen = (page: Page) => page.evaluate(() => {
  const { tracksStopped, played, paused, revoked } = (window as unknown as { __speech: SpeechSeen }).__speech
  return { tracksStopped, played, paused, revoked }
})

test('chat: with dictation on, Mic records until Stop and adds the words to the draft without sending', async ({ page }) => {
  await fakeSpeechBrowser(page)
  const { chat } = await openChat(page, 'chat/alpha', c => {
    c.speech = { stt: true, tts: false }
    exchange(c, 'alpha', 's1', 'hi', 'hello')
  })
  const input = page.getByLabel('Message Alpha')
  await input.fill('Please')
  await page.getByRole('button', { name: 'Dictate' }).click()
  await expect(page.locator('.chat-recording')).toContainText('Recording…')

  await page.getByRole('button', { name: 'Stop', exact: true }).click()
  await expect(input).toHaveValue('Please dictated words')
  await expect(page.getByRole('button', { name: 'Dictate' })).toBeEnabled()
  const sent = chat.writes('POST', /^\/v1\/speech\/transcribe$/)
  expect(sent).toHaveLength(1)
  expect(sent[0].headers['content-type']).toMatch(/^multipart\/form-data/)
  expect(sent[0].headers['x-fleet-request']).toBe('1')
  expect(chat.writes('POST', /\/submissions$/)).toHaveLength(0)
  expect((await speechSeen(page)).tracksStopped).toBe(1)
  // Read-aloud is a separate switch, and it is off.
  expect(await offered(page.locator('.chat-row--agent'))).toEqual(['Forward', 'Copy text', 'Copy link', 'Delete'])
})

test('chat: a dictated message is sent as transcribed; typed or re-typed words are not', async ({ page }) => {
  await fakeSpeechBrowser(page)
  const { chat } = await openChat(page, 'chat/alpha', c => { c.speech = { stt: true, tts: false } })
  const input = page.getByLabel('Message Alpha')
  const sent = () => chat.writes('POST', /\/submissions$/).map(c => c.body as { text: string; transcribed?: boolean })
  const dictate = async () => {
    // Exact: once sent, the agent list's caption reads "dictated words" too.
    await page.getByRole('button', { name: 'Dictate', exact: true }).click()
    await page.getByRole('button', { name: 'Stop', exact: true }).click()
    await expect(input).toHaveValue(/dictated words$/)
  }

  // Dictated, kept across a reload with its words, then sent.
  await dictate()
  await page.reload()
  await expect(input).toHaveValue('dictated words')
  await page.getByRole('button', { name: 'Send' }).click()
  await expect.poll(() => sent().length).toBe(1)
  expect(sent()[0]).toMatchObject({ text: 'dictated words', transcribed: true })

  // Sending cleared it: the next, typed message is plain.
  await input.fill('typed')
  await page.getByRole('button', { name: 'Send' }).click()
  await expect.poll(() => sent().length).toBe(2)
  expect('transcribed' in sent()[1]).toBe(false)

  // Emptying a dictated draft clears it too.
  await dictate()
  await input.fill('')
  await input.fill('retyped')
  await page.getByRole('button', { name: 'Send' }).click()
  await expect.poll(() => sent().length).toBe(3)
  expect(sent()[2]).toEqual(expect.not.objectContaining({ transcribed: true }))
  expect(sent()[2].text).toBe('retyped')
})

test('chat: a refused microphone or a failed dictation says so and keeps the draft; leaving mid-recording lets the microphone go', async ({ page }) => {
  await fakeSpeechBrowser(page)
  const { chat } = await openChat(page, 'chat/alpha', c => { c.speech = { stt: true, tts: false } })
  const input = page.getByLabel('Message Alpha')
  await input.fill('keep me')

  await page.evaluate(() => { (window as unknown as { __speech: { denied: boolean } }).__speech.denied = true })
  await page.getByRole('button', { name: 'Dictate' }).click()
  await expect(page.locator('.chat-composer-note--error')).toHaveText('Microphone access was denied.')

  await page.evaluate(() => { (window as unknown as { __speech: { denied: boolean } }).__speech.denied = false })
  chat.speechFails = true
  await page.getByRole('button', { name: 'Dictate' }).click()
  await page.getByRole('button', { name: 'Stop', exact: true }).click()
  await expect(page.locator('.chat-composer-note--error')).toHaveText('Dictation failed. Try again.')
  await expect(input).toHaveValue('keep me')

  await page.getByRole('button', { name: 'Dictate' }).click()
  await expect(page.locator('.chat-recording')).toContainText('Recording…')
  await page.getByRole('button', { name: 'Cancel recording' }).click()
  await expect(page.getByRole('button', { name: 'Dictate' })).toBeVisible()
  await page.getByRole('button', { name: 'Dictate' }).click()
  await expect(page.locator('.chat-recording')).toContainText('Recording…')
  await chatAgent(page, 'Beta').click()
  await expect(page.locator('.chat-thread-title')).toHaveText('Beta')
  await expect.poll(async () => (await speechSeen(page)).tracksStopped).toBe(3)
  expect(chat.writes('POST', /^\/v1\/speech\/transcribe$/)).toHaveLength(1)
})

test('chat: a recorder that will not start uploads nothing, lets the microphone go, and the next press records', async ({ page }) => {
  await fakeSpeechBrowser(page)
  const { chat } = await openChat(page, 'chat/alpha', c => { c.speech = { stt: true, tts: false } })
  const input = page.getByLabel('Message Alpha')

  await page.evaluate(() => { (window as unknown as { __speech: { failStart: boolean } }).__speech.failStart = true })
  await page.getByRole('button', { name: 'Dictate' }).click()
  await expect(page.locator('.chat-composer-note--error')).toHaveText('Recording could not start. Try again.')
  await expect(page.getByRole('button', { name: 'Dictate' })).toBeEnabled()
  expect((await speechSeen(page)).tracksStopped).toBe(1)
  expect(chat.writes('POST', /^\/v1\/speech\/transcribe$/)).toHaveLength(0)

  await page.evaluate(() => { (window as unknown as { __speech: { failStart: boolean } }).__speech.failStart = false })
  await page.getByRole('button', { name: 'Dictate' }).click()
  await expect(page.locator('.chat-recording')).toContainText('Recording…')
  await page.getByRole('button', { name: 'Stop', exact: true }).click()
  await expect(input).toHaveValue('dictated words')
  await expect(page.locator('.chat-composer-note--error')).toHaveCount(0)
  expect(chat.writes('POST', /^\/v1\/speech\/transcribe$/)).toHaveLength(1)
  expect((await speechSeen(page)).tracksStopped).toBe(2)
})

test('chat: Listen reads one finished reply at a time and lets its audio go when it ends', async ({ page }) => {
  await fakeSpeechBrowser(page)
  const { chat } = await openChat(page, 'chat/alpha', c => {
    c.speech = { stt: false, tts: true }
    exchange(c, 'alpha', 's1', 'first?', 'answer **one**')
    exchange(c, 'alpha', 's2', 'second?', 'answer two')
  })
  await expect(page.getByRole('button', { name: 'Dictate' })).toHaveCount(0)
  const reply = (text: string) => page.locator('.chat-row--agent', { hasText: text })
  const line = (text: string) => reply(text).locator('.chat-meta button')
  const names = (...more: string[]) => ['Reply', 'React', ...more, 'More actions']
  const labels = (text: string) => line(text).evaluateAll(all => all.map(b => b.getAttribute('aria-label')))
  await expect.poll(() => labels('answer one')).toEqual(names())

  await choose(reply('answer one'), 'Listen')
  // Only while it is read, and only there: Stop, just before `···`. Listen is not offered meanwhile.
  await expect(page.getByRole('button', { name: 'Stop reading' })).toHaveCount(1)
  expect(await labels('answer one')).toEqual(names('Stop reading'))
  expect(await labels('answer two')).toEqual(names())
  expect(await offered(reply('answer one'))).not.toContain('Listen')
  expect(chat.writes('POST', /^\/v1\/speech\/synthesize$/).map(c => c.body)).toEqual([{ text: 'answer **one**' }])
  // Stop is offered while the audio loads; it plays once it has arrived.
  await expect.poll(async () => (await speechSeen(page)).played.length).toBe(1)
  const first = (await speechSeen(page)).played[0]
  expect(first).toMatch(/^blob:/)

  // The other reply: the first stops and its audio is let go.
  await choose(reply('answer two'), 'Listen')
  await expect.poll(async () => (await speechSeen(page)).played.length).toBe(2)
  const seen = await speechSeen(page)
  expect(seen.paused).toContain(first)
  expect(seen.revoked).toContain(first)
  await expect(page.getByRole('button', { name: 'Stop reading' })).toHaveCount(1)

  await page.evaluate(() => { const s = (window as unknown as { __speech: { audios: Array<{ onended: (() => void) | null }> } }).__speech; s.audios[1].onended?.() })
  await expect(page.getByRole('button', { name: 'Stop reading' })).toHaveCount(0)
  expect((await speechSeen(page)).revoked).toContain(seen.played[1])

  // Stopped by hand.
  await choose(reply('answer two'), 'Listen')
  await page.getByRole('button', { name: 'Stop reading' }).click()
  await expect(page.getByRole('button', { name: 'Stop reading' })).toHaveCount(0)

  chat.speechFails = true
  await choose(reply('answer one'), 'Listen')
  await expect(page.locator('.chat-listen-failed')).toHaveText('Couldn’t read this aloud.')
  expect(await labels('answer one')).toEqual(names())
})

test('chat: an agent’s row on the Agents page opens its thread; an agent without chat has no such button', async ({ page }) => {
  await openChat(page, 'agents')
  await expect(agentRow(page, 'gamma').getByTitle('Chat')).toHaveCount(0)
  await agentRow(page, 'beta').locator('.agent-row-actions').getByTitle('Chat').click()
  await expect(page).toHaveURL(/#chat\/beta$/)
  await expect(page.locator('.chat-thread-title')).toHaveText('Beta')
  // And back: the thread's header opens the agent.
  await page.getByRole('button', { name: 'Beta on the Agents page' }).click()
  await expect(page).toHaveURL(/#agents$/)
})

// ── links to a message (#978) ───────────────────────────────────────────────

const aroundReads = (chat: FakeChat) => chat.calls.filter(c => c.search.startsWith('?aroundEventId=')).map(c => c.search)
const inAgentThread = (page: Page, name: string) => expect(page.getByLabel(`Message ${name}`)).toBeVisible()

test('chat: a link to an old message opens the stretch around it, lit; one the page holds is shown where it is', async ({ page }) => {
  const { chat } = await openChat(page, 'chat/alpha/c-alpha-e39', manyNeedles)
  await expect(needleBubble(page, 'needle near the start')).toBeInViewport()
  await expect(page.locator('.chat-row--flash')).toContainText('needle near the start')
  await expect(page.getByRole('button', { name: 'Jump to latest' })).toBeVisible()
  expect(aroundReads(chat)).toEqual(['?aroundEventId=c-alpha-e39&limit=100'])

  // Followed while the page is open: it is in the live end, so nothing is read and the stretch is left.
  await page.evaluate(() => { window.location.hash = '#chat/alpha/c-alpha-e259' })
  await expect(needleBubble(page, 'needle on the live page')).toBeInViewport()
  await expect(page.locator('.chat-row--flash')).toContainText('needle on the live page')
  await expect(page.getByRole('button', { name: 'Jump to latest' })).toHaveCount(0)
  expect(aroundReads(chat)).toHaveLength(1)
})

test('chat: a link to a message that is gone says so, and the thread goes on working', async ({ page }) => {
  const { chat } = await openChat(page, 'chat/alpha/c-alpha-e999', manyNeedles)
  await expect(page.locator('.chat-notice')).toContainText('Message not found in this thread.')
  await expect(needleBubble(page, 'answer 150')).toBeInViewport()
  chat.push('alpha', 'turn.recovered_answer', '', { text: 'still here', proactive: true })
  await expect(needleBubble(page, 'still here')).toBeInViewport()
  await page.getByRole('button', { name: 'Dismiss' }).click()
  await expect(page.locator('.chat-notice')).toHaveCount(0)
})

test('chat: a link in an answer opens the other thread here, back again, and the same one twice', async ({ page }) => {
  const { chat } = await openChat(page, 'chat/beta', c => {
    manyNeedles(c)
    exchange(c, 'beta', 's1', 'where was that?', '[In the other thread](#chat/alpha/c-alpha-e39) and [here](/#chat/beta/c-beta-e1).')
  })
  let popups = 0
  page.context().on('page', () => { popups++ })
  await page.getByRole('link', { name: 'In the other thread' }).click()
  await inAgentThread(page, 'Alpha')
  await expect(needleBubble(page, 'needle near the start')).toBeInViewport()
  await expect(page).toHaveURL(/#chat\/alpha\/c-alpha-e39$/)

  // Back by the list, and the link that was followed last once more.
  await chatAgent(page, 'Beta').click()
  await page.getByRole('link', { name: 'In the other thread' }).click()
  await inAgentThread(page, 'Alpha')
  await expect(needleBubble(page, 'needle near the start')).toBeInViewport()

  // Then a link within the thread it is in, twice.
  await chatAgent(page, 'Beta').click()
  const lit = page.locator('.chat-row--flash')
  await expect(page.getByRole('link', { name: 'here', exact: true })).toBeVisible()
  await expect(lit).toHaveCount(0)
  for (let i = 0; i < 2; i++) {
    await page.getByRole('link', { name: 'here', exact: true }).click()
    await expect(lit).toContainText('where was that?')
    await lit.evaluate(row => row.classList.remove('chat-row--flash'))
  }
  // And to the first one again, from the thread the address last named.
  await page.getByRole('link', { name: 'In the other thread' }).click()
  await expect(needleBubble(page, 'needle near the start')).toBeInViewport()
  expect(popups).toBe(0)
  expect(aroundReads(chat).length).toBeGreaterThanOrEqual(1)
})

test('chat: choosing another thread drops a linked message still on its way', async ({ page }) => {
  let release: () => void = () => {}
  const { chat } = await openChat(page, 'chat/alpha/c-alpha-e39', c => {
    manyNeedles(c)
    exchange(c, 'beta', 's1', 'hello', 'answer two')
    c.aroundGate = new Promise<void>(resolve => { release = resolve })
  })
  await expect.poll(() => aroundReads(chat).length).toBe(1)
  await chatAgent(page, 'Beta').click()
  await expect(needleBubble(page, 'answer two')).toBeVisible()
  release()
  await chatAgent(page, 'Alpha').click()
  await expect(needleBubble(page, 'answer 150')).toBeInViewport()
  await expect(page.getByRole('button', { name: 'Jump to latest' })).toHaveCount(0)
  await expect(page.locator('.chat-row--flash, .chat-notice')).toHaveCount(0)
  expect(aroundReads(chat)).toHaveLength(1)
})

test('chat: choosing another thread before the linked one has connected drops the link', async ({ page }) => {
  let release: () => void = () => {}
  const connecting = new Promise<void>(resolve => { release = resolve })
  const { chat } = await openChat(page, 'chat/beta', c => {
    manyNeedles(c)
    exchange(c, 'beta', 's1', 'hello', 'answer two')
  })
  await expect(needleBubble(page, 'answer two')).toBeVisible()
  let held = 0
  await page.route('**/conversations', async route => {
    if (route.request().method() === 'POST' && route.request().postDataJSON().agent === 'alpha') { held++; await connecting }
    await route.fallback()
  })
  await page.evaluate(() => { window.location.hash = '#chat/alpha/c-alpha-e39' })
  await expect.poll(() => held).toBeGreaterThan(0)
  await chatAgent(page, 'Beta').click()
  await expect(needleBubble(page, 'answer two')).toBeVisible()
  release()
  await chatAgent(page, 'Alpha').click()
  await expect(needleBubble(page, 'answer 150')).toBeInViewport()
  await expect(page.locator('.chat-row--flash, .chat-notice')).toHaveCount(0)
  expect(aroundReads(chat)).toHaveLength(0)
})

test('chat: Back from a link drops its message while it is still being read', async ({ page }) => {
  let release: () => void = () => {}
  const { chat } = await openChat(page, 'chat/alpha', manyNeedles)
  await expect(needleBubble(page, 'answer 150')).toBeInViewport()
  chat.aroundGate = new Promise<void>(resolve => { release = resolve })
  await page.evaluate(() => { window.location.hash = '#chat/alpha/c-alpha-e39' })
  await expect.poll(() => aroundReads(chat).length).toBe(1)
  await page.goBack()
  await expect(page).toHaveURL(/#chat\/alpha$/)
  const late = page.waitForResponse(/aroundEventId=/)
  release()
  await late
  chat.push('alpha', 'turn.recovered_answer', '', { text: 'still here', proactive: true })
  await expect(needleBubble(page, 'still here')).toBeInViewport()
  await expect(page.getByRole('button', { name: 'Jump to latest' })).toHaveCount(0)
  await expect(page.locator('.chat-row--flash, .chat-notice')).toHaveCount(0)
})

test('chat: Back to the Chat page drops a link whose thread has not connected yet', async ({ page }) => {
  let release: () => void = () => {}
  const connecting = new Promise<void>(resolve => { release = resolve })
  const { chat } = await openChat(page, 'chat', manyNeedles)
  await expect(chatAgent(page, 'Alpha')).toBeVisible()
  let held = 0
  await page.route('**/conversations', async route => {
    if (route.request().method() === 'POST') { held++; await connecting }
    await route.fallback()
  })
  await page.evaluate(() => { window.location.hash = '#chat/alpha/c-alpha-e39' })
  await expect.poll(() => held).toBeGreaterThan(0)
  await page.goBack()
  await expect(page).toHaveURL(/#chat$/)
  release()
  await expect(needleBubble(page, 'answer 150')).toBeInViewport()
  await expect(page.locator('.chat-row--flash, .chat-notice')).toHaveCount(0)
  expect(aroundReads(chat)).toHaveLength(0)
})

test('chat: an agent list that answers late does not undo a later choice of thread', async ({ page }) => {
  const { chat } = await openChat(page, 'chat/alpha', manyNeedles)
  await inAgentThread(page, 'Alpha')
  let release: () => void = () => {}
  const slow = new Promise<void>(resolve => { release = resolve })
  let holding = true
  let held = 0
  await page.route('**/api/chat/agents', async route => {
    if (holding) { held++; await slow }
    await route.fallback()
  })
  await page.evaluate(() => { window.location.hash = '#chat/beta' })
  await expect(page.locator('.chat-view-message', { hasText: 'Loading…' })).toBeVisible()
  await expect.poll(() => held).toBeGreaterThan(0)
  holding = false
  await page.evaluate(() => { window.location.hash = '#chat/alpha' })
  await inAgentThread(page, 'Alpha')
  const late = page.waitForResponse('**/api/chat/agents')
  release()
  await late
  chat.push('alpha', 'turn.recovered_answer', '', { text: 'still here', proactive: true })
  await expect(needleBubble(page, 'still here')).toBeInViewport()
  await inAgentThread(page, 'Alpha')
  await expect(page).toHaveURL(/#chat\/alpha$/)
})

test('chat: a link to what was said inside a turn opens its card', async ({ page }) => {
  await openChat(page, 'chat/alpha/c-alpha-e3', c => {
    c.push('alpha', 'submission.text', 's1', { text: 'question 1' })
    c.push('alpha', 'turn.started', 's1')
    c.push('alpha', 'turn.message', 's1', { text: 'looking into it' })
    c.push('alpha', 'turn.progress', 's1', { activity: 'tool', toolName: 'Read' })
    c.push('alpha', 'turn.final', 's1', { text: 'answer 1', completion: 'completed' })
  })
  await expect(page.locator('.act-step', { hasText: 'looking into it' })).toBeInViewport()
  await expect(page.locator('.chat-row--flash')).toContainText('looking into it')
})

test('rooms: a member copies a link to a message, and the link opens the room at it', async ({ page, context }) => {
  await context.grantPermissions(['clipboard-read', 'clipboard-write'])
  await openRoomAsMember(page, c => {
    for (let i = 1; i <= 150; i++) c.pushRoom('R1', memberOne, 'submission.text', `M${i}`, { text: `note ${i}` })
  })
  const row = (text: string) => page.locator('.chat-row', { has: needleBubble(page, text) })
  await choose(row('note 150'), 'Copy link')
  await expect(row('note 150').getByRole('status')).toHaveText('Copied')
  const copied = await page.evaluate(() => navigator.clipboard.readText())
  expect(copied).toBe(`${new URL(page.url()).origin}/#chat/room%3AR1/R1-e150`)

  // The member's page follows a link while it is open, and opens with one.
  await page.evaluate(() => { window.location.hash = '#chat/room:R1/R1-e20' })
  await expect(row('note 20')).toBeInViewport()
  await expect(page.locator('.chat-row--flash')).toContainText('note 20')
  await page.reload()
  await expect(row('note 20')).toBeInViewport()
  await expect(page.locator('.chat-row--flash')).toContainText('note 20')
})

// ── the action line and forwarding (#996) ────────────────────────────────────

/** A room seen by a member, with a message in each of the places that draw an action line. */
async function openEveryPlace(page: Page) {
  const chat = await openRoomAsMember(page, c => {
    c.speech = { stt: false, tts: true }
    c.agents = [{ agentName: 'alpha', displayName: 'Alpha', replySupported: true }]
    c.pushRoom('R1', { id: 'owner', name: 'Owner' }, 'submission.text', 'M1', { text: 'from the owner' })
    c.pushRoom('R1', memberOne, 'submission.text', 'M2', { text: 'from me' })
    c.pushRoom('R1', 'alpha', 'turn.message', 'M2', { text: 'said on the way' })
    c.pushRoom('R1', 'alpha', 'turn.final', 'M2', { text: 'the **answer**', completion: 'completed' })
  })
  await page.locator('.chat-turn .act-head').click()
  return {
    chat,
    theirs: page.locator('.chat-row--other'), mine: page.locator('.chat-row--you'),
    step: page.locator('.act-step-message'), answer: page.locator('.chat-row--agent'),
  }
}

test('chat: every message has Reply, React and ··· on its line, and everything else in the menu', async ({ page, context }) => {
  await fakeSpeechBrowser(page)
  await context.grantPermissions(['clipboard-read', 'clipboard-write'])
  const { theirs, mine, step, answer } = await openEveryPlace(page)
  for (const row of [theirs, mine, step, answer]) {
    expect(await row.locator('.chat-meta button').evaluateAll(all => all.map(b => b.getAttribute('aria-label')))).toEqual(['Reply', 'React', 'More actions'])
  }
  expect(await offered(theirs)).toEqual(['Forward', 'Copy link'])
  expect(await offered(mine)).toEqual(['Forward', 'Copy link', 'Delete'])
  expect(await offered(step)).toEqual(['Forward', 'Copy text', 'Copy link'])
  expect(await offered(answer)).toEqual(['Listen', 'Forward', 'Copy text', 'Copy link'])
  await expect(page.locator('.chat-more-menu')).toHaveCount(0)
  await expect(moreActions(answer)).toBeFocused()

  // A press outside closes it, and so does tabbing out of it.
  await moreActions(answer).click()
  await page.locator('.chat-thread-title').click()
  await expect(page.locator('.chat-more-menu')).toHaveCount(0)
  await moreActions(answer).click()
  for (let i = 0; i < 4; i++) await page.keyboard.press('Tab')
  await expect(page.locator('.chat-more-menu')).toHaveCount(0)

  // Each item with the mouse, then with the keys alone.
  const clipboard = () => page.evaluate(() => navigator.clipboard.readText())
  const byKeys = async (row: Locator, name: string) => {
    await moreActions(row).focus()
    await page.keyboard.press('Enter')
    await expect(row.locator('.chat-more-menu button').first()).toBeFocused()
    for (let i = 0; i < 5 && !(await menuItem(row, name).evaluate(b => b === document.activeElement)); i++) await page.keyboard.press('Tab')
    await expect(menuItem(row, name)).toBeFocused()
    await page.keyboard.press('Enter')
  }
  for (const press of [choose, byKeys]) {
    for (const [row, name, copied] of [
      [step, 'Copy text', /^said on the way$/], [answer, 'Copy text', /^the \*\*answer\*\*$/],
      [theirs, 'Copy link', /R1-e1$/], [answer, 'Copy link', /R1-e4$/],
    ] as const) {
      await page.evaluate(() => navigator.clipboard.writeText('-'))
      await press(row, name)
      // It stays open and says that it went.
      await expect(row.locator('.chat-more-menu').getByText('Copied', { exact: true })).toBeVisible()
      expect(await clipboard()).toMatch(copied)
      await page.keyboard.press('Escape')
      await expect(page.locator('.chat-more-menu')).toHaveCount(0)
    }

    await press(answer, 'Listen')
    await page.getByRole('button', { name: 'Stop reading' }).press('Enter')
    await expect(page.getByRole('button', { name: 'Stop reading' })).toHaveCount(0)
    await expect(moreActions(answer)).toBeFocused()

    for (const [row, name, dialog] of [[theirs, 'Forward', 'Forward message'], [mine, 'Delete', 'Delete message']] as const) {
      await press(row, name)
      await expect(page.getByRole('dialog', { name: dialog })).toBeVisible()
      await expect(page.locator('.chat-more-menu')).toHaveCount(0)
      await page.keyboard.press('Escape')
      await expect(page.getByRole('dialog')).toHaveCount(0)
      await expect(moreActions(row)).toBeFocused()
    }
  }
})

const forwardDialog = (page: Page): Locator => page.getByRole('dialog', { name: 'Forward message' })
const forwards = (chat: FakeChat) => chat.writes('POST', /\/forwards$/)

test('chat: an answer is forwarded to an agent without a chat yet; what fails first is sent again as the same', async ({ page }) => {
  const { chat } = await openChat(page, 'chat/alpha', c => {
    exchange(c, 'alpha', 's1', 'how is it?', 'The build is **green**.')
    c.rooms.R1 = release()
  })
  const answer = page.locator('.chat-row--agent')
  await choose(answer, 'Forward')
  const dialog = forwardDialog(page)
  await expect(dialog.locator('.chat-quote')).toHaveText('AlphaThe build is **green**.')
  await expect(dialog.getByRole('radio')).toHaveCount(3)
  await expect(dialog.locator('label')).toHaveText(['Release(room)', 'Alpha(alpha)', 'Beta(beta)'])
  const send = dialog.getByRole('button', { name: 'Forward', exact: true })
  await expect(send).toBeDisabled()

  await dialog.getByLabel('Beta').check()
  await dialog.getByLabel('Note').fill('Can you check this?')
  chat.forwardRefusal = { status: 410, code: 'attachment_gone' }
  await send.click()
  await expect(dialog.getByRole('alert')).toHaveText('A file of this message is no longer available, so it cannot be forwarded.')
  // All of it is still there. The next one arrives, but its answer does not.
  await expect(dialog.getByLabel('Beta')).toBeChecked()
  await expect(dialog.getByLabel('Note')).toHaveValue('Can you check this?')
  chat.forwardRefusal = { status: 503, code: 'internal', sent: true }
  await send.click()
  await expect(dialog.getByRole('alert')).toContainText('Trying again is safe')
  await send.click()
  await expect(dialog).toHaveCount(0)
  await expect(page.locator('.chat-composer-note')).toHaveText('Forwarded to Beta')
  await expect(page.locator('.chat-thread-title')).toHaveText('Alpha')
  await expect(page).toHaveURL(/#chat\/alpha$/)

  const sent = forwards(chat)
  expect(sent.map(c => c.path)).toEqual(Array(3).fill('/v1/conversations/c-beta/forwards'))
  expect(sent[0].body).toMatchObject({ sourceConversationId: 'c-alpha', sourceEventId: 'c-alpha-e3', note: 'Can you check this?' })
  expect(new Set(sent.map(c => JSON.stringify(c.body))).size).toBe(1)
  expect(sent[0].headers['x-fleet-request']).toBeTruthy()
  expect(chat.events['c-beta']).toHaveLength(1)

  await chatAgent(page, 'Beta').click()
  const there = page.locator('.chat-row--you .chat-bubble')
  await expect(there).toHaveText('You: Can you check this?Forwarded from alphaThe build is green.')
  await expect(there.locator('.chat-forwarded strong')).toHaveText('green')

  // Passed on again it is the author's still, without that note.
  await choose(page.locator('.chat-row--you'), 'Forward')
  await expect(dialog.locator('.chat-quote')).toHaveText('alphaThe build is **green**.')
  await dialog.getByLabel('Alpha').check()
  await send.click()
  await expect(dialog).toHaveCount(0)
  await chatAgent(page, 'Alpha').click()
  await expect(page.locator('.chat-row--you .chat-bubble').last()).toHaveText('You: Forwarded from alphaThe build is green.')
})

test('chat: another target or another note is another message; Cancel sends nothing', async ({ page }) => {
  const { chat } = await openChat(page, 'chat/alpha', c => exchange(c, 'alpha', 's1', 'how is it?', 'Green.'))
  const dialog = forwardDialog(page)
  const send = dialog.getByRole('button', { name: 'Forward', exact: true })
  await choose(page.locator('.chat-row--agent'), 'Forward')
  await dialog.getByLabel('Alpha').check()
  await dialog.getByRole('button', { name: 'Cancel' }).click()
  await expect(dialog).toHaveCount(0)
  expect(forwards(chat)).toHaveLength(0)

  await choose(page.locator('.chat-row--agent'), 'Forward')
  const attempt = async (change: () => Promise<void>) => {
    await change()
    chat.forwardRefusal = { status: 503, code: 'internal' }
    const before = forwards(chat).length
    await send.click()
    await expect(dialog.getByRole('alert')).toBeVisible()
    await expect.poll(() => forwards(chat).length).toBe(before + 1)
  }
  await attempt(() => dialog.getByLabel('Beta').check())
  await attempt(async () => {})
  await attempt(() => dialog.getByLabel('Note').fill('look'))
  await attempt(() => dialog.getByLabel('Alpha').check())
  const ids = forwards(chat).map(c => (c.body as { submissionId: string }).submissionId)
  expect(ids[1]).toBe(ids[0])
  expect(new Set(ids).size).toBe(3)
})

/** The Forward dialog with its message on the way to Beta, whose chat is not open until `release`. */
async function forwardWhileOpening(page: Page) {
  const { chat } = await openChat(page, 'chat/alpha', c => exchange(c, 'alpha', 's1', 'how is it?', 'swordfish'))
  await choose(page.locator('.chat-row--agent'), 'Forward')
  const dialog = forwardDialog(page)
  await dialog.getByLabel('Beta').check()
  let release = () => {}
  chat.openGate = new Promise(resolve => { release = resolve })
  await dialog.getByRole('button', { name: 'Forward', exact: true }).click()
  await expect(dialog.getByRole('button', { name: 'Forwarding…' })).toBeDisabled()
  await expect.poll(() => chat.writes('POST', /^\/v1\/conversations$/).length).toBe(2)
  return { chat, dialog, release }
}

test('chat: the Forward dialog stays until its message is sent, so it cannot be sent twice', async ({ page }) => {
  const { chat, dialog, release } = await forwardWhileOpening(page)
  await expect(dialog.getByRole('button', { name: 'Cancel' })).toBeDisabled()
  await page.keyboard.press('Escape')
  await page.locator('.ct-overlay').click({ position: { x: 5, y: 5 } })
  await expect(dialog).toBeVisible()
  expect(forwards(chat)).toHaveLength(0)

  // Refused, it can be closed again; sent, it closes itself.
  chat.forwardRefusal = { status: 503, code: 'internal' }
  release()
  await expect(dialog.getByRole('alert')).toBeVisible()
  await expect(dialog.getByRole('button', { name: 'Cancel' })).toBeEnabled()
  await dialog.getByRole('button', { name: 'Forward', exact: true }).click()
  await expect(dialog).toHaveCount(0)
  await expect(page.locator('.chat-composer-note')).toHaveText('Forwarded to Beta')
  expect(chat.events['c-beta']).toHaveLength(1)
})

for (const [how, leave] of [
  ['its message is deleted', async (_page: Page, chat: FakeChat) => chat.remove('c-alpha', 'c-alpha-e3')],
  ['the page is left', (page: Page) => page.evaluate(() => { window.location.hash = '#agents' })],
] as const) {
  test(`chat: nothing is forwarded once ${how}, though the chat it was going to opens after that`, async ({ page }) => {
    const { chat, dialog, release } = await forwardWhileOpening(page)
    await leave(page, chat)
    await expect(dialog).toHaveCount(0)
    const opened = page.waitForResponse(r => r.request().method() === 'POST' && new URL(r.url()).pathname === '/v1/conversations')
    release()
    await (await opened).finished()
    // Long enough for the page to go on to the next request, if it did.
    await page.waitForTimeout(300)
    expect(forwards(chat)).toHaveLength(0)
    expect(chat.events['c-beta']).toEqual([])
  })
}

test('chat: a message deleted while it is asked where to forward it leaves the dialog too', async ({ page }) => {
  const { chat } = await openChat(page, 'chat/alpha', c => {
    exchange(c, 'alpha', 's1', 'how is it?', 'swordfish')
    exchange(c, 'alpha', 's2', 'and now?', 'another')
  })
  await choose(page.locator('.chat-row--agent', { hasText: 'swordfish' }), 'Forward')
  const dialog = forwardDialog(page)
  await expect(dialog).toContainText('swordfish')
  // Only its own message closes it.
  chat.remove('c-alpha', 'c-alpha-e6')
  await expect(page.getByText('another', { exact: true })).toHaveCount(0)
  await expect(dialog).toBeVisible()
  chat.remove('c-alpha', 'c-alpha-e3')
  await expect(dialog).toHaveCount(0)
  await expect(page.getByText('swordfish')).toHaveCount(0)
  expect(forwards(chat)).toHaveLength(0)
})

test('rooms: what is forwarded into a room says whose it is, as it arrives and when it is read again', async ({ page }) => {
  const picture = { attachmentId: 'pic-1', kind: 'image', contentType: 'image/png', byteSize: 4, fileName: 'board.png' }
  const chat = await openRoomAsMember(page, c => {
    c.rooms.R2 = { ...release(), title: 'Planning' }
    c.pushRoom('R1', { id: 'owner', name: 'Owner' }, 'submission.text', 'M1', { text: '**not** bold', attachments: [picture] })
  })
  const dialog = forwardDialog(page)
  await choose(page.locator('.chat-row--other'), 'Forward')
  await expect(dialog.locator('.chat-quote')).toHaveText('Owner**not** bold')
  await dialog.getByLabel('Planning').check()
  await dialog.getByRole('button', { name: 'Forward', exact: true }).click()
  await expect(page.locator('.chat-composer-note')).toHaveText('Forwarded to Planning')
  expect(forwards(chat).map(c => [c.path, 'note' in (c.body as object)])).toEqual([['/v1/conversations/R2/forwards', false]])

  // Into the room that is open: it comes in live.
  await choose(page.locator('.chat-row--other'), 'Forward')
  await dialog.getByLabel('Release').check()
  await dialog.getByLabel('Note').fill('@alpha look')
  await dialog.getByRole('button', { name: 'Forward', exact: true }).click()
  const arrived = page.locator('.chat-row--you')
  for (const again of [false, true]) {
    if (again) await page.reload()
    await expect(arrived.locator('.chat-bubble')).toHaveText('You: @alpha lookForwarded from Owner**not** bold')
    await expect(arrived.locator('.chat-forwarded strong')).toHaveCount(0)
    await expect(arrived.getByRole('button', { name: 'View board.png' })).toBeVisible()
  }
})

// ── rooms (#877) ────────────────────────────────────────────────────────────

const roomRow = (page: Page, title: string): Locator =>
  page.locator('.chat-room', { has: page.locator('.chat-agent-name', { hasText: new RegExp(`^${title}$`) }) })

const release = () => ({ title: 'Release', agents: ['alpha', 'beta'], members: ['owner', 'u_m1'], muted: false })
const memberOne = { id: 'u_m1', name: 'Member One' }

/** The Chat page of a member who is in one room, with the owner and two agents. */
async function openRoomAsMember(page: Page, prepare?: (chat: FakeChat) => void) {
  const fleet = new FakeFleet()
  const chat = new FakeChat()
  chat.agents = []
  chat.me = memberOne
  chat.rooms.R1 = release()
  prepare?.(chat)
  await fleet.install(page)
  await page.route('**/api/auth/session', route => route.fulfill({ json: {
    authRequired: true, signedIn: true, kind: 'browser', userId: 'u_m1', displayName: 'Member One', role: 'member', allowedAgents: [], deviceId: 'd2',
  } }))
  await chat.install(page)
  await page.goto('/#chat/room%3AR1')
  await expect(page.locator('.chat-status--live')).toBeVisible()
  return chat
}

const reactionsOf = (row: Locator): Locator => row.locator('.chat-reaction')
const alphaAgent = { kind: 'agent' as const, id: 'alpha', name: 'Alpha' }

test('chat: a reaction is picked, joined by the agent’s, and taken off with a click', async ({ page }) => {
  const { chat } = await openChat(page, 'chat/alpha', c => exchange(c, 'alpha', 's1', 'shipped?', 'It is out.'))
  await expect(page.locator('.chat-status--live')).toBeVisible()
  const answer = page.locator('.chat-row--agent')
  const mine = page.locator('.chat-row--you')

  await answer.hover()
  await answer.getByRole('button', { name: 'React', exact: true }).click()
  const options = answer.getByRole('group', { name: 'Choose a reaction' })
  await expect(options.getByRole('button').first()).toBeFocused()
  await options.getByRole('button', { name: '🎉' }).click()
  await expect(options).toHaveCount(0)
  await expect(reactionsOf(answer)).toHaveText(['🎉1'])
  await expect(reactionsOf(answer)).toHaveAttribute('aria-pressed', 'true')
  await expect(reactionsOf(answer)).toHaveAttribute('title', 'You')
  const put = chat.writes('PUT', /\/reactions$/)
  expect(put.map(c => [c.path, c.body])).toEqual([['/v1/conversations/c-alpha/events/c-alpha-e3/reactions', { protocol: 'fleet.conversation.v1', emoji: '🎉' }]])
  expect(put[0].headers['x-fleet-request']).toBeTruthy()

  // The agent reacts to both messages, live: one chip counts the two, and names them.
  chat.react('c-alpha', 'c-alpha-e3', '🎉', 'add', alphaAgent)
  chat.react('c-alpha', 'c-alpha-e1', '👀', 'add', alphaAgent)
  await expect(reactionsOf(answer)).toHaveText(['🎉2'])
  await expect(reactionsOf(answer)).toHaveAttribute('title', 'You, Alpha')
  await expect(reactionsOf(mine)).toHaveAttribute('aria-pressed', 'false')

  // Pressing a chip takes the reader's own off, or adds it to someone else's.
  await reactionsOf(answer).click()
  await expect(reactionsOf(answer)).toHaveText(['🎉1'])
  await expect(reactionsOf(answer)).toHaveAttribute('title', 'Alpha')
  await reactionsOf(mine).click()
  await expect(reactionsOf(mine)).toHaveText(['👀2'])
  expect(chat.writes('DELETE', /\/reactions$/).map(c => decodeURIComponent(c.search))).toEqual(['?emoji=🎉'])

  // Escape closes the picker and gives the focus back.
  await answer.hover()
  await answer.getByRole('button', { name: 'React', exact: true }).click()
  await page.keyboard.press('Escape')
  await expect(options).toHaveCount(0)
  await expect(answer.getByRole('button', { name: 'React', exact: true })).toBeFocused()

  // A refusal is said, and nothing changes.
  chat.reactionRefusal = { status: 422, code: 'reaction_limit' }
  await reactionsOf(answer).click()
  await expect(page.locator('.chat-notice')).toContainText('as many different reactions as it can take')
  await expect(reactionsOf(answer)).toHaveText(['🎉1'])
})

test('chat: the last reaction taken off while the page was offline is gone once it reconnects', async ({ page }) => {
  const { chat } = await openChat(page, 'chat/alpha', c => {
    exchange(c, 'alpha', 's1', 'shipped?', 'It is out.')
    c.react('c-alpha', 'c-alpha-e1', '👍', 'add', alphaAgent)
  })
  await expect(page.locator('.chat-status--live')).toBeVisible()
  await expect(reactionsOf(page.locator('.chat-row--you'))).toHaveText(['👍1'])

  await chat.disconnect('c-alpha')
  chat.react('c-alpha', 'c-alpha-e1', '👍', 'remove', alphaAgent)
  await expect(reactionsOf(page.locator('.chat-thread'))).toHaveCount(0)
  await expect(page.locator('.chat-status--live')).toBeVisible()

  // Opened again from nothing it is the same.
  await page.reload()
  await expect(page.locator('.chat-bubble--agent')).toHaveText(/It is out\./)
  await expect(reactionsOf(page.locator('.chat-thread'))).toHaveCount(0)
})

test('chat: a turn that only reacted ends its card with no empty answer under it', async ({ page }) => {
  const { chat } = await openChat(page, 'chat/alpha', c => c.push('alpha', 'submission.text', 's1', { text: 'thanks!' }))
  await expect(page.locator('.chat-status--live')).toBeVisible()
  chat.push('alpha', 'turn.started', 's1')
  chat.push('alpha', 'turn.progress', 's1', { activity: 'tool', toolName: 'set_reaction' })
  await expect(page.locator('.chat-turn--live')).toBeVisible()
  chat.react('c-alpha', 'c-alpha-e1', '👍', 'add', alphaAgent)
  chat.push('alpha', 'turn.final', 's1', { text: '', completion: 'idle', reactionOnly: true, mergedSubmissionIds: [] })

  await expect(page.locator('.chat-turn--live')).toHaveCount(0)
  await expect(reactionsOf(page.locator('.chat-row--you'))).toHaveText(['👍1'])
  await expect(page.locator('.chat-turn')).toHaveCount(1)
  await expect(page.locator('.chat-row--agent')).toHaveCount(0)
  await expect(page.getByText('The agent had nothing to add.')).toHaveCount(0)
})

test('rooms: a member reacts to someone’s message and sees who else did', async ({ page }) => {
  const chat = await openRoomAsMember(page, c => {
    c.pushRoom('R1', { id: 'owner', name: 'Owner' }, 'submission.text', 'M1', { text: 'lunch?' })
    c.react('R1', 'R1-e1', '👍', 'add', { kind: 'user', id: 'owner', name: 'Owner' })
  })
  const row = page.locator('.chat-row--other')
  await expect(reactionsOf(row)).toHaveAttribute('title', 'Owner')
  await reactionsOf(row).click()
  await expect(reactionsOf(row)).toHaveText(['👍2'])
  await expect(reactionsOf(row)).toHaveAttribute('title', 'You, Owner')
  expect(chat.writes('PUT', /\/reactions$/).map(c => c.path)).toEqual(['/v1/conversations/R1/events/R1-e1/reactions'])
})

// ── deleting a message (#986) ───────────────────────────────────────────────

const confirmDelete = (page: Page): Locator => page.getByRole('dialog', { name: 'Delete message' })
const deletions = (chat: FakeChat) => chat.writes('DELETE', /\/events\/[^/]+$/).map(c => c.path)

test('chat: deleting an answer asks first, then it is gone for good, and what quoted it says so', async ({ page }) => {
  const { chat } = await openChat(page, 'chat/alpha', c => {
    exchange(c, 'alpha', 's1', 'what is the code?', 'The code is swordfish.')
    c.push('alpha', 'submission.text', 's2', { text: 'thanks', replyToEventId: 'c-alpha-e3' })
  })
  await expect(page.locator('.chat-status--live')).toBeVisible()
  const answer = page.locator('.chat-row--agent')
  await expect(page.locator('.chat-quote-text')).toHaveText('The code is swordfish.')
  for (const mine of await page.locator('.chat-row--you').all()) expect(await offered(mine)).toContain('Delete')

  // It says what goes and what an agent keeps. Cancel, Escape and the backdrop delete nothing.
  for (const leave of [
    () => page.getByRole('button', { name: 'Cancel', exact: true }).click(),
    () => page.keyboard.press('Escape'),
    () => page.locator('.ct-overlay').click({ position: { x: 5, y: 5 } }),
  ]) {
    await choose(answer, 'Delete')
    await expect(confirmDelete(page)).toContainText('permanently removes the message and its attachments from Comms, for everyone')
    await expect(confirmDelete(page)).toContainText('Resetting that agent’s session clears the message from its context too')
    await leave()
    await expect(confirmDelete(page)).toHaveCount(0)
  }
  expect(deletions(chat)).toEqual([])

  // A reply to it was being written: the words stay, the reply does not.
  await answer.hover()
  await answer.getByRole('button', { name: 'Reply', exact: true }).click()
  await page.keyboard.type('and the other one?')
  await choose(answer, 'Delete')
  await confirmDelete(page).getByRole('button', { name: 'Delete', exact: true }).click()
  await expect(answer).toHaveCount(0)
  await expect(confirmDelete(page)).toHaveCount(0)
  expect(deletions(chat)).toEqual(['/v1/conversations/c-alpha/events/c-alpha-e3'])
  expect(chat.writes('DELETE', /./)[0].headers['x-fleet-request']).toBeTruthy()
  await expect(page.locator('.chat-quote')).toHaveText('Deleted message')
  await expect(page.locator('.chat-replying')).toHaveCount(0)
  await expect(page.locator('.chat-composer-note')).toHaveText('The message you were replying to was deleted.')
  await expect(page.getByLabel('Message Alpha')).toHaveValue('and the other one?')
  await expect(page.getByText('swordfish')).toHaveCount(0)

  // Read again it is as gone, and its turn is over.
  await page.reload()
  await expect(page.locator('.chat-row--you')).toHaveCount(2)
  await expect(page.locator('.chat-quote')).toHaveText('Deleted message')
  await expect(page.locator('.chat-turn--live')).toHaveCount(0)
  await expect(page.getByText('swordfish')).toHaveCount(0)
})

test('chat: a message deleted elsewhere leaves the thread, the list, the search and an open question about it', async ({ page }) => {
  const { chat } = await openChat(page, 'chat/alpha', c => {
    for (const text of ['secret one', 'secret two', 'secret three']) c.push('alpha', 'turn.recovered_answer', '', { text, proactive: true })
    c.push('alpha', 'turn.final', 's1', { text: 'secret four', completion: 'completed' })
  })
  await expect(page.locator('.chat-status--live')).toBeVisible()
  const row = (text: string) => page.locator('.chat-row--agent', { hasText: text })
  await expect(chatAgent(page, 'Alpha').locator('.chat-agent-caption')).toHaveText('secret four')
  await page.getByRole('button', { name: 'Search this chat' }).click()
  await page.getByRole('searchbox', { name: 'Search this chat' }).fill('secret four')
  await page.keyboard.press('Enter')
  await expect(page.locator('.chat-search-count')).toHaveText('1 of 1')

  await choose(row('secret four'), 'Delete')
  await expect(confirmDelete(page)).toBeVisible()
  chat.remove('c-alpha', 'c-alpha-e4')
  await expect(confirmDelete(page)).toHaveCount(0)
  await expect(row('secret four')).toHaveCount(0)
  await expect(page.locator('.chat-search-count')).toHaveText('No results')
  await expect(chatAgent(page, 'Alpha').locator('.chat-agent-caption')).toHaveText('secret three')
  expect(deletions(chat)).toEqual([])

  // Every one of them: the list has no words of the thread left to show.
  for (const seq of [1, 2, 3]) chat.remove('c-alpha', `c-alpha-e${seq}`)
  await expect(page.locator('.chat-row--agent')).toHaveCount(0)
  await expect(page.getByText('No messages yet.')).toBeVisible()
  await expect(page.getByText(/secret/)).toHaveCount(0)
})

test('chat: what a deleted message was still playing or showing stops', async ({ page }) => {
  await fakeSpeechBrowser(page)
  const { chat } = await openChat(page, 'chat/alpha', c => {
    c.speech = { stt: false, tts: true }
    exchange(c, 'alpha', 's1', 'first?', 'answer one')
    c.push('alpha', 'submission.text', 's2', { text: 'look', attachments: [{ attachmentId: 'pic-1', kind: 'image', contentType: 'image/png', byteSize: 4, fileName: 'board.png' }] })
  })
  await choose(page.locator('.chat-row--agent'), 'Listen')
  await expect.poll(async () => (await speechSeen(page)).played.length).toBe(1)
  await page.getByRole('button', { name: 'View board.png' }).click()
  const viewer = page.locator('.chat-lightbox')
  await expect(viewer).toBeVisible()

  chat.remove('c-alpha', 'c-alpha-e3')
  await expect.poll(async () => (await speechSeen(page)).paused.length).toBeGreaterThan(0)
  await expect(viewer).toBeVisible()
  chat.remove('c-alpha', 'c-alpha-e4')
  await expect(viewer).toHaveCount(0)
})

test('rooms: a member deletes only their own messages; the owner anyone’s (#986)', async ({ page, browser }) => {
  const says = (c: FakeChat) => {
    c.pushRoom('R1', { id: 'owner', name: 'Owner' }, 'submission.text', 'M1', { text: 'from the owner' })
    c.pushRoom('R1', memberOne, 'submission.text', 'M2', { text: 'from the member' })
    c.pushRoom('R1', 'alpha', 'turn.message', 'M2', { text: 'said on the way' })
    c.pushRoom('R1', 'alpha', 'turn.final', 'M2', { text: 'from the agent', completion: 'completed' })
  }
  const chat = await openRoomAsMember(page, says)
  await page.locator('.chat-turn .act-head').click()
  await expect(page.getByText('said on the way')).toBeVisible()
  const mine = page.locator('.chat-row--you')
  const everywhere = (on: Page) => [
    on.locator('.chat-row', { hasText: 'from the owner' }), on.locator('.chat-row', { hasText: 'from the member' }),
    on.locator('.act-step-message'), on.locator('.chat-row--agent'),
  ]
  const deletable = async (on: Page) => {
    const has: boolean[] = []
    for (const row of everywhere(on)) has.push((await offered(row)).includes('Delete'))
    return has
  }
  expect(await deletable(page)).toEqual([false, true, false, false])

  // The chat service has the last word: what it refuses stays, and the page says why.
  chat.me = { id: 'u_m2', name: 'Someone else' }
  await choose(mine, 'Delete')
  await confirmDelete(page).getByRole('button', { name: 'Delete', exact: true }).click()
  await expect(page.locator('.chat-notice')).toContainText('you can delete only your own messages')
  await expect(mine).toContainText('from the member')
  chat.me = memberOne
  await choose(mine, 'Delete')
  await confirmDelete(page).getByRole('button', { name: 'Delete', exact: true }).click()
  await expect(mine).toHaveCount(0)
  await expect(page.locator('.chat-notice')).toHaveCount(0)

  const other = await browser.newPage()
  await openChat(other, 'chat/room%3AR1', c => { c.rooms.R1 = release(); says(c) })
  await expect(other.locator('.chat-status--live')).toBeVisible()
  await other.locator('.chat-turn .act-head').click()
  expect(await deletable(other)).toEqual([true, true, true, true])
  await other.close()
})

test('rooms: two agents work at once on cards of their own, each stopped by itself (AC10)', async ({ page }) => {
  const { chat } = await openChat(page, 'chat', c => {
    c.rooms.R1 = release()
    c.pushRoom('R1', memberOne, 'submission.text', 'M1', { text: '@alpha @beta look at this' })
  }, { alpha: 0 })
  // News in the room, and who is in it.
  await expect(roomRow(page, 'Release').locator('.chat-agent-new')).toBeVisible()
  await expect(roomRow(page, 'Release').locator('.chat-agent-caption')).toHaveText('alpha, beta · 2 people')
  await expect(navBadge(page, 'Chat')).toHaveText('1')
  await roomRow(page, 'Release').click()
  await expect(page).toHaveURL(/#chat\/room%3AR1$/)
  await expect(page.locator('.chat-row--other .chat-sender')).toHaveText('Member One')
  await expect(page.locator('.chat-status--live')).toBeVisible()
  await expect(navBadge(page, 'Chat')).toHaveCount(0)

  chat.pushRoom('R1', 'alpha', 'turn.started', 'S1')
  chat.pushRoom('R1', 'beta', 'turn.started', 'S2')
  chat.pushRoom('R1', 'alpha', 'turn.progress', 'S1', { activity: 'tool', toolName: 'Read' })
  chat.pushRoom('R1', 'beta', 'turn.progress', 'S2', { activity: 'tool', toolName: 'Bash' })
  chat.pushRoom('R1', 'alpha', 'turn.message', 'S1', { text: 'Reading it.' })
  const live = page.locator('.chat-turn--live')
  const card = (name: string) => page.getByRole('article', { name: `Activity of ${name}` })
  await expect(live).toHaveCount(2)
  await expect(card('alpha').locator('.act-step .act-step-text')).toHaveText(['Read', /^Reading it\./])
  await expect(card('beta').locator('.act-step .act-step-text')).toHaveText(['Bash'])
  await expect(card('beta').locator('.act-head')).toContainText('beta is using Bash…')
  // Each opens and closes by itself.
  await card('alpha').locator('.act-head').click()
  await expect(card('alpha').locator('.act-step')).toHaveCount(0)
  await expect(card('beta').locator('.act-step')).toHaveCount(1)

  // The composer has no Stop of its own: each card has one, for exactly its turn.
  await page.getByRole('button', { name: 'Stop beta' }).click()
  await expect(page.getByRole('button', { name: 'Stopping beta' })).toBeDisabled()
  await expect(page.getByRole('button', { name: 'Stop alpha' })).toBeEnabled()
  expect(chat.writes('POST', /:cancel$/).map(c => c.body)).toEqual([
    { protocol: 'fleet.conversation.v1', scope: 'current', agent: 'beta', targetSubmissionId: 'S2' },
  ])
  chat.pushRoom('R1', 'beta', 'turn.canceled', 'S2', { reason: 'user' })
  await expect(live).toHaveCount(1)
  await expect(page.locator('.chat-system')).toHaveText('beta: Stopped.')

  // Ended turns close to a line that says whose they were, above their own answer.
  chat.pushRoom('R1', 'alpha', 'turn.final', 'S1', { text: 'All fine.', completion: 'completed' })
  await expect(live).toHaveCount(0)
  await expect(card('alpha').locator('.act-head')).toHaveText(/^alpha2 steps/)
  await expect(page.locator('.chat-row--agent .chat-sender')).toHaveText(/^alpha/)
  await expect(card('beta').locator('.act-head')).toHaveText(/^beta1 step/)
})

test('rooms: a member has Stop on their own turn only, and nothing to create or change a room with', async ({ page }) => {
  const chat = await openRoomAsMember(page, c => {
    c.pushRoom('R1', c.me, 'submission.text', 'M1', { text: '@alpha mine' })
    c.pushRoom('R1', 'alpha', 'turn.started', 'S1', { authorPrincipalIds: [c.me.id] })
    c.pushRoom('R1', { id: 'owner', name: 'Owner' }, 'submission.text', 'M2', { text: '@beta the owner’s' })
    c.pushRoom('R1', 'beta', 'turn.started', 'S2', { authorPrincipalIds: ['owner'] })
  })
  await expect(page.locator('.chat-turn--live')).toHaveCount(2)
  await expect(page.locator('.chat-bubble--you')).toHaveText('You: @alpha mine')
  await expect(page.locator('.chat-bubble--other')).toHaveText('@beta the owner’s')
  await expect(page.getByRole('button', { name: /^Stop/ })).toHaveCount(1)
  await expect(page.getByRole('button', { name: 'Stop alpha' })).toBeVisible()
  await expect(roomRow(page, 'Release')).toBeVisible()
  await expect(page.getByRole('button', { name: 'New room' })).toHaveCount(0)
  await expect(page.getByRole('button', { name: 'Edit room' })).toHaveCount(0)

  // Muting is the member's own to do.
  await page.getByRole('button', { name: 'Mute this room' }).click()
  await expect(page.getByRole('button', { name: 'Mute this room' })).toHaveAttribute('aria-pressed', 'true')
  expect(chat.writes('PUT', /\/v1\/rooms\/R1\/mute$/).map(c => c.body)).toEqual([{ protocol: 'fleet.conversation.v1', muted: true }])
  await expect(roomRow(page, 'Release').locator('.chat-room-muted')).toBeVisible()
  await page.getByRole('button', { name: 'Mute this room' }).click()
  await expect(roomRow(page, 'Release').locator('.chat-room-muted')).toHaveCount(0)
  expect(chat.rooms.R1.muted).toBe(false)
})

test('rooms: the owner creates, changes and closes one; a refusal keeps the dialog and what was picked', async ({ page }) => {
  const { chat } = await openChat(page, 'chat')
  const user = (userId: string, displayName: string, role: string, revokedAt: string | null = null) =>
    ({ userId, displayName, role, createdAt: '2026-11-01T00:00:00Z', revokedAt, allowedAgents: [], activeDeviceCount: 1 })
  await page.route('**/api/auth/users', route => route.fulfill({ json: { users: [
    user('owner', 'Owner', 'owner'), user('u_m1', 'Member One', 'member'), user('u_m2', 'Member Two', 'member'),
    user('u_m3', 'Member Three', 'member', '2026-11-02T00:00:00Z'),
  ] } }))

  await page.getByRole('button', { name: 'New room' }).click()
  const dialog = page.getByRole('dialog')
  // Active members and agents with chat on, and the same warning as where members get their agents.
  await expect(dialog.getByRole('group', { name: 'People' }).locator('label')).toHaveText(['Member One', 'Member Two'])
  await expect(dialog.getByRole('group', { name: 'Agents' }).locator('label')).toHaveText(['Alpha(alpha)', 'Beta(beta)'])
  await expect(dialog.getByRole('note')).toContainText('Assigned members share this agent’s conversation context, memory, and tool permissions.')
  await expect(dialog.getByRole('button', { name: 'Create room' })).toBeDisabled()
  await dialog.getByLabel('Title').fill('Release')
  await dialog.getByLabel('Member One').check()
  await dialog.getByLabel('Alpha').check()

  chat.roomRefusal = { status: 409, code: 'member_unavailable' }
  await dialog.getByRole('button', { name: 'Create room' }).click()
  await expect(dialog.getByRole('alert')).toContainText('no longer has access')
  await expect(dialog.getByLabel('Member One')).toBeChecked()
  await dialog.getByRole('button', { name: 'Create room' }).click()
  await expect(dialog).toHaveCount(0)
  expect(chat.writes('POST', /^\/v1\/rooms$/).at(-1)!.body).toEqual(
    { protocol: 'fleet.conversation.v1', title: 'Release', memberIds: ['owner', 'u_m1'], agentNames: ['alpha'] })
  // The new room is opened.
  await expect(page.locator('.chat-thread-title')).toHaveText('Release')
  await expect(page.locator('.chat-thread-standing')).toHaveText('alpha · 2 people')
  await expect(roomRow(page, 'Release')).toHaveAttribute('aria-current', 'true')

  // Someone in the room whose access is gone since stays listed until taken out.
  chat.rooms.R1.members.push('u_m3')
  await page.reload()
  await page.getByRole('button', { name: 'Edit room' }).click()
  await expect(dialog.getByLabel('Member Three')).toBeChecked()
  await dialog.getByLabel('Title').fill('Launch')
  await dialog.getByLabel('Beta').check()
  await dialog.getByRole('button', { name: 'Save changes' }).click()
  await expect(dialog).toHaveCount(0)
  expect(chat.writes('PATCH', /^\/v1\/rooms\/R1$/).map(c => c.body)).toEqual(
    [{ protocol: 'fleet.conversation.v1', title: 'Launch', agentNames: ['alpha', 'beta'] }])
  await expect(page.locator('.chat-thread-title')).toHaveText('Launch')

  // Closing asks first, and leaves the list without a room and without a complaint.
  await page.getByRole('button', { name: 'Edit room' }).click()
  await dialog.getByRole('button', { name: 'Close room…' }).click()
  await dialog.getByRole('button', { name: 'Keep it' }).click()
  await dialog.getByRole('button', { name: 'Close room…' }).click()
  expect(chat.writes('DELETE', /./)).toHaveLength(0)
  await dialog.getByRole('button', { name: 'Close for good' }).click()
  await expect(dialog).toHaveCount(0)
  await expect(roomRow(page, 'Launch')).toHaveCount(0)
  await expect(page.getByText('Pick an agent to chat with.')).toBeVisible()
  expect(chat.writes('DELETE', /./).map(c => c.path)).toEqual(['/v1/rooms/R1'])
})

test('rooms: with no agent and no room yet, the owner can still create one for people only', async ({ page }) => {
  const { chat } = await openChat(page, 'chat', c => { c.agents = [] })
  await page.route('**/api/auth/users', route => route.fulfill({ json: { users: [
    { userId: 'u_m1', displayName: 'Member One', role: 'member', createdAt: '2026-11-01T00:00:00Z', revokedAt: null, allowedAgents: [], activeDeviceCount: 1 },
  ] } }))
  await expect(page.getByText('No agent has chat turned on.')).toBeVisible()
  await page.getByRole('button', { name: 'New room' }).click()
  const dialog = page.getByRole('dialog')
  await dialog.getByLabel('Title').fill('People')
  await dialog.getByLabel('Member One').check()
  await dialog.getByRole('button', { name: 'Create room' }).click()
  await expect(dialog).toHaveCount(0)
  expect(chat.writes('POST', /^\/v1\/rooms$/).map(c => c.body)).toEqual(
    [{ protocol: 'fleet.conversation.v1', title: 'People', memberIds: ['owner', 'u_m1'], agentNames: [] }])
  await expect(page.locator('.chat-thread-title')).toHaveText('People')
  await expect(page.locator('.chat-thread-standing')).toHaveText('2 people')
  await expect(roomRow(page, 'People')).toHaveAttribute('aria-current', 'true')
})

test('rooms: @ offers the room’s agents by keyboard and pointer; Escape leaves the text alone', async ({ page }) => {
  const { chat } = await openChat(page, 'chat/room%3AR1', c => {
    c.agents = [...c.agents, { agentName: 'gamma', displayName: 'Gamma', replySupported: true }]
    c.rooms.R1 = { ...release(), agents: ['alpha', 'beta', 'alphabet'] }
  })
  const input = page.getByLabel('Message Release')
  const options = page.getByRole('listbox', { name: 'Agents in this room' }).getByRole('option')
  await input.pressSequentially('hey @')
  // Only who is in the room: gamma is not.
  await expect(options).toHaveText(['@alpha', '@beta', '@alphabet'])
  await input.press('ArrowDown')
  await expect(options.nth(1)).toHaveAttribute('aria-selected', 'true')
  await input.press('Enter')
  await expect(input).toHaveValue('hey @beta ')
  await expect(options).toHaveCount(0)
  await input.pressSequentially('and @AL')
  await expect(options).toHaveText(['@alpha', '@alphabet'])
  await options.nth(1).click()
  await expect(input).toHaveValue('hey @beta and @alphabet ')
  await input.pressSequentially('or @be')
  await input.press('Escape')
  await expect(options).toHaveCount(0)
  await input.pressSequentially('t')
  await expect(options).toHaveCount(0)
  await expect(input).toHaveValue('hey @beta and @alphabet or @bet')
  expect(chat.writes('POST', /submissions$/)).toHaveLength(0)

  // A name typed in full needs no choosing: Enter sends, and the message is the person's own.
  await input.fill('')
  await input.pressSequentially('@beta')
  await input.press('Enter')
  expect(chat.writes('POST', /submissions$/).map(c => (c.body as { text: string }).text)).toEqual(['@beta'])
  await expect(page.locator('.chat-bubble--you')).toHaveText('You: @beta')

  // An agent's own chat has no such list.
  await chatAgent(page, 'Gamma').click()
  await page.getByLabel('Message Gamma').pressSequentially('@')
  await expect(options).toHaveCount(0)
})

test('rooms: taken out of one (4403), the page says so, forgets it and never asks for it again', async ({ page }) => {
  const chat = await openRoomAsMember(page, c => c.pushRoom('R1', { id: 'owner', name: 'Owner' }, 'submission.text', 'M1', { text: 'between us' }))
  await expect(page.locator('.chat-bubble--other')).toHaveText('between us')
  let streams = 0
  page.on('websocket', () => { streams++ })
  const lists = chat.calls.filter(c => c.path === '/v1/conversations').length
  await chat.dropRoom('R1')
  await expect(page.getByRole('alert')).toHaveText('You are no longer in this room, or it was closed.')
  await expect(page.getByText('between us')).toHaveCount(0)
  await expect(roomRow(page, 'Release')).toHaveCount(0)
  await expect.poll(() => chat.calls.filter(c => c.path === '/v1/conversations').length).toBe(lists + 1)

  const asked = chat.calls.filter(c => c.path.includes('/R1')).length
  // Longer than the first two reconnects would wait.
  await page.waitForTimeout(3000)
  expect(chat.calls.filter(c => c.path.includes('/R1'))).toHaveLength(asked)
  expect(streams).toBe(0)
  await page.getByRole('button', { name: 'All chats' }).click()
  await expect(page.getByText('No agents are assigned to your account yet.')).toBeVisible()
  // The link to it says the same.
  await page.goto('/#chat/room%3AR1')
  await page.reload()
  await expect(page.getByRole('alert')).toHaveText('You are no longer in this room, or it was closed.')
})

test.describe('chat on a phone', () => {
  test.use({ viewport: { width: 390, height: 844 } })

  test('the list and the thread take turns on the screen', async ({ page }) => {
    await openChat(page, 'chat', chat => {
      exchange(chat, 'alpha', 's1', 'first', 'answer one')
      chat.push('alpha', 'submission.text', 's2', { text: 'next' })
      chat.push('alpha', 'turn.message', 's2', { text: 'On it.' })
    })
    await expect(chatAgent(page, 'Alpha')).toBeVisible()
    await expect(page.locator('.chat-thread')).toBeHidden()

    await chatAgent(page, 'Alpha').click()
    await expect(page.locator('.chat-bubble--agent')).toHaveText(/answer one/)
    await expect(page.locator('.chat-agents')).toBeHidden()
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth + 1)).toBe(true)

    // The reactions offered (#878) are all on screen, beside either edge and inside a card.
    for (const row of ['.chat-row--you', '.chat-row--agent', '.act-step']) {
      await page.locator(row).first().getByRole('button', { name: 'React', exact: true }).click()
      for (const emoji of await page.locator('.chat-react-options button').all()) await expect(emoji).toBeInViewport({ ratio: 1 })
      await page.keyboard.press('Escape')
    }

    await page.getByRole('button', { name: 'All chats' }).click()
    await expect(chatAgent(page, 'Alpha')).toBeVisible()
    await expect(page.locator('.chat-thread')).toBeHidden()
  })

  test('the ··· menu of the first and the last message is all on screen (#996)', async ({ page }) => {
    await openChat(page, 'chat/alpha', chat => {
      for (let i = 1; i <= 12; i++) exchange(chat, 'alpha', `s${i}`, `question ${i}`, i % 2 ? `answer ${i}` : `answer ${i} `.repeat(30))
      chat.push('alpha', 'submission.text', 's13', { text: 'ok' })
      chat.push('alpha', 'turn.message', 's13', { text: 'On it.' })
    })
    await expect(page.locator('.chat-status--live')).toBeAttached()
    await expect(page.locator('.act-step')).toBeInViewport()
    const shown = async (row: Locator) => {
      const scroller = page.locator('.chat-scroll')
      const at = await scroller.evaluate(el => el.scrollTop)
      await moreActions(row).click()
      for (const item of await row.locator('.chat-more-menu button').all()) await expect(item).toBeInViewport({ ratio: 1 })
      // In the thread, not only on the page: what the header or the composer covers cannot be read.
      const [menu, view] = [(await row.locator('.chat-more-menu').boundingBox())!, (await scroller.boundingBox())!]
      expect(menu.y).toBeGreaterThanOrEqual(view.y)
      expect(menu.y + menu.height).toBeLessThanOrEqual(view.y + view.height)
      expect([menu.x >= 0, menu.x + menu.width <= 390]).toEqual([true, true])
      expect(await scroller.evaluate(el => [el.scrollTop, el.scrollWidth - el.clientWidth])).toEqual([at, 0])
      expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(390)
      await page.keyboard.press('Escape')
    }
    for (const row of [page.locator('.act-step'), page.locator('.chat-row--you').last()]) await shown(row)
    await page.locator('.chat-scroll').evaluate(el => { el.scrollTop = 0 })
    for (const row of [page.locator('.chat-row--you').first(), page.locator('.chat-row--agent').first()]) await shown(row)
  })
})

// ── Usage ───────────────────────────────────────────────────────────────────────────────────────

for (const usageEnabled of [undefined, false, true]) {
  test(`Usage navigation follows setup status (${usageEnabled}) without blocking direct access`, async ({ page }) => {
    const setupLoaded = page.waitForResponse(r => new URL(r.url()).pathname === '/api/setup/status')
    await open(page, 'agents', fleet => {
      fleet.refuse['GET /api/setup/status'] = { status: 200, json: {
        telegram: { configured: true }, gitHub: { configured: true }, usageEnabled,
      } }
      fleet.refuse['GET /api/usage'] = { status: 503, json: { error: 'usage_disabled' } }
    })
    await (await setupLoaded).finished()
    const nav = page.getByRole('navigation', { name: 'Pages' }).getByRole('button', { name: 'Usage' })
    if (usageEnabled) {
      await expect(nav).toBeVisible()
      await nav.click()
      await expect(page).toHaveURL(/#usage$/)
    } else {
      await expect(nav).toHaveCount(0)
      await page.goto('/#usage')
      await expect(page.getByText('Usage collection is off on this deployment.')).toBeVisible()
      await expect(nav).toHaveCount(0)
    }
  })
}

type UsageAnswer = { status: number; json: unknown; delayMs?: number }

const usageGroup = (agent: string, over: Record<string, unknown> = {}) => ({
  agent, provider: 'claude', model: 'model-x',
  reported_value: '150', eligible_turns: 3, measured_turns: 2, reset_excluded: 1,
  buckets: [
    { start: '2026-01-05T08:00:00Z', reported_value: '100', eligible_turns: 2, measured_turns: 2, reset_excluded: 0 },
    { start: '2026-01-05T09:00:00Z', reported_value: '50', eligible_turns: 1, measured_turns: 0, reset_excluded: 1 },
  ],
  ...over,
})

const usageAnswer = (groups: unknown[], over: Record<string, unknown> = {}): UsageAnswer => ({
  status: 200,
  json: {
    from: '2026-01-04T10:00:00.000Z', to: '2026-01-05T10:00:00.000Z', metric: 'output_tokens', bucket_seconds: 3600,
    matched_groups: groups.length, groups_shown: groups.length, truncated: false, groups, ...over,
  },
})

for (const scenario of ['disabled', 'empty', 'failed', 'visible'] as const) {
  test(`Agents 24h usage strip: ${scenario}`, async ({ page }) => {
    const fleet = new FakeFleet()
    fleet.refuse['GET /api/setup/status'] = { status: 200, json: {
      telegram: { configured: true }, gitHub: { configured: true },
      usageEnabled: scenario !== 'disabled',
    } }
    await fleet.install(page)
    const requests = new Map<string, URLSearchParams>()
    await page.route(url => url.pathname === '/api/usage', async route => {
      const query = new URL(route.request().url()).searchParams
      const metric = query.get('metric')!
      requests.set(metric, query)
      const groups = scenario === 'visible'
        ? [...Array.from({ length: 6 }, (_, i) => usageGroup('alpha', {
          model: `model-${i + 1}`, reported_value: metric === 'output_tokens' ? String(11000 - i) : '1200000',
        })), usageGroup('alpha', { provider: 'ollama', model: 'local-x', reported_value: '500', measured_turns: 3, reset_excluded: 0 })]
        : [usageGroup('alpha', { reported_value: null, measured_turns: 0 })]
      const answer = scenario === 'failed'
        ? { status: 503, json: { error: 'usage_unavailable' } }
        : usageAnswer(groups, { metric, truncated: scenario === 'visible' && metric === 'input_tokens' })
      await route.fulfill({ status: answer.status, json: answer.json }).catch(() => {})
    })
    const setupLoaded = page.waitForResponse(r => new URL(r.url()).pathname === '/api/setup/status')
    await page.goto('/#agents')
    await (await setupLoaded).finished()
    await expect(agentRow(page, 'alpha')).toBeVisible()
    // #728: the 24h usage of each provider is the footer of its card on Agents.
    const strip = page.getByRole('group', { name: 'Claude 24h usage' })

    if (scenario === 'disabled') {
      await expect(strip).toHaveCount(0)
      expect(requests.size).toBe(0)
      return
    }
    await expect.poll(() => [...requests.keys()].sort()).toEqual(['input_tokens', 'output_tokens'])
    const input = requests.get('input_tokens')!
    const output = requests.get('output_tokens')!
    expect(input.get('from')).toBe(output.get('from'))
    expect(input.get('to')).toBe(output.get('to'))
    expect(Date.parse(input.get('to')!) - Date.parse(input.get('from')!)).toBe(24 * 60 * 60 * 1000)

    if (scenario === 'visible') {
      await expect(strip.locator('.provider-card-model')).toHaveCount(3)
      await expect(strip.locator('.provider-card-model').first()).toHaveText('model-11.2M / 11K · 3 turns · subtotal')
      await expect(strip).toContainText('+3 more')
      await expect(page.getByRole('region', { name: 'AI providers' })).toContainText('24h usage is partial')
      // A provider without a card (a local model) keeps one muted row below the cards.
      await expect(page.getByRole('group', { name: 'Other 24h usage' }).locator('.provider-card-model'))
        .toHaveText(['ollama / local-x500 / 500 · 3 turns'])
      await strip.locator('.provider-card-model').first().click()
      await expect(page).toHaveURL(/#usage$/)
    } else {
      await expect(strip).toHaveCount(0)
    }
  })
}

test('Agents strip: a named login has its own card with its spend limit and its agents 24h usage (#820)', async ({ page }) => {
  const fleet = new FakeFleet()
  const login = { connected: true, expired: false, expiresAt: '2030-01-01T00:00:00Z' }
  fleet.refuse['GET /api/setup/status'] = { status: 200, json: {
    telegram: { configured: true }, gitHub: { configured: true }, usageEnabled: true,
    providers: { claude: login, codex: login, gemini: login, profiles: [{ provider: 'codex', profile: 'work', ...login }] },
  } }
  fleet.agents = fleet.agents.map(a => a.agentName === 'beta' ? { ...a, credentialProfile: 'work' } : a)
  await fleet.install(page)
  await page.route(url => url.pathname === '/api/setup/providers/quota', route => route.fulfill({ json: [
    { provider: 'codex', status: 'ok', plan: 'plus', observedAt: new Date().toISOString(),
      windows: [{ kind: 'five_hour', usedPercent: 10, resetsAt: null }] },
    { provider: 'codex', profile: 'work', status: 'warning', plan: 'enterprise_cbp_usage_based', observedAt: new Date().toISOString(),
      windows: [{ kind: 'individual_limit', usedPercent: 85, resetsAt: null, used: 4250, limit: 5000, unit: 'credit' }] },
  ] }))
  await page.route(url => url.pathname === '/api/usage', async route => {
    const metric = new URL(route.request().url()).searchParams.get('metric')!
    const answer = usageAnswer([
      usageGroup('alpha', { provider: 'codex', model: 'gpt-default', reported_value: '300', measured_turns: 3, reset_excluded: 0 }),
      usageGroup('beta', { provider: 'codex', model: 'gpt-work', reported_value: '700', measured_turns: 3, reset_excluded: 0 }),
    ], { metric })
    await route.fulfill({ status: answer.status, json: answer.json }).catch(() => {})
  })
  await page.goto('/#agents')

  const work = page.locator('[data-provider-card="codex/work"]')
  await expect(work.locator('.provider-card-name')).toHaveText('Codex · work')
  await expect(work.locator('.provider-card-name')).toHaveAttribute('href', '#credentials')
  await expect(work.locator('.quota-row')).toContainText('Monthly credit limit remaining')
  await expect(work.locator('.quota-row')).toContainText('4,250 of 5,000 credits')
  await expect(work.locator('.quota-row-percent')).toHaveText('15%')
  await expect(page.getByRole('group', { name: 'Codex · work 24h usage' }).locator('.provider-card-name, .provider-card-model-name'))
    .toHaveText(['gpt-work'])
  await expect(page.getByRole('group', { name: 'Codex 24h usage' }).locator('.provider-card-model-name')).toHaveText(['gpt-default'])
  await expect(page.locator('[data-provider-card="codex"] .quota-row')).toContainText('5-hour remaining')
})

/** Opens #usage with `/api/usage` answered by `respond`, called with each request's query and its number. */
async function openUsage(page: Page, respond: (query: URLSearchParams, n: number) => UsageAnswer) {
  const fleet = new FakeFleet()
  fleet.refuse['GET /api/setup/status'] = { status: 200, json: {
    telegram: { configured: true }, gitHub: { configured: true }, usageEnabled: true,
  } }
  await fleet.install(page)
  const requests: URLSearchParams[] = []
  await page.route(url => url.pathname === '/api/usage', async route => {
    const query = new URL(route.request().url()).searchParams
    requests.push(query)
    const answer = respond(query, requests.length)
    if (answer.delayMs) await new Promise(r => setTimeout(r, answer.delayMs))
    await route.fulfill({ status: answer.status, json: answer.json }).catch(() => { /* aborted by a newer request */ })
  })
  await page.goto('/#usage')
  await expect(page.locator('.view-page-title', { hasText: 'Usage' })).toBeVisible()
  return requests
}

const usageRow = (page: Page, agent: string) => page.locator('.usage-row', { has: page.locator('.usage-select', { hasText: agent }) })

test('#usage loads once with the last 24 hours of output tokens, and rows select the chart by click and keyboard', async ({ page }) => {
  const requests = await openUsage(page, () => usageAnswer([usageGroup('agent-a'), usageGroup('agent-b', { reported_value: '90', measured_turns: 3, reset_excluded: 0 })]))

  await expect(page.locator('.usage-chart-title')).toHaveText('All matching')
  await expect(usageRow(page, 'agent-a').locator('.usage-value')).toHaveText('150 (subtotal)')
  await expect(usageRow(page, 'agent-a')).toContainText('2 of 3 turns reported · 1 turn reset, excluded')
  await expect(page.locator('.usage-note').first()).toContainText('not a bill')

  expect(requests).toHaveLength(1)
  const [first] = requests
  expect(first.get('metric')).toBe('output_tokens')
  expect(first.get('from')).toMatch(/^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z$/)
  expect(Date.parse(first.get('to')!) - Date.parse(first.get('from')!)).toBe(24 * 3_600_000)

  await usageRow(page, 'agent-b').click()
  await expect(page.locator('.usage-chart-title')).toHaveText('agent-b · claude · model-x')

  await page.locator('.usage-select', { hasText: 'agent-a' }).focus()
  await page.keyboard.press('ArrowDown')
  await expect(page.locator('.usage-select', { hasText: 'agent-b' })).toBeFocused()
  await expect(page.locator('.usage-select', { hasText: 'agent-b' })).toHaveAttribute('aria-pressed', 'true')
  await page.keyboard.press('ArrowUp')
  await expect(page.locator('.usage-chart-title')).toHaveText('agent-a · claude · model-x')

  await page.getByRole('button', { name: 'All matching' }).click()
  await expect(page.locator('.usage-chart-title')).toHaveText('All matching')
  await expect(page.getByRole('button', { name: 'All matching' })).toHaveAttribute('aria-pressed', 'true')

  // Nothing polls: only the explicit Refresh fetches again.
  await page.waitForTimeout(1200)
  expect(requests).toHaveLength(1)
  await page.getByRole('button', { name: 'Refresh' }).click()
  await expect.poll(() => requests.length).toBe(2)
})

test('#usage top turns follow individual selection and link to the dashboard workflow view', async ({ page }) => {
  const top_turns = Array.from({ length: 6 }, (_, i) => ({
    turn_id: `turn-example-${i}`, turn_started_at: '2026-01-05T09:01:00Z', reported_value: '1234',
    ...(i === 0 ? { workflow_id: 'run/example #1', duration_ms: 12_400, input_tokens: '1000', output_tokens: null } : {}),
  }))
  await openUsage(page, () => usageAnswer([
    usageGroup('agent-a', { top_turns }), usageGroup('agent-b', { top_turns: [] }), usageGroup('agent-c'),
  ]))
  const panel = page.getByRole('region', { name: 'Top 5 turns by output tokens' })
  await expect(panel).toHaveCount(0)
  await usageRow(page, 'agent-a').click()
  await expect(panel).toContainText('agent-a · claude · model-x')
  const rows = panel.locator('tbody tr')
  await expect(rows).toHaveCount(5)
  await expect(rows.first()).toContainText('#1')
  await expect(rows.first()).toContainText('1,234')
  await expect(rows.first()).toContainText('12.4s · 1,000 in')
  await expect(rows.first().locator('time')).toHaveAttribute('title', 'Mon, 05 Jan 2026 09:01:00 GMT')
  await expect(rows.nth(1).locator('code')).toHaveAttribute('title', 'turn-example-1')
  await usageRow(page, 'agent-b').click()
  await expect(panel).toContainText('No individual turns reported for this metric in this range.')
  await usageRow(page, 'agent-c').click()
  await expect(panel).toHaveCount(0)
  await usageRow(page, 'agent-a').click()
  await page.getByRole('button', { name: 'All matching', exact: true }).click()
  await expect(panel).toHaveCount(0)
  await usageRow(page, 'agent-a').click()
  const link = panel.getByRole('link', { name: 'run/example #1' })
  await expect(link).toHaveAttribute('href', '#workflows/run%2Fexample%20%231')
  await link.focus()
  await link.press('Enter')
  await expect(page).toHaveURL(/#workflows\/run%2Fexample%20%231$/)
  await expect(page.locator('.view-page-title', { hasText: 'Workflows' })).toBeVisible()
})

test('#usage top turns are visible for the only matching group without selection', async ({ page }) => {
  await openUsage(page, () => usageAnswer([usageGroup('agent-a', { top_turns: [] })]))
  await expect(page.getByRole('region', { name: 'Top 5 turns by output tokens' }))
    .toContainText('No individual turns reported for this metric in this range.')
})

test('#usage survives a reload and sends exact filters and the week preset only when asked', async ({ page }) => {
  const requests = await openUsage(page, () => usageAnswer([usageGroup('agent-a')]))
  await page.reload()
  await expect(page.locator('.usage-chart-title')).toHaveText('agent-a · claude · model-x')
  const afterReload = requests.length

  const filters = page.locator('.usage-filters')
  await filters.getByLabel('Agent').fill('agent-a')
  await filters.getByLabel('Model').fill('model-x')
  expect(requests).toHaveLength(afterReload)   // typing alone sends nothing
  await page.getByRole('button', { name: 'Apply' }).click()
  await expect.poll(() => requests.length).toBe(afterReload + 1)
  expect(requests.at(-1)!.get('agent')).toBe('agent-a')
  expect(requests.at(-1)!.get('model')).toBe('model-x')
  expect(requests.at(-1)!.has('provider')).toBe(false)

  await page.getByRole('button', { name: 'Last 7 days' }).click()
  await expect.poll(() => requests.length).toBe(afterReload + 2)
  const week = requests.at(-1)!
  expect(Date.parse(week.get('to')!) - Date.parse(week.get('from')!)).toBe(168 * 3_600_000)
})

test('an older answer never replaces a newer filter', async ({ page }) => {
  await openUsage(page, query => query.get('metric') === 'output_tokens'
    ? { ...usageAnswer([usageGroup('slow-agent')]), delayMs: 900 }
    : usageAnswer([usageGroup('fast-agent')], { metric: 'cost_usd' }))

  await page.getByLabel('Metric').selectOption('cost_usd')
  await expect(page.locator('.usage-chart-title')).toHaveText('fast-agent · claude · model-x')
  await page.waitForTimeout(1300)
  await expect(page.locator('.usage-chart-title')).toHaveText('fast-agent · claude · model-x')
  await expect(page.getByText('slow-agent')).toHaveCount(0)
})

for (const [error, text] of [
  ['usage_disabled', 'Usage collection is off on this deployment.'],
  ['usage_not_configured', 'Usage collection is on but not configured'],
] as const) {
  test(`#usage names ${error} and offers no fake data`, async ({ page }) => {
    await openUsage(page, () => ({ status: 503, json: { error } }))
    await expect(page.locator('.usage-failure')).toContainText(text)
    await expect(page.locator('.usage-table')).toHaveCount(0)
  })
}

test('#usage unavailable offers Retry for the current filters, and a failed refresh keeps the last answer as stale', async ({ page }) => {
  const requests = await openUsage(page, (_, n) => n === 2 ? usageAnswer([usageGroup('agent-a')]) : { status: 503, json: { error: 'usage_unavailable' } })

  await expect(page.locator('.usage-failure')).toContainText('Usage data is unavailable right now.')
  await page.locator('.usage-failure').getByRole('button', { name: 'Retry' }).click()
  await expect(page.locator('.usage-chart-title')).toHaveText('agent-a · claude · model-x')
  expect(requests[1].get('metric')).toBe(requests[0].get('metric'))

  await page.getByRole('button', { name: 'Refresh' }).click()
  await expect(page.locator('.usage-stale')).toContainText(/Showing the last answer, fetched at/)
  await expect(page.locator('.usage-chart-title')).toHaveText('agent-a · claude · model-x')
  await expect(page.locator('.usage-stale').getByRole('button', { name: 'Retry' })).toBeVisible()
})

test('#usage shows not reported, reset-only and empty as states, never as 0', async ({ page }) => {
  await openUsage(page, query => query.get('metric') === 'output_tokens'
    ? usageAnswer([
      usageGroup('agent-none', { reported_value: null, measured_turns: 0, reset_excluded: 0, buckets: [] }),
      usageGroup('agent-reset', { reported_value: null, eligible_turns: 0, measured_turns: 0, reset_excluded: 2, buckets: [] }),
    ])
    : usageAnswer([]))

  await expect(usageRow(page, 'agent-none').locator('.usage-value')).toHaveText('not reported')
  await expect(usageRow(page, 'agent-reset').locator('.usage-value')).toHaveText('reset turns only')
  await expect(page.locator('.usage-chart-empty')).toContainText('did not report')
  await usageRow(page, 'agent-reset').click()
  await expect(page.locator('.usage-chart-empty')).toContainText('Only reset turns')
  await expect(page.locator('.usage-table td.usage-value', { hasText: /^0$/ })).toHaveCount(0)

  await page.getByLabel('Metric').selectOption('input_tokens')
  await expect(page.getByText('No recorded turns in this range.')).toBeVisible()
})

for (const colorScheme of ['light', 'dark'] as const) {
  test.describe(`usage on a 360px phone, ${colorScheme}`, () => {
    test.use({ viewport: { width: 360, height: 800 }, colorScheme })

    test('is reachable under More and never scrolls sideways', async ({ page }, testInfo) => {
      await openUsage(page, () => usageAnswer([usageGroup('agent-with-a-long-name-for-wrapping'), usageGroup('agent-b')], { truncated: true, matched_groups: 23 }))
      await expect(page.locator('.usage-chart-title')).toHaveText('All matching')
      await expect(page.locator('.usage-chart-value')).toContainText('returned groups only')
      await expect(page.getByText('Showing the top 2 of 23 groups.')).toBeVisible()
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth + 1)).toBe(true)

      await page.screenshot({ path: testInfo.outputPath(`usage-360-${colorScheme}.png`), fullPage: true })
      const aria = await page.locator('.usage-view').ariaSnapshot()
      await testInfo.attach(`usage-360-${colorScheme}.aria.yml`, { body: aria, contentType: 'text/yaml' })
      expect(aria).toContain('table')
      expect(aria).toContain('button "Refresh"')
      expect(aria).toContain('img "Output tokens for All matching')

      await page.goto('/#agents')
      await page.locator('.tabbar').getByRole('button', { name: 'More' }).click()
      await page.locator('.sidenav-item', { hasText: 'Usage' }).click()
      await expect(page).toHaveURL(/#usage$/)
    })
  })
}

test.describe('usage in a browser east of UTC', () => {
  test.use({ timezoneId: 'Asia/Bishkek' })   // UTC+6: a local formatter would show 16:00 for 10:00Z

  test('chart axes stay in UTC and the inspection tooltip gives both time zones', async ({ page }) => {
    await openUsage(page, () => usageAnswer([usageGroup('agent-a', {
      buckets: [{ start: '2026-01-05T09:00:00Z', reported_value: '42', eligible_turns: 1, measured_turns: 1, reset_excluded: 0 }],
    })]))

    const scale = page.locator('.usage-chart-scale span')
    await expect(scale.first()).toContainText('10:00')   // from 2026-01-04T10:00Z
    await expect(scale.last()).toContainText('10:00')    // to 2026-01-05T10:00Z
    await expect(page.locator('.usage-chart-scale')).not.toContainText('16:00')

    const inspector = page.getByRole('group', { name: 'Inspect hourly buckets with the arrow keys' })
    const tip = page.locator('.usage-chart-tooltip')
    await page.locator('.usage-chart-dot').hover()
    await expect(tip).toContainText(/3:00 PM local|15:00 local/)
    await expect(tip).toContainText('2026-01-05 09:00 UTC')
    await expect(tip).toContainText('42')
    await expect(tip).toContainText('1/1 turns measured')
    await expect(page.locator('.usage-chart-crosshair')).toHaveCount(1)
    await expect(page.locator('.usage-chart-active-dot')).toBeVisible()

    await inspector.focus()
    await inspector.press('ArrowLeft')
    await expect(tip).toContainText('Not reported')
    await expect(tip).toContainText('0/0 turns measured')
    await expect(page.locator('.usage-chart-active-dot')).toHaveCount(0)
    await inspector.press('ArrowRight')
    await expect(tip).toContainText('42')
  })
})

// ── MCP header mappings (#593) ──────────────────────────────────────────────────────────────────

const MCP_URL = 'https://mcp.example.test/mcp'

function withMappings(fleet: FakeFleet, headerEnvRefs: { headerName: string; envRefName: string }[]) {
  fleet.configs.alpha = {
    ...configOf('alpha'),
    envRefs: ['EXAMPLE_KEY', 'EXAMPLE_SECRET'],
    mcpEndpoints: [{ mcpName: 'example', url: MCP_URL, transportType: 'http', headerEnvRefs }],
  }
}

async function openToolsTab(page: Page, phone = false) {
  const alpha = agentRow(page, 'alpha')
  if (phone) {
    // A phone has no row icons: the opened row lists its actions by name.
    await alpha.locator('.agent-row-summary').click()
    await alpha.locator('.agent-row-detail-actions').getByRole('button', { name: 'Edit config' }).click()
  } else {
    await overflow(alpha).click()
    await alpha.locator('.agent-row-overflow').getByRole('button', { name: 'edit config' }).click()
  }
  const dialog = page.locator('.config-modal-sectioned')
  await dialog.getByRole('tab', { name: /Tools/ }).click()
  return dialog.getByRole('group', { name: 'Headers of example' })
}

test('MCP header mappings: add, edit, save, reopen and remove send and show names only', async ({ page }, testInfo) => {
  const fleet = await open(page, 'agents', f => withMappings(f, []))
  let headers = await openToolsTab(page)
  const dialog = page.locator('.config-modal-sectioned')

  await headers.getByRole('button', { name: 'Add header' }).click()
  await headers.getByLabel('Header name 1 of example').fill('X-Example-Key')
  await headers.getByLabel('Env Ref of header 1 of example').selectOption('EXAMPLE_KEY')
  await headers.getByRole('button', { name: 'Add header' }).click()
  await headers.getByLabel('Header name 2 of example').fill('X-Example-Secret')
  await headers.getByLabel('Env Ref of header 2 of example').selectOption('EXAMPLE_SECRET')
  // The reference is picked from the agent's own Env Refs; there is no field for a value.
  await expect(headers.getByLabel('Env Ref of header 1 of example').locator('option')).toHaveText(['choose an Env Ref…', 'EXAMPLE_KEY', 'EXAMPLE_SECRET'])
  await page.screenshot({ path: testInfo.outputPath('mcp-headers-desktop.png'), fullPage: true })

  await dialog.getByRole('button', { name: 'Save', exact: true }).click()
  await expect(dialog.locator('.config-modal-footer .config-feedback-success')).toHaveText('Saved')
  const sent = fleet.writes('PUT', '/api/agents/alpha/config')[0].body as { mcpEndpoints: unknown[] }
  expect(sent.mcpEndpoints).toEqual([{ mcpName: 'example', url: MCP_URL, transportType: 'http', headerEnvRefs: [
    { headerName: 'X-Example-Key', envRefName: 'EXAMPLE_KEY' },
    { headerName: 'X-Example-Secret', envRefName: 'EXAMPLE_SECRET' },
  ] }])

  await dialog.getByTitle('Close').click()
  headers = await openToolsTab(page)
  await expect(headers.getByLabel('Header name 2 of example')).toHaveValue('X-Example-Secret')
  await expect(headers.getByLabel('Env Ref of header 2 of example')).toHaveValue('EXAMPLE_SECRET')

  await headers.getByRole('button', { name: 'Remove header 1 of example' }).click()
  await headers.getByRole('button', { name: 'Remove header 1 of example' }).click()
  await dialog.getByRole('button', { name: 'Save', exact: true }).click()
  await expect(dialog.locator('.config-modal-footer .config-feedback-success')).toHaveText('Saved')
  // Removing every row sends [], which clears the stored mappings.
  expect((fleet.writes('PUT', '/api/agents/alpha/config')[1].body as { mcpEndpoints: { headerEnvRefs: unknown }[] }).mcpEndpoints[0].headerEnvRefs).toEqual([])
})

test('MCP header mappings: a dangling reference stays visible, and a refused save keeps the draft', async ({ page }) => {
  const fleet = await open(page, 'agents', f => withMappings(f, [{ headerName: 'X-Example-Key', envRefName: 'REMOVED_KEY' }]))
  const headers = await openToolsTab(page)
  const dialog = page.locator('.config-modal-sectioned')

  await expect(headers.getByLabel('Env Ref of header 1 of example')).toHaveValue('REMOVED_KEY')
  await expect(headers.getByLabel('Env Ref of header 1 of example').locator('option:checked')).toHaveText('REMOVED_KEY (not an Env Ref of this agent)')
  await expect(headers.getByText('REMOVED_KEY is not an Env Ref of this agent')).toBeVisible()

  fleet.refuse['PUT /api/agents/alpha/config'] = { status: 400, json: { error: "mcp_header_ref_missing: MCP endpoint 'example' maps X-Other to OTHER_KEY, which is not an Env Ref of this agent." } }
  await headers.getByLabel('Header name 1 of example').fill('X-Other')
  await dialog.getByRole('tab', { name: /General/ }).click()
  await dialog.getByRole('button', { name: 'Save', exact: true }).click()
  // The refusal brings the endpoints back into view, beside the draft it refused.
  const panel = dialog.locator('.config-section-panel[data-section="tools"]')
  await expect(panel.locator('.config-feedback-error', { hasText: 'mcp_header_ref_missing' })).toBeVisible()
  await expect(headers.getByLabel('Header name 1 of example')).toHaveValue('X-Other')
})

for (const colorScheme of ['light', 'dark'] as const) {
  test.describe(`MCP header editor on a 360px phone, ${colorScheme}`, () => {
    test.use({ viewport: { width: 360, height: 800 }, colorScheme })

    test('fits without sideways scroll and names every control', async ({ page }, testInfo) => {
      // The phone layout has no side navigation to wait for: wait for the agent instead.
      const fleet = new FakeFleet()
      withMappings(fleet, [
        { headerName: 'X-Example-Key', envRefName: 'EXAMPLE_KEY' },
        { headerName: 'X-Example-Secret-With-A-Long-Name', envRefName: 'EXAMPLE_SECRET' },
      ])
      await fleet.install(page)
      await page.goto('/#agents')
      await expect(agentRow(page, 'alpha')).toBeVisible()
      const headers = await openToolsTab(page, true)
      await expect(headers.getByLabel('Header name 2 of example')).toBeVisible()
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth + 1)).toBe(true)
      for (const control of [headers.getByLabel('Header name 2 of example'), headers.getByLabel('Env Ref of header 2 of example'),
        headers.getByRole('button', { name: 'Remove header 2 of example' })]) {
        const box = (await control.boundingBox())!
        expect(box.x).toBeGreaterThanOrEqual(0)
        expect(box.x + box.width).toBeLessThanOrEqual(360)
      }

      await page.screenshot({ path: testInfo.outputPath(`mcp-headers-360-${colorScheme}.png`), fullPage: true })
      const aria = await headers.ariaSnapshot()
      await testInfo.attach(`mcp-headers-360-${colorScheme}.aria.yml`, { body: aria, contentType: 'text/yaml' })
      expect(aria).toContain('textbox "Header name 1 of example"')
      expect(aria).toContain('combobox "Env Ref of header 2 of example"')
      expect(aria).toContain('button "Add header"')
    })
  })
}

// ── Picking tools from each MCP server's own list ───────────────────────────────────────────────

const ALWAYS_ON = ['Read', 'Write', 'Edit', 'Bash', 'Glob', 'Grep']

/** alpha with two servers: one that lists its tools, and one that cannot be asked for them. */
function withServers(fleet: FakeFleet) {
  fleet.configs.alpha = {
    ...configOf('alpha'),
    envRefs: ['EXAMPLE_KEY'],
    tools: ['Read', 'WebFetch', 'mcp__example__zeta_lookup', 'mcp__guarded__orders_get', 'mcp__removed__thing']
      .map(toolName => ({ toolName, isEnabled: true })),
    mcpEndpoints: [
      { mcpName: 'example', url: MCP_URL, transportType: 'http', headerEnvRefs: [] },
      { mcpName: 'guarded', url: 'https://guarded.example.test/mcp', transportType: 'http', headerEnvRefs: [{ headerName: 'X-Example-Key', envRefName: 'EXAMPLE_KEY' }] },
    ],
  }
  fleet.mcpTools.alpha = {
    agent: 'alpha',
    alwaysOn: ALWAYS_ON,
    servers: [
      { name: 'example', status: 'ok', reason: null, truncated: false, tools: [
        { name: 'alpha_list', description: 'Lists every thing the account holds.' },
        { name: 'zeta_lookup', description: 'Looks one thing up by its id.\nReturns null when there is none.' },
      ] },
      { name: 'fleet-memory', status: 'ok', reason: null, truncated: false, tools: [{ name: 'memory_search', description: 'Searches shared memory.' }] },
      { name: 'guarded', status: 'needs_agent_secret', reason: 'Header X-Example-Key carries EXAMPLE_KEY, a GitHub App secret: only the forwarder can turn it into a token.', tools: [], truncated: false },
    ],
  }
}

async function openTools(page: Page, phone = false) {
  await openToolsTab(page, phone)
  return page.locator('.config-modal-sectioned .config-section-panel[data-section="tools"]')
}

function sentTools(fleet: FakeFleet, index = 0): string[] {
  return (fleet.writes('PUT', '/api/agents/alpha/config')[index].body as { tools: string[] }).tools
}

test('tools: each server lists its tools with descriptions, and a tick is what gets saved', async ({ page }, testInfo) => {
  const fleet = await open(page, 'agents', withServers)
  const panel = await openTools(page)
  const dialog = page.locator('.config-modal-sectioned')

  const asked = () => fleet.writes('POST', '/api/agents/alpha/mcp-tools').length

  const example = panel.getByRole('region', { name: 'MCP server example' })
  const table = example.getByRole('table', { name: 'Tools of example' })
  await expect(table.getByRole('row')).toHaveCount(3)
  await expect(table.getByRole('row', { name: /alpha_list/ })).toContainText('Lists every thing the account holds.')
  // A row shows the description's first line.
  await expect(table.getByRole('row', { name: /zeta_lookup/ })).toContainText('Looks one thing up by its id.')
  await expect(table.getByRole('row', { name: /zeta_lookup/ })).not.toContainText('Returns null')
  await expect(example.getByText('1 of 2 granted')).toBeVisible()
  await expect(panel.getByRole('checkbox', { name: 'mcp__example__zeta_lookup' })).toBeChecked()
  await expect(panel.getByRole('checkbox', { name: 'mcp__example__alpha_list' })).not.toBeChecked()

  const askedBeforeSave = asked()
  expect(askedBeforeSave).toBeGreaterThan(0)

  // The six tools every agent has are shown as that, not as boxes to untick.
  const builtIn = panel.getByRole('region', { name: 'Built-in tools' })
  await expect(builtIn.locator('.tool-chip')).toHaveText(ALWAYS_ON)
  await expect(builtIn.getByRole('checkbox', { name: 'WebFetch' })).toBeChecked()
  await expect(builtIn.getByRole('checkbox', { name: 'Read' })).toHaveCount(0)

  // A server every agent is given is listed although alpha has no endpoint for it.
  await expect(panel.getByRole('region', { name: 'MCP server fleet-memory' }).getByRole('row', { name: /memory_search/ })).toBeVisible()
  await page.screenshot({ path: testInfo.outputPath('tools-desktop.png'), fullPage: true })

  await panel.getByRole('checkbox', { name: 'mcp__example__alpha_list' }).check()
  await panel.getByRole('checkbox', { name: 'mcp__fleet-memory__memory_search' }).check()
  await builtIn.getByRole('checkbox', { name: 'WebFetch' }).uncheck()
  await expect(example.getByText('2 of 2 granted')).toBeVisible()
  await dialog.getByRole('button', { name: 'Save', exact: true }).click()
  await expect(dialog.locator('.config-modal-footer .config-feedback-success')).toHaveText('Saved')

  // The saved list is the old one with exactly those changes: nothing typed, nothing lost.
  expect(sentTools(fleet)).toEqual([
    'Read', 'mcp__example__zeta_lookup', 'mcp__guarded__orders_get', 'mcp__removed__thing',
    'mcp__example__alpha_list', 'mcp__fleet-memory__memory_search',
  ])
  // A save asks the servers again: the saved endpoints may have changed.
  await expect.poll(asked).toBeGreaterThan(askedBeforeSave)
})

test('tools: a server that cannot be listed says why, keeps what is granted, and takes a name', async ({ page }) => {
  const fleet = await open(page, 'agents', withServers)
  const panel = await openTools(page)
  const dialog = page.locator('.config-modal-sectioned')

  const guarded = panel.getByRole('region', { name: 'MCP server guarded' })
  await expect(guarded.getByRole('status')).toContainText('Its tools cannot be listed from here.')
  await expect(guarded.getByRole('status')).toContainText('EXAMPLE_KEY, a GitHub App secret')
  // What the agent is granted there is still shown. It is not called missing: nobody asked the server.
  const granted = guarded.getByRole('row', { name: /orders_get/ })
  await expect(granted.getByRole('checkbox')).toBeChecked()
  await expect(granted).not.toContainText('not listed')

  await guarded.getByLabel('Tool name to grant on guarded').fill('quotes_get')
  await guarded.getByRole('button', { name: 'Add', exact: true }).click()
  await expect(panel.getByRole('checkbox', { name: 'mcp__guarded__quotes_get' })).toBeChecked()

  // A granted tool of a server the agent no longer has is kept apart, not dropped.
  const other = panel.getByRole('region', { name: 'Granted tools of no server' })
  await expect(other.getByRole('checkbox', { name: 'mcp__removed__thing' })).toBeChecked()
  await other.getByRole('checkbox', { name: 'mcp__removed__thing' }).uncheck()

  await dialog.getByRole('button', { name: 'Save', exact: true }).click()
  await expect(dialog.locator('.config-modal-footer .config-feedback-success')).toHaveText('Saved')
  expect(sentTools(fleet)).toEqual(['Read', 'WebFetch', 'mcp__example__zeta_lookup', 'mcp__guarded__orders_get', 'mcp__guarded__quotes_get'])
})

test('tools: the filter narrows every list, All and None act on what is shown, and the text field is the same list', async ({ page }) => {
  await open(page, 'agents', withServers)
  const panel = await openTools(page)

  await panel.getByLabel('Filter tools').fill('lookup')
  const example = panel.getByRole('region', { name: 'MCP server example' })
  await expect(example.getByRole('table').getByRole('row')).toHaveCount(2)
  await expect(panel.getByRole('region', { name: 'MCP server fleet-memory' })).toContainText('No tool here matches the filter.')
  await panel.getByLabel('Filter tools').fill('')

  await example.getByRole('button', { name: 'All', exact: true }).click()
  await expect(example.getByText('2 of 2 granted')).toBeVisible()
  await example.getByRole('button', { name: 'None', exact: true }).click()
  await expect(example.getByText('0 of 2 granted')).toBeVisible()

  // A granted tool a server answered without is marked as that, and stays.
  await panel.getByRole('button', { name: 'Edit as text' }).click()
  await panel.getByLabel('Tools', { exact: true }).fill('Read, WebFetch, mcp__example__gone, mcp__guarded__orders_get, mcp__removed__thing')
  await panel.getByRole('button', { name: 'Pick from lists' }).click()
  await expect(example.getByRole('row', { name: /gone/ })).toContainText('not listed by its server')
  await example.getByRole('checkbox', { name: 'mcp__example__gone' }).uncheck()

  // The same list as text, for pasting: what was unticked is gone from it, the rest is as it was.
  await panel.getByRole('button', { name: 'Edit as text' }).click()
  const field = panel.getByLabel('Tools', { exact: true })
  await expect(field).toHaveValue('Read, WebFetch, mcp__guarded__orders_get, mcp__removed__thing')
  await expect(panel.getByRole('table')).toHaveCount(0)
  await field.fill('Read, mcp__example__alpha_list')
  await panel.getByRole('button', { name: 'Pick from lists' }).click()
  await expect(panel.getByRole('checkbox', { name: 'mcp__example__alpha_list' })).toBeChecked()
  await expect(panel.getByRole('checkbox', { name: 'mcp__example__zeta_lookup' })).not.toBeChecked()
})

test('tools: a server not saved yet is not asked, and an older orchestrator leaves the page usable', async ({ page }) => {
  // No `mcpTools` entry: the route answers 404, as an orchestrator from before it does.
  const fleet = await open(page, 'agents', f => withMappings(f, []))
  const panel = await openTools(page)
  const dialog = page.locator('.config-modal-sectioned')

  await expect(panel.getByText('This orchestrator does not list a server’s tools yet.')).toBeVisible()
  await panel.getByRole('button', { name: '+ add server' }).click()
  await panel.getByLabel('MCP endpoint name').last().fill('fresh')
  const fresh = panel.getByRole('region', { name: 'MCP server fresh' })
  await expect(fresh.getByRole('status')).toContainText('Save to list this server’s tools.')
  // A new server is http unless chosen otherwise, and its transport is a choice, not free text.
  await expect(fresh.getByLabel('Transport of fresh')).toHaveValue('http')
  await expect(fresh.getByLabel('Transport of fresh').locator('option')).toHaveText(['http', 'sse'])

  await fresh.getByLabel('Tool name to grant on fresh').fill('do_thing')
  await fresh.getByLabel('Tool name to grant on fresh').press('Enter')
  await panel.getByLabel('Built-in tool name to grant').fill('WebSearch')
  await panel.getByRole('region', { name: 'Built-in tools' }).getByRole('button', { name: 'Add', exact: true }).click()
  await fresh.getByLabel('URL of fresh').fill('https://fresh.example.test/mcp')
  await dialog.getByRole('button', { name: 'Save', exact: true }).click()
  await expect(dialog.locator('.config-modal-footer .config-feedback-success')).toHaveText('Saved')
  expect(sentTools(fleet)).toEqual(['Read', 'Bash', 'mcp__fresh__do_thing', 'WebSearch'])
})

for (const colorScheme of ['light', 'dark'] as const) {
  test.describe(`tool lists on a 360px phone, ${colorScheme}`, () => {
    test.use({ viewport: { width: 360, height: 800 }, colorScheme })

    test('fit without sideways scroll, with each description under its tool', async ({ page }, testInfo) => {
      const fleet = new FakeFleet()
      withServers(fleet)
      await fleet.install(page)
      await page.goto('/#agents')
      await expect(agentRow(page, 'alpha')).toBeVisible()
      const panel = await openTools(page, true)

      const row = panel.getByRole('row', { name: /alpha_list/ })
      await expect(row).toContainText('Lists every thing the account holds.')
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth + 1)).toBe(true)
      for (const control of [panel.getByLabel('Filter tools'), panel.getByRole('checkbox', { name: 'mcp__example__alpha_list' }),
        panel.getByLabel('URL of example'), panel.getByLabel('Transport of guarded'), panel.getByRole('button', { name: 'Remove guarded' })]) {
        const box = (await control.boundingBox())!
        expect(box.x).toBeGreaterThanOrEqual(0)
        expect(box.x + box.width).toBeLessThanOrEqual(360)
      }
      await page.screenshot({ path: testInfo.outputPath(`tools-360-${colorScheme}.png`), fullPage: true })
    })
  })
}

// ── Runs that belong together ───────────────────────────────────────────────────────────────────

test('workflows: a driver, the run it started and that run\u2019s review are shown as a tree', async ({ page }, testInfo) => {
  const fleet = await open(page, 'workflows', f => {
    const base = f.workflows[1]
    f.workflows = [
      // Newest first, as the orchestrator sends them: the review, then its owners.
      { ...base, workflowId: 'review-9', runId: 'run-review-9', workflowType: 'ConsensusReviewWorkflow', phase: null,
        parentWorkflowId: 'wf-build-2', parentRunId: 'run-wf-build-2' },
      { ...base, workflowId: 'driver-7', runId: 'run-driver-7', workflowType: 'DriverWorkflow', phase: 'driving-epic' },
      { ...base, waiterWorkflowId: 'driver-7' },
      { ...base, workflowId: 'solo-3', runId: 'run-solo-3', workflowType: 'SoloWorkflow' },
      // Its owner waits in "Needs your attention", which is another list: said in words.
      { ...base, workflowId: 'helper-4', runId: 'run-helper-4', workflowType: 'HelperWorkflow', parentWorkflowId: 'wf-review-1', parentRunId: 'run-wf-review-1' },
      f.workflows[0],
    ] as typeof f.workflows
  })
  const rows = page.locator('.wf-table').first().locator('.wf-row')
  await expect(rows.locator('.wf-type')).toHaveText(['DriverWorkflow', 'BuildWorkflow', 'ConsensusReviewWorkflow', 'SoloWorkflow', 'HelperWorkflow'])
  await expect(rows.nth(0)).toHaveAttribute('data-depth', '0')
  await expect(rows.nth(1)).toHaveAttribute('data-depth', '1')
  await expect(rows.nth(2)).toHaveAttribute('data-depth', '2')
  await expect(rows.nth(3)).toHaveAttribute('data-depth', '0')
  await expect(rows.nth(1).getByRole('img', { name: 'started by the run above' })).toBeVisible()
  await expect(rows.nth(2).getByRole('img', { name: 'child of the run above' })).toBeVisible()
  // Each step in really is further right.
  const left = async (i: number) => (await rows.nth(i).locator('.wf-type').boundingBox())!.x
  expect(await left(1)).toBeGreaterThan(await left(0))
  expect(await left(2)).toBeGreaterThan(await left(1))
  expect(await left(3)).toBe(await left(0))

  await expect(rows.nth(4)).toHaveAttribute('data-depth', '0')
  await expect(rows.nth(4).locator('.wf-owner')).toHaveText('child of ReviewWorkflow')
  await page.screenshot({ path: testInfo.outputPath('workflow-tree.png'), fullPage: true })

  // A run that ends leaves its children where they are, now saying whose they were.
  fleet.pushWorkflows((fleet.workflows as Array<{ workflowId: string }>).filter(w => w.workflowId !== 'driver-7'))
  await expect(rows.locator('.wf-type')).toHaveText(['BuildWorkflow', 'ConsensusReviewWorkflow', 'SoloWorkflow', 'HelperWorkflow'])
  await expect(rows.nth(0)).toHaveAttribute('data-depth', '0')
  await expect(rows.nth(0).locator('.wf-owner')).toHaveText('started by driver-7')
  await expect(rows.nth(1)).toHaveAttribute('data-depth', '1')
})

test('agents: the page\u2019s own list of running workflows is the same tree', async ({ page }, testInfo) => {
  // The Agents page lists running workflows too, in code of its own. It was left flat once.
  const fleet = await open(page, 'agents', f => {
    const base = f.workflows[1]
    f.workflows = [
      { ...base, workflowId: 'review-9', runId: 'run-review-9', workflowType: 'ConsensusReviewWorkflow', phase: null,
        parentWorkflowId: 'wf-build-2', parentRunId: 'run-wf-build-2' },
      { ...base, workflowId: 'driver-7', runId: 'run-driver-7', workflowType: 'DriverWorkflow', phase: 'driving-epic' },
      { ...base, waiterWorkflowId: 'driver-7' },
      // Waiting for a decision: this page keeps it in the same list, first, with its buttons.
      f.workflows[0],
      { ...base, workflowId: 'helper-4', runId: 'run-helper-4', workflowType: 'HelperWorkflow', parentWorkflowId: 'wf-review-1', parentRunId: 'run-wf-review-1' },
      { ...base, workflowId: 'orphan-5', runId: 'run-orphan-5', workflowType: 'OrphanWorkflow', waiterWorkflowId: 'driver-gone' },
    ] as typeof f.workflows
  })
  const rows = page.locator('.wf-table').first().locator('.wf-row')
  await expect(rows.locator('.wf-type')).toHaveText([
    'ReviewWorkflow', 'HelperWorkflow', 'DriverWorkflow', 'BuildWorkflow', 'ConsensusReviewWorkflow', 'OrphanWorkflow',
  ])
  const depths = await rows.evaluateAll(els => els.map(el => el.getAttribute('data-depth')))
  expect(depths).toEqual(['0', '1', '0', '1', '2', '0'])
  await expect(rows.nth(1).getByRole('img', { name: 'child of the run above' })).toBeVisible()
  await expect(rows.nth(3).getByRole('img', { name: 'started by the run above' })).toBeVisible()
  // The run that waits for a decision keeps its buttons.
  await expect(rows.nth(0).getByRole('button', { name: 'Approve' })).toBeVisible()
  // An owner that is over is named by its id.
  await expect(rows.nth(5).locator('.wf-owner')).toHaveText('started by driver-gone')
  await page.screenshot({ path: testInfo.outputPath('agents-workflow-tree.png'), fullPage: true })

  fleet.pushWorkflows((fleet.workflows as Array<{ workflowId: string }>).filter(w => w.workflowId !== 'driver-7'))
  await expect(rows.locator('.wf-type')).toHaveText(['ReviewWorkflow', 'HelperWorkflow', 'BuildWorkflow', 'ConsensusReviewWorkflow', 'OrphanWorkflow'])
  await expect(rows.nth(2).locator('.wf-owner')).toHaveText('started by driver-7')
})

test('agents: a run waiting for a decision under a run that is not still goes first', async ({ page }) => {
  // It nests under its owner, so the owner's whole tree moves up with it.
  await open(page, 'agents', f => {
    const [waiting, base] = f.workflows
    f.workflows = [
      { ...base, workflowId: 'other-3', runId: 'run-other-3', workflowType: 'OtherWorkflow' },
      { ...base, workflowId: 'driver-7', runId: 'run-driver-7', workflowType: 'DriverWorkflow', phase: 'driving-epic' },
      { ...waiting, waiterWorkflowId: 'driver-7' },
    ] as typeof f.workflows
  })
  const rows = page.locator('.wf-table').first().locator('.wf-row')
  await expect(rows.locator('.wf-type')).toHaveText(['DriverWorkflow', 'ReviewWorkflow', 'OtherWorkflow'])
  const depths = await rows.evaluateAll(els => els.map(el => el.getAttribute('data-depth')))
  expect(depths).toEqual(['0', '1', '0'])
  await expect(rows.nth(1).getByRole('button', { name: 'Approve' })).toBeVisible()
})

test.describe('workflow tree on a 360px phone', () => {
  test.use({ viewport: { width: 360, height: 800 } })

  test('nests without sideways scroll', async ({ page }, testInfo) => {
    const fleet = new FakeFleet()
    const base = fleet.workflows[1]
    fleet.workflows = [
      { ...base, workflowId: 'review-9', runId: 'run-review-9', workflowType: 'ConsensusReviewWorkflow', parentWorkflowId: 'wf-build-2', parentRunId: 'run-wf-build-2' },
      { ...base, workflowId: 'driver-7', runId: 'run-driver-7', workflowType: 'DriverWorkflow', phase: 'driving-epic' },
      { ...base, workflowType: 'UwePrImplementationWorkflow', waiterWorkflowId: 'driver-7' },
    ] as typeof fleet.workflows
    await fleet.install(page)
    await page.goto('/#workflows')
    const rows = page.locator('.wf-table').first().locator('.wf-row')
    await expect(rows.first().locator('.wf-type')).toHaveText('DriverWorkflow')
    await expect(rows.nth(2)).toHaveAttribute('data-depth', '2')
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth + 1)).toBe(true)
    const box = (await rows.nth(2).locator('.wf-type').boundingBox())!
    expect(box.x + box.width).toBeLessThanOrEqual(360)
    await page.screenshot({ path: testInfo.outputPath('workflow-tree-360.png'), fullPage: true })
  })
})

// ── Memory search ───────────────────────────────────────────────────────────────────────────────

type MemoryAnswer = { status?: number; json: unknown; delayMs?: number }

const MEMORY_ID = '5e1f9a3c-3c1f-4b7e-9d52-0a1b2c3d4e5f'
const MEMORY_TWIN = '5e1f9a3c-9e0d-4c3b-8a7f-6e5d4c3b2a19'

const memoryItem = (id: string, title: string, project: string, type: string, tags: string[]) =>
  ({ id, title, project, type, tags, updated_at: '2026-01-05T10:00:00Z' })

const MEMORY_LIST = [
  memoryItem(MEMORY_ID, 'How a deploy reaches the host', 'atlas', 'reference', ['deploy', 'ops']),
  memoryItem(MEMORY_TWIN, 'Rollback checklist', 'atlas', 'decision', ['deploy']),
  memoryItem('1b9d6bcd-bbfd-4b2d-9b5d-ab8dfbbd4bed', 'Заметки о выкладке', 'borealis', 'learning', ['заметки', 'ops']),
  memoryItem('9c858901-8a57-4791-81fe-4c455b099bc9', 'Why reviews need two readers', 'borealis', 'decision', ['review']),
  memoryItem('6ec0bd7f-11c0-43da-975e-2a8ad9ebae0b', 'Staging hosts and what runs on each', 'atlas', 'reference', ['ops']),
]

/** A search hit for a listed memory, as the memory service answers since it says how a hit matched. */
const memoryHit = (id: string, match: string | undefined, snippet: string, highlights?: unknown, score: number | null = null) => {
  const { updated_at, ...item } = MEMORY_LIST.find(m => m.id === id)!
  return match === undefined
    ? { ...item, snippet, updated_at }
    : { ...item, snippet, highlights: highlights ?? [], match, score, updated_at }
}

/** Opens #memory with `/api/memory/search` answered by `respond`, called with each request's query and its number. */
async function openMemory(page: Page, respond: (query: URLSearchParams, n: number) => MemoryAnswer) {
  const fleet = new FakeFleet()
  await fleet.install(page)
  const searches: URLSearchParams[] = []
  await page.route(url => url.pathname.startsWith('/api/memory'), async route => {
    const url = new URL(route.request().url())
    if (url.pathname === '/api/memory') { await route.fulfill({ json: MEMORY_LIST }); return }
    if (url.pathname === '/api/memory/ids') { await route.fulfill({ json: MEMORY_LIST.map(m => m.id) }); return }
    if (url.pathname === '/api/memory/stats/reads') { await route.fulfill({ json: { since: '2026-01-01T00:00:00Z', entries: [] } }); return }
    if (url.pathname === '/api/memory/search') {
      searches.push(url.searchParams)
      const answer = respond(url.searchParams, searches.length)
      if (answer.delayMs) await new Promise(r => setTimeout(r, answer.delayMs))
      await route.fulfill({ status: answer.status ?? 200, json: answer.json }).catch(() => { /* the page moved on */ })
      return
    }
    const item = MEMORY_LIST.find(m => m.id === decodeURIComponent(url.pathname.slice('/api/memory/'.length)))
    if (!item) { await route.fulfill({ status: 404, json: { error: 'Memory not found' } }); return }
    await route.fulfill({ json: { ...item, agent: 'agent1', source: 'conversation', created_at: item.updated_at, content: `Body of ${item.title}` } })
  })
  await page.goto('/#memory')
  await expect(memorySearchBox(page)).toBeVisible()
  await expect(page.locator('.memory-tree-project-btn').first()).toBeVisible()
  return searches
}

const memorySearchBox = (page: Page) => page.getByRole('searchbox', { name: 'Search memories' })
const memoryGroup = (page: Page, name: string) => page.getByRole('region', { name: new RegExp(`^${name}`) })
const memoryResult = (page: Page, title: string) =>
  page.locator('.memory-result-item', { has: page.locator('.memory-result-title', { hasText: new RegExp(`^${title}$`) }) })
/** What a search sent, name by name, in the order it was sent. */
const sent = (query: URLSearchParams) => [...query.entries()].map(([k, v]) => `${k}=${v}`)

const BOTH_GROUPS = [
  memoryHit(MEMORY_ID, 'title', 'A merge builds the images and the pipeline recreates the services one at a time.'),
  memoryHit(MEMORY_TWIN, 'tag', 'Before a rollback, check which image the host is running.'),
  memoryHit('1b9d6bcd-bbfd-4b2d-9b5d-ab8dfbbd4bed', 'keyword', '…перед тем как deploy дойдёт до сервера, проверь выкладку на стенде…', [[15, 6], [49, 8]]),
  memoryHit('6ec0bd7f-11c0-43da-975e-2a8ad9ebae0b', 'meaning', 'Two staging hosts; the second one runs the nightly jobs.', [], 0.71),
  memoryHit('9c858901-8a57-4791-81fe-4c455b099bc9', 'meaning', 'One reader misses what the author also missed. <img src=x onerror="window.__marked=1">', [[400, 9]], 0.44),
]

test('memory references link prose and inline code, preview lazily, and reuse one modal', async ({ page }) => {
  const target = MEMORY_LIST[2]
  const short = target.id.slice(0, 8)
  const source = MEMORY_LIST[0]
  const ambiguous = `[[${source.id.slice(0, 8)}]]`
  const unknownUuid = `${short}-0000-0000-0000-000000000000`
  const reads: string[] = []
  const referenceReads = () => reads.filter(id => id !== source.id)
  const wideCells = Array.from({ length: 24 }, (_, index) => `Column ${index + 1}`)
  const contents: Record<string, string> = {
    [source.id]: [
      `Prose **[[${short}]]**, inline \`${short}\`, unknown deadbeef and ${unknownUuid}.`,
      `Existing [**${short}**](https://example.test/reference), ambiguous ${ambiguous}.`,
      '', '```', short, '```',
      '', `| ${short} | Code |`, '| --- | --- |', `| Reference | \`${short}\` |`,
      '', `| ${wideCells.join(' | ')} |`, `| ${wideCells.map(() => '---').join(' | ')} |`,
    ].join('\n'),
    [target.id]: `---\ninternal: hidden\n---\n# Opening line\n**Second line** <img src="https://example.test/pixel">\n\nSee ${MEMORY_TWIN}.`,
  }
  await openMemory(page, () => ({ json: [memoryHit(source.id, 'title', 'Synthetic result')] }))
  await page.route(url => MEMORY_LIST.some(m => url.pathname === `/api/memory/${m.id}`), async route => {
    const id = new URL(route.request().url()).pathname.split('/').at(-1)!
    const item = MEMORY_LIST.find(m => m.id === id)!
    reads.push(id)
    await route.fulfill({ json: { ...item, content: contents[id] ?? 'Another memory.' } })
  })
  await memorySearchBox(page).fill('deploy')
  await memoryResult(page, source.title).click()
  const body = page.locator('.memory-cv-content')
  const prose = body.getByRole('button', { name: `[[${short}]]`, exact: true })
  const inline = body.locator('p code').getByRole('button', { name: short, exact: true })
  await expect(prose).toBeVisible()
  await expect(inline).toBeVisible()
  await expect(body.getByRole('link', { name: short, exact: true })).toHaveAttribute('href', 'https://example.test/reference')
  await expect(body.locator('pre code')).toHaveText(short)
  await expect(body.locator('th').getByRole('button', { name: short })).toBeVisible()
  await expect(body.locator('td code').getByRole('button', { name: short })).toBeVisible()
  const wideTable = body.locator('.md-table-wrap').filter({ hasText: 'Column 24' })
  expect(await wideTable.evaluate(el => el.scrollWidth > el.clientWidth &&
    el.getBoundingClientRect().right <= window.innerWidth)).toBe(true)
  await expect(body.locator('a button, pre button')).toHaveCount(0)
  await expect(body.getByRole('button', { name: /deadbeef|0000-0000/ })).toHaveCount(0)

  await prose.hover()
  await page.mouse.move(1, 1)
  await page.waitForTimeout(275)
  expect(referenceReads()).toEqual([])

  await prose.hover()
  const tip = page.getByRole('tooltip')
  await expect(tip).toContainText(target.title)
  await expect(tip).toContainText(target.project)
  await expect(tip).toContainText(target.type)
  await expect(tip).toContainText('Opening line')
  await expect(tip).toContainText('Second line')
  await expect(tip).not.toContainText('internal: hidden')
  await expect(tip.locator('img')).toHaveCount(0)
  expect(referenceReads()).toEqual([target.id])

  await page.mouse.move(1, 1)
  await expect(tip).toHaveCount(0)
  await inline.focus()
  await expect(tip).toBeVisible()
  expect(referenceReads()).toEqual([target.id])
  await page.keyboard.press('Escape')
  await expect(tip).toHaveCount(0)

  await inline.click()
  const dialog = page.getByRole('dialog', { name: 'Memory', exact: true })
  await expect(dialog.locator('.memory-cv-title')).toHaveText(target.title)
  await dialog.getByRole('button', { name: MEMORY_TWIN, exact: true }).click()
  await expect(dialog).toHaveCount(1)
  await expect(dialog.locator('.memory-cv-title')).toHaveText(MEMORY_LIST[1].title)
  await dialog.getByRole('button', { name: 'Close' }).click()
  await expect(dialog).toHaveCount(0)
  await expect(inline).toBeFocused()

  await body.getByRole('button', { name: ambiguous, exact: true }).click()
  const picker = page.getByRole('dialog', { name: 'Choose a memory' })
  await picker.getByRole('button', { name: MEMORY_TWIN, exact: true }).click()
  await expect(dialog.locator('.memory-cv-title')).toHaveText(MEMORY_LIST[1].title)

  await dialog.getByRole('button', { name: 'Edit', exact: true }).click()
  const draft = `Unsaved text with ${ambiguous} and ${target.id}.`
  await dialog.locator('textarea').fill(draft)
  await dialog.locator('.memory-cv-tags-input').fill('unsaved, tags')
  const preview = dialog.getByRole('button', { name: 'Preview', exact: true })
  await preview.click()
  await dialog.getByRole('button', { name: ambiguous, exact: true }).click()
  await picker.getByRole('button', { name: 'Cancel', exact: true }).click()
  await expect(preview).toHaveAttribute('aria-pressed', 'true')
  await expect(dialog.locator('.memory-cv-tags-input')).toHaveValue('unsaved, tags')

  await preview.focus()
  const hoverOnly = dialog.getByRole('button', { name: target.id, exact: true })
  await hoverOnly.hover()
  await expect(tip).toBeVisible()
  await expect(preview).toBeFocused()
  await page.keyboard.press('Escape')
  await expect(tip).toHaveCount(0)
  await expect(dialog).toBeVisible()
  await dialog.getByRole('button', { name: 'Edit', exact: true }).click()
  await expect(dialog.locator('textarea')).toHaveValue(draft)
  await expect(dialog.locator('.memory-cv-tags-input')).toHaveValue('unsaved, tags')
})

test('memory search: what matched the words comes first, what is only related comes apart, and each hit says how it matched', async ({ page }, testInfo) => {
  const searches = await openMemory(page, () => ({ json: BOTH_GROUPS }))
  await memorySearchBox(page).fill('deploy')

  const matches = memoryGroup(page, 'Matches')
  const related = memoryGroup(page, 'Related by meaning')
  await expect(matches.locator('.memory-result-title')).toHaveText(['How a deploy reaches the host', 'Rollback checklist', 'Заметки о выкладке'])
  await expect(matches.locator('.memory-result-match')).toHaveText(['Title', 'Tag', 'Keyword'])
  await expect(related.locator('.memory-result-title')).toHaveText(['Staging hosts and what runs on each', 'Why reviews need two readers'])
  await expect(related.locator('.memory-result-match')).toHaveText(['Meaning', 'Meaning'])
  await expect(matches.getByRole('heading')).toHaveText('Matches3')
  await expect(related.getByRole('heading')).toHaveText('Related by meaning2')
  // The matches are above the related ones on the page, not only in the markup.
  const lastMatch = (await matches.locator('.memory-result-item').last().boundingBox())!
  const firstRelated = (await related.locator('.memory-result-item').first().boundingBox())!
  expect(lastMatch.y + lastMatch.height).toBeLessThanOrEqual(firstRelated.y)
  await expect(page.locator('.memory-results-notice')).toHaveCount(0)

  // The matched words are marked where the service said, and the snippet is otherwise untouched.
  const keyword = memoryResult(page, 'Заметки о выкладке')
  await expect(keyword.locator('.memory-result-snippet mark')).toHaveText(['deploy', 'выкладку'])
  await expect(keyword.locator('.memory-result-snippet')).toHaveText('…перед тем как deploy дойдёт до сервера, проверь выкладку на стенде…')
  // A tag hit names the tag; a hit with no highlights has no mark.
  await expect(memoryResult(page, 'Rollback checklist').locator('.memory-result-detail')).toHaveText('#deploy')
  await expect(memoryResult(page, 'How a deploy reaches the host').locator('mark')).toHaveCount(0)
  // A range outside the snippet marks nothing, and a snippet is text, whatever it holds.
  const hostile = memoryResult(page, 'Why reviews need two readers')
  await expect(hostile.locator('mark')).toHaveCount(0)
  await expect(hostile.locator('.memory-result-snippet')).toContainText('<img src=x onerror="window.__marked=1">')
  await expect(hostile.locator('img')).toHaveCount(0)
  expect(await page.evaluate(() => (window as unknown as { __marked?: number }).__marked)).toBeUndefined()

  expect(sent(searches.at(-1)!)).toEqual(['q=deploy'])
  await page.screenshot({ path: testInfo.outputPath('memory-search-groups.png') })
})

test('memory search: when nothing matched the words the page says so, and when nothing is related either it says nothing was found', async ({ page }) => {
  await openMemory(page, query => ({
    json: query.get('q') === 'nightly' ? BOTH_GROUPS.filter(h => h.match === 'meaning') : [],
  }))

  await memorySearchBox(page).fill('nightly')
  await expect(page.locator('.memory-results-notice')).toHaveText(
    'Nothing matched the words “nightly”. The memories below are related by meaning only.')
  await expect(memoryGroup(page, 'Matches')).toHaveCount(0)
  await expect(memoryGroup(page, 'Related by meaning').locator('.memory-result-item')).toHaveCount(2)

  await memorySearchBox(page).fill('zzzz')
  await expect(page.getByText('Nothing found for “zzzz”.')).toBeVisible()
  await expect(page.locator('.memory-result-item')).toHaveCount(0)
  await expect(page.locator('.memory-results-notice')).toHaveCount(0)
  await expect(page.getByRole('heading', { name: /Related by meaning|Matches/ })).toHaveCount(0)
})

test('memory search: project, type and tag are filled from the loaded list, each is sent as its parameter, and clearing sends none', async ({ page }) => {
  const searches = await openMemory(page, () => ({ json: BOTH_GROUPS }))
  const filters = page.getByRole('group', { name: 'Filters' })
  const options = (label: string) => filters.getByLabel(label).locator('option').allTextContents()
  expect(await options('Project')).toEqual(['All projects', 'atlas', 'borealis'])
  expect(await options('Type')).toEqual(['All types', 'decision', 'learning', 'reference'])
  expect(await options('Tag')).toEqual(['All tags', 'deploy', 'ops', 'review', 'заметки'])

  // With nothing typed a filter asks nothing and narrows the tree.
  await filters.getByLabel('Tag').selectOption('review')
  await expect(page.locator('.memory-tree-project-name')).toHaveText(['borealis'])
  await expect(page.locator('.memory-tree-project-btn .memory-tree-count')).toHaveText('1')
  await filters.getByLabel('Project').selectOption('atlas')
  await expect(page.getByText('No memories match these filters.')).toBeVisible()
  await filters.getByRole('button', { name: 'Clear filters' }).click()
  await expect(page.locator('.memory-tree-project-name')).toHaveText(['atlas', 'borealis'])
  await expect(filters.getByRole('button', { name: 'Clear filters' })).toHaveCount(0)
  expect(searches).toHaveLength(0)

  await memorySearchBox(page).fill('deploy')
  await expect.poll(() => searches.length).toBe(1)
  expect(sent(searches[0])).toEqual(['q=deploy'])

  await filters.getByLabel('Project').selectOption('atlas')
  await expect.poll(() => searches.length).toBe(2)
  expect(sent(searches[1])).toEqual(['q=deploy', 'project=atlas'])

  await filters.getByLabel('Type').selectOption('decision')
  await expect.poll(() => searches.length).toBe(3)
  expect(sent(searches[2])).toEqual(['q=deploy', 'project=atlas', 'type=decision'])

  await filters.getByLabel('Project').selectOption('')
  await filters.getByLabel('Type').selectOption('')
  await filters.getByLabel('Tag').selectOption('заметки')
  await expect.poll(() => sent(searches.at(-1)!)).toEqual(['q=deploy', 'tag=заметки'])

  await filters.getByRole('button', { name: 'Clear filters' }).click()
  await expect.poll(() => sent(searches.at(-1)!)).toEqual(['q=deploy'])
  await expect(filters.getByLabel('Tag')).toHaveValue('')
})

test('memory search: a filtered search that finds nothing says the filters were part of it', async ({ page }) => {
  await openMemory(page, () => ({ json: [] }))
  await page.getByRole('group', { name: 'Filters' }).getByLabel('Type').selectOption('learning')
  await memorySearchBox(page).fill('deploy')
  await expect(page.getByText('Nothing found for “deploy” with these filters.')).toBeVisible()
})

test('memory search: a memory id comes first, and Enter opens the one memory it names', async ({ page }) => {
  const searches = await openMemory(page, query => ({
    json: query.get('q') === '5e1f9a3c'
      // Two memories start with these eight characters.
      ? [memoryHit(MEMORY_ID, 'id', 'A merge builds the images.'), memoryHit(MEMORY_TWIN, 'id', 'Before a rollback.')]
      : [memoryHit(MEMORY_ID, 'id', 'A merge builds the images.'),
        memoryHit('6ec0bd7f-11c0-43da-975e-2a8ad9ebae0b', 'meaning', 'Two staging hosts.', [], 0.3)],
  }))

  await memorySearchBox(page).fill('5e1f9a3c-3c1f')
  const first = page.locator('.memory-result-item').first()
  await expect(first.locator('.memory-result-title')).toHaveText('How a deploy reaches the host')
  await expect(first.locator('.memory-result-match')).toHaveText('ID')
  await expect(first.locator('.memory-result-detail')).toHaveText('5e1f9a3c')
  await expect(page.locator('.memory-cv-title')).toHaveCount(0)

  await memorySearchBox(page).press('Enter')
  await expect(page.locator('.memory-cv-title')).toHaveText('How a deploy reaches the host')
  await expect(first).toHaveClass(/memory-selected/)
  // The results stay; Enter did not ask again.
  expect(searches).toHaveLength(1)

  // An id that names two memories opens neither: both are listed to choose from.
  await memorySearchBox(page).fill('5e1f9a3c')
  await expect(page.locator('.memory-result-match')).toHaveText(['ID', 'ID'])
  await memorySearchBox(page).press('Enter')
  await page.waitForTimeout(300)
  await expect(page.locator('.memory-cv-title')).toHaveText('How a deploy reaches the host')
  await expect(page.locator('.memory-result-item.memory-selected')).toHaveCount(1)
})

test('memory search: Enter pressed before the answer is in opens the id hit when it arrives, and only for what is typed now', async ({ page }) => {
  const searches = await openMemory(page, query => query.get('q') === '5e1f9a3c-3c1f'
    ? { json: [memoryHit(MEMORY_ID, 'id', 'A merge builds the images.')], delayMs: 100 }
    : { json: [memoryHit(MEMORY_TWIN, 'keyword', 'Before a rollback.')] })

  // Pasted and entered at once: no wait for the pause after typing.
  await memorySearchBox(page).fill('5e1f9a3c-3c1f')
  await memorySearchBox(page).press('Enter')
  await expect(page.locator('.memory-cv-title')).toHaveText('How a deploy reaches the host')
  expect(searches).toHaveLength(1)

  // Entered, then changed before the answer: the id hit of the abandoned query opens nothing.
  await page.reload()
  await expect(page.locator('.memory-tree-project-btn').first()).toBeVisible()
  await memorySearchBox(page).fill('5e1f9a3c-3c1f')
  await memorySearchBox(page).press('Enter')
  await memorySearchBox(page).fill('rollback')
  await expect(page.locator('.memory-result-title')).toHaveText(['Rollback checklist'])
  await page.waitForTimeout(800)
  await expect(page.locator('.memory-cv-title')).toHaveCount(0)
  await expect(page.locator('.memory-result-title')).toHaveText(['Rollback checklist'])
})

test('memory search: an older answer never replaces a newer one', async ({ page }) => {
  await openMemory(page, query => query.get('q') === 'slow'
    ? { json: [memoryHit(MEMORY_ID, 'keyword', 'The slow answer.')], delayMs: 1100 }
    : { json: [memoryHit(MEMORY_TWIN, 'keyword', 'The fast answer.')] })

  await memorySearchBox(page).fill('slow')
  await page.waitForTimeout(450)   // past the pause after typing: the slow request is out
  await memorySearchBox(page).fill('fast')
  await expect(page.locator('.memory-result-title')).toHaveText(['Rollback checklist'])
  await page.waitForTimeout(1300)
  await expect(page.locator('.memory-result-title')).toHaveText(['Rollback checklist'])
  await expect(page.getByText('Searching…')).toHaveCount(0)
})

test('memory search: an older memory service, which does not say how a hit matched, gets one plain list', async ({ page }) => {
  await openMemory(page, () => ({
    json: [
      memoryHit('6ec0bd7f-11c0-43da-975e-2a8ad9ebae0b', undefined, 'Two staging hosts; the second one runs the nightly jobs.'),
      memoryHit(MEMORY_ID, undefined, 'A merge builds the images and the pipeline recreates the services.'),
    ],
  }))
  await memorySearchBox(page).fill('deploy')

  await expect(page.locator('.memory-result-title')).toHaveText(['Staging hosts and what runs on each', 'How a deploy reaches the host'])
  await expect(page.locator('.memory-result-snippet').first()).toHaveText('Two staging hosts; the second one runs the nightly jobs.')
  await expect(page.locator('.memory-result-meta').first()).toHaveText('atlas · reference')
  // Nothing is claimed that the answer did not say.
  await expect(page.locator('.memory-result-match')).toHaveCount(0)
  await expect(page.locator('.memory-result-item mark')).toHaveCount(0)
  await expect(page.locator('.memory-results-heading')).toHaveCount(0)
  await expect(page.locator('.memory-results-notice')).toHaveCount(0)
  // Enter has no id hit to open.
  await memorySearchBox(page).press('Enter')
  await page.waitForTimeout(300)
  await expect(page.locator('.memory-cv-title')).toHaveCount(0)
  await page.locator('.memory-result-item').first().click()
  await expect(page.locator('.memory-cv-title')).toHaveText('Staging hosts and what runs on each')
})

test('memory search: a search the memory service refuses shows its words, and Retry asks again', async ({ page }) => {
  const searches = await openMemory(page, (_, n) => n === 1
    ? { status: 400, json: { error: 'Invalid \'limit\': expected a number from 1 to 50' } }
    : { json: BOTH_GROUPS })
  await memorySearchBox(page).fill('deploy')
  await expect(page.locator('.memory-tree-error')).toContainText('Search failed: Invalid \'limit\': expected a number from 1 to 50')
  await expect(page.locator('.memory-result-item')).toHaveCount(0)
  await page.locator('.memory-tree-error').getByRole('button', { name: 'Retry' }).click()
  await expect(memoryGroup(page, 'Matches').locator('.memory-result-item')).toHaveCount(3)
  expect(sent(searches[1])).toEqual(['q=deploy'])
})

test.describe('memory search on a 360px phone', () => {
  test.use({ viewport: { width: 360, height: 800 } })

  test('filters, labels and marked snippets fit the screen, and a hit opens over the list', async ({ page }, testInfo) => {
    await openMemory(page, () => ({ json: BOTH_GROUPS }))
    const filters = page.getByRole('group', { name: 'Filters' })
    await filters.getByLabel('Project').selectOption('borealis')
    await filters.getByLabel('Tag').selectOption('заметки')
    await memorySearchBox(page).fill('deploy')
    await expect(memoryGroup(page, 'Related by meaning').locator('.memory-result-item')).toHaveCount(2)

    expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth + 1)).toBe(true)
    for (const part of [filters, page.locator('.memory-result-match').first(), page.locator('.memory-result-snippet mark').last()]) {
      const box = (await part.boundingBox())!
      expect(box.x).toBeGreaterThanOrEqual(0)
      expect(box.x + box.width).toBeLessThanOrEqual(360)
    }
    await page.screenshot({ path: testInfo.outputPath('memory-search-360.png'), fullPage: true })

    await memoryResult(page, 'Rollback checklist').click()
    await expect(page.locator('.memory-cv-title')).toHaveText('Rollback checklist')
    await expect(memorySearchBox(page)).toBeHidden()
    await page.getByRole('button', { name: 'All memories' }).click()
    await expect(memorySearchBox(page)).toHaveValue('deploy')
    await expect(filters.getByLabel('Tag')).toHaveValue('заметки')
  })
})

// #726, #728: rate-limit snapshots agents reported. The Agents cards show what is left of each window
// with a ring, and a limited or near-limit provider; Credentials shows the same rows, the status and
// the snapshot's age; no snapshot shows nothing.
test('provider quota: remaining rings and states on the Agents cards and on Credentials', async ({ page }) => {
  const fleet = new FakeFleet()
  const ok = { connected: true, expired: false, expiresAt: '2030-01-01T00:00:00Z' }
  fleet.refuse['GET /api/setup/status'] = { status: 200, json: {
    telegram: { configured: true }, gitHub: { configured: true },
    providers: { claude: ok, codex: ok, gemini: ok },
  } }
  fleet.refuse['GET /api/setup/providers/refresh'] = { status: 200, json: [] }
  const now = Date.now()
  const iso = (offsetMs: number) => new Date(now + offsetMs).toISOString()
  fleet.refuse['GET /api/setup/providers/quota'] = { status: 200, json: [
    { provider: 'claude', status: 'warning', plan: null, observedAt: iso(-5 * 60_000), windows: [
      { kind: 'five_hour', usedPercent: 91, resetsAt: iso(2 * 3600_000 + 10 * 60_000) },
      { kind: 'seven_day', usedPercent: 40, resetsAt: null },
    ] },
    { provider: 'codex', status: 'limited', plan: 'plus', observedAt: iso(-60_000), windows: [
      { kind: 'primary', usedPercent: 100, resetsAt: null },
    ] },
  ] }
  await fleet.install(page)
  await page.goto('/#agents')

  const cards = page.getByRole('region', { name: 'AI providers' })
  const claudeCard = cards.getByRole('article', { name: 'Claude: Near rate limit' })
  await expect(claudeCard).toContainText('as of 5m ago')
  await expect(claudeCard.getByRole('img', { name: '5-hour remaining: 9%' })).toHaveClass(/quota-ring--danger/)
  await expect(claudeCard).toContainText(/5-hour remaining\s*Refreshes in 2h (9|10)m\s*9%/)
  await expect(claudeCard.getByRole('img', { name: 'Weekly remaining: 60%' })).toHaveClass(/quota-ring--warn/)
  await expect(cards.getByRole('article', { name: 'Codex: Rate limited' })
    .getByRole('img', { name: 'Primary remaining: 0%' })).toBeVisible()
  await expect(cards.getByRole('article', { name: 'Gemini: Healthy' })).toContainText('No quota data yet')

  await claudeCard.getByRole('link', { name: 'Claude' }).click()
  await expect(page).toHaveURL(/#credentials$/)
  const claude = page.locator('.cred-card', { hasText: 'Claude (Anthropic)' })
  await expect(claude).toContainText('Rate limits: Near rate limit')
  await expect(claude).toContainText(/as of 5m ago/)
  await expect(claude.getByRole('img', { name: '5-hour remaining: 9%' })).toBeVisible()
  await expect(claude).toContainText('Weekly remaining')
  const codex = page.locator('.cred-card', { hasText: 'Codex (OpenAI)' })
  await expect(codex).toContainText('Rate limits (plus): Rate limited')
  await expect(codex.getByRole('img', { name: 'Primary remaining: 0%' })).toBeVisible()
  // No snapshot yet: the card says nothing about rate limits.
  await expect(page.locator('.cred-card', { hasText: 'Gemini' })).not.toContainText('Rate limits')
})

// #700: provider token health stays current in an open dashboard. A scheduled refresh failure
// raises the Agents warning and shows on Credentials, and a successful sync clears both, all
// without a reload.
test('provider health: a scheduled failure appears and a successful sync clears it without a reload', async ({ page }) => {
  const fleet = new FakeFleet()
  const none = { connected: false, expired: false, expiresAt: null }
  fleet.refuse['GET /api/setup/status'] = { status: 200, json: {
    telegram: { configured: true }, gitHub: { configured: true },
    providers: { claude: { connected: true, expired: false, expiresAt: '2030-01-01T00:00:00Z' }, codex: none, gemini: none },
  } }
  fleet.refuse['GET /api/setup/providers/refresh'] = { status: 200, json: [] }
  fleet.refuse['POST /api/workflows/start'] = { status: 200, json: { workflowId: 'AuthTokenRefreshWorkflow-1', workflowNamespace: 'fleet' } }
  await fleet.install(page)
  await page.clock.install()
  await page.goto('/#agents')
  await expect(page.locator('.sidenav-item-label', { hasText: 'Agents' })).toBeVisible()
  const warning = page.locator('.provider-health-banner')
  await expect(warning).toHaveCount(0)
  const cards = page.getByRole('region', { name: 'AI providers' })
  await expect(cards.getByRole('article')).toHaveCount(3)
  await expect(cards.getByRole('article', { name: 'Claude: Healthy' })).toBeVisible()
  await expect(cards.getByRole('article', { name: 'Codex: Not connected' })).toBeVisible()
  await expect(cards.getByRole('article', { name: 'Gemini: Not connected' })).toBeVisible()

  // The 30-minute schedule's refresh fails while the page stays open.
  fleet.refuse['GET /api/setup/providers/refresh'] = { status: 200, json: [
    { provider: 'claude', failed: true, error: 'invalid_grant', at: '2026-01-02T03:04:05Z', workflowId: 'wf-1' },
  ] }
  await page.clock.fastForward(61_000)
  await expect(warning).toContainText('Claude (Anthropic): the token refresh failed')

  const claudeCard = cards.getByRole('article', { name: 'Claude: Needs attention' })
  await expect(claudeCard.getByRole('link', { name: 'Claude' })).toHaveAttribute('href', '#credentials')
  await claudeCard.getByRole('link', { name: 'Claude' }).click()
  const card = page.locator('.cred-card', { hasText: 'Claude (Anthropic)' })
  await expect(card.locator('.cred-status-badge')).toHaveText('Refresh failed')
  await expect(card).toContainText('Sign-in expired or was revoked')

  // A fresh login synced: the refresh now succeeds.
  fleet.refuse['GET /api/setup/providers/refresh'] = { status: 200, json: [
    { provider: 'claude', failed: false, error: null, at: '2026-01-02T03:10:00Z', workflowId: 'wf-2' },
  ] }
  await card.getByRole('button', { name: 'Check & sync' }).click()
  await expect(card).toContainText('Check started')
  expect(fleet.calls.filter(c => c.path === '/api/workflows/start').map(c => c.body)).toEqual([{
    workflowType: 'AuthTokenRefreshWorkflow', namespace: 'fleet', taskQueue: 'fleet',
    input: { Providers: ['claude'], ForceRefresh: true },
  }])
  await page.clock.fastForward(6_000)
  await expect(card.locator('.cred-status-badge')).toHaveText('Connected')
  await expect(card.getByText('Last verified:')).toBeVisible()

  await page.locator('.sidenav-item-label', { hasText: 'Agents' }).click()
  await expect(page.locator('.sidenav-item-label', { hasText: 'Agents' })).toBeVisible()
  await expect(warning).toHaveCount(0)
})

test('Comms journal separates primary stats from warnings and preserves disabled and unavailable states', async ({ page }) => {
  const key = 'GET /api/comms/journal/status'
  const base = {
    status: 'available', schemaVersion: 7, observers: [{ observer: 'observer-a', messages: 27293 }],
    rejectedSinceStart: {}, gc: { failedSinceStart: 0 }, ingest: { p95Ms: 33.6 },
    media: {
      state: 'enabled', bytesStored: 443 * 1024 ** 2,
      deletedSinceStart: { orphans: 0 }, sweepFailures: 0, upload: { samples: 4, p95Ms: 80.2 },
    },
  }
  const fleet = await open(page, 'agents', f => { f.refuse[key] = { status: 200, json: base } })
  const journal = page.getByRole('region', { name: 'Comms journal' })
  const refresh = journal.getByRole('button', { name: 'Refresh comms journal' })
  const metrics = journal.locator('.journal-panel-metrics')
  const diagnostics = journal.locator('.journal-panel-diagnostics')
  await expect(journal.getByText('Healthy', { exact: true })).toBeVisible()
  await expect(metrics).toContainText('Messages27,293')
  await expect(metrics).toContainText('Media stored443.0 MiB')
  await expect(metrics.getByText('443.0 MiB')).toHaveAttribute('title', '464,519,168 bytes')
  await expect(metrics).toContainText('Observers1')
  await expect(metrics).toContainText('Ingest p9534 ms')
  await expect(metrics).toContainText('upload p95 80 ms')
  await expect(diagnostics).toContainText('schema 7')
  await expect(diagnostics.locator('.journal-panel-warn')).toHaveCount(0)
  await page.setViewportSize({ width: 360, height: 800 })
  await expect.poll(() => metrics.evaluate(grid => getComputedStyle(grid).gridTemplateColumns.split(' ').length)).toBe(2)

  fleet.refuse[key] = { status: 200, json: { ...base, media: { ...base.media, sweepFailures: 1 } } }
  await refresh.click()
  await expect(journal.getByText('Attention', { exact: true })).toBeVisible()
  await expect(diagnostics.locator('.journal-panel-warn')).toHaveText(['sweep failures 1'])

  fleet.refuse[key] = { status: 200, json: {
    ...base, media: null, rejectedSinceStart: { invalid: 1234 }, gc: { failedSinceStart: 2 }, ingest: { p95Ms: null },
  } }
  await refresh.click()
  await expect(diagnostics.locator('.journal-panel-warn')).toHaveText(['1,234 rejected', 'gc failures 2'])
  await expect(metrics).toContainText('Media storedOff')
  await expect(metrics).toContainText('Ingest p95n/a')

  fleet.refuse[key] = { status: 200, json: { status: 'disabled' } }
  await refresh.click()
  await expect(journal.getByText('Disabled', { exact: true })).toBeVisible()
  await expect(metrics).toHaveCount(0)
  await expect(journal).toContainText('Comms journal not enabled')

  fleet.refuse[key] = { status: 503, json: {} }
  await refresh.click()
  await expect(journal.getByText('Unavailable', { exact: true })).toBeVisible()
  await expect(metrics).toHaveCount(0)
  await expect(journal).toContainText('unavailable: Http503')
})

test('credentials: named logins sit beside the default, delete names who still uses one, add login validates the name (#817)', async ({ page }) => {
  const fleet = new FakeFleet()
  await fleet.install(page)
  const login = { connected: true, expired: false, expiresAt: '2030-01-01T00:00:00Z' }
  await page.route('**/api/setup/status', route => route.fulfill({
    json: {
      telegram: { configured: true }, gitHub: { configured: true },
      providers: {
        claude: login, codex: login, gemini: { connected: false, expired: false, expiresAt: null },
        profiles: [{ provider: 'codex', profile: 'work', ...login }],
      },
    },
  }))
  const deletes: string[] = []
  await page.route('**/api/setup/providers/codex/profiles/work', async route => {
    deletes.push(route.request().method())
    await route.fulfill({ status: 409, json: { error: 'credential_profile_in_use', agents: ['agent1'] } })
  })
  let started: unknown = null
  await page.route(url => url.pathname.startsWith('/api/setup/providers/relogin'), async route => {
    const request = route.request()
    if (request.method() === 'POST') {
      started = request.postDataJSON()
      await route.fulfill({ json: { id: 'attempt-profile', stage: 'starting' } })
    } else if (request.method() === 'DELETE') await route.fulfill({ status: 204 })
    else await route.fulfill({ json: { id: 'attempt-profile', stage: 'failed' } })
  })
  await page.goto('/#credentials')

  const work = page.locator('.cred-card[data-profile="codex/work"]')
  await expect(work.locator('.cred-card-name')).toHaveText('Codex (OpenAI) · work')
  await expect(work.locator('.cred-status-badge')).toHaveText('Connected')
  await work.getByRole('button', { name: 'Delete' }).click()
  await work.getByRole('button', { name: 'Confirm delete' }).click()
  await expect(work.getByRole('status')).toHaveText('Still used by agent1. Move them to another login first.')
  expect(deletes).toEqual(['DELETE'])

  const add = page.locator('.cred-add-login')
  const button = add.getByRole('button', { name: 'Add login' })
  await expect(button).toBeDisabled()
  await add.getByLabel('Profile name').fill('default')
  await expect(add.getByRole('status')).toContainText('reserved')
  await expect(button).toBeDisabled()
  await add.getByLabel('Provider').selectOption('gemini')
  await add.getByLabel('Profile name').fill('team-a')
  await button.click()
  await expect(page.getByRole('dialog', { name: /Add login to .* · team-a/ })).toBeVisible()
  expect(started).toEqual({ provider: 'gemini', profile: 'team-a' })
})

test('agents: the config dialog offers the provider named logins and saves the chosen one (#817)', async ({ page }) => {
  const fleet = await open(page, 'agents')
  const login = { connected: true, expired: false, expiresAt: null }
  await page.route('**/api/setup/status', route => route.fulfill({
    json: {
      telegram: { configured: true }, gitHub: { configured: true },
      providers: {
        claude: login, codex: login, gemini: login,
        profiles: [
          { provider: 'claude', profile: 'work', ...login },
          { provider: 'codex', profile: 'team-a', ...login },
        ],
      },
    },
  }))
  const alpha = agentRow(page, 'alpha')
  await overflow(alpha).click()
  await alpha.locator('.agent-row-overflow').getByRole('button', { name: 'edit config' }).click()
  const dialog = page.locator('.config-modal-sectioned')
  await dialog.getByRole('tab', { name: /Model/ }).click()
  const choice = dialog.getByLabel('Login')
  await expect(choice.locator('option')).toHaveText(['Default', 'work'])
  await choice.selectOption('work')
  await dialog.getByRole('button', { name: 'Save', exact: true }).click()
  await expect(dialog.locator('.config-feedback-success')).toHaveText('Saved')
  expect(fleet.writes('PUT', '/api/agents/alpha/config')[0].body).toMatchObject({ credentialProfile: 'work' })
})

for (const outcome of ['broadcast', 'publicationFailed'] as const) {
  test(`provider re-login reports ${outcome} without asserting agent receipts`, async ({ page }) => {
    let stage = 'paste'
    let codeSubmitted = false
    const endpoint = '/api/setup/providers/relogin'
    const fleet = new FakeFleet()
    await fleet.install(page)
    await page.route(url => url.pathname.startsWith(endpoint), async route => {
      const request = route.request()
      const path = new URL(request.url()).pathname
      if (request.method() === 'POST') {
        expect(request.headers()['x-fleet-request']).toBe('1')
        if (path === endpoint) {
          expect(request.postDataJSON()).toEqual({ provider: 'claude' })
          await route.fulfill({ json: { id: 'attempt-test', stage: 'starting' } })
        } else {
          expect(request.postDataJSON()).toEqual({ code: 'synthetic-code' })
          codeSubmitted = true
          stage = 'saved'
          await route.fulfill({ status: 204 })
        }
      } else if (request.method() === 'DELETE') {
        await route.fulfill({ status: 204 })
      } else {
        await route.fulfill({ json: { id: 'attempt-test', stage, ...(stage === 'paste' ? { url: 'https://claude.com/oauth/authorize' } : {}) } })
      }
    })
    await page.goto('/#credentials')
    const card = page.locator('.cred-card', { hasText: 'Claude (Anthropic)' })
    await card.getByRole('button', { name: 'Re-login' }).click()
    const dialog = page.getByRole('dialog', { name: /Re-login to Claude/ })
    await expect(dialog.getByRole('link', { name: 'Open provider sign-in' })).toHaveAttribute('rel', 'noopener noreferrer')
    await dialog.getByLabel('Authorization code').fill('synthetic-code')
    await dialog.getByRole('button', { name: 'Submit code' }).click()
    await expect(dialog.getByRole('status')).toContainText('Credentials saved. Broadcasting update…')
    expect(codeSubmitted).toBe(true)
    await expect(dialog.getByLabel('Authorization code')).toHaveCount(0)

    stage = outcome
    if (outcome === 'publicationFailed') {
      await expect(dialog.getByRole('status')).toContainText('update was not broadcast')
      await expect(dialog.getByRole('button', { name: 'Check & sync' })).toBeVisible()
    } else {
      await expect(dialog.getByRole('status')).toContainText('Update broadcast')
      await expect(dialog).not.toContainText('agents synced')
    }
    await dialog.getByRole('button', { name: 'Close' }).click()
    await expect(dialog).toHaveCount(0)
    expect(await page.evaluate(() =>
      JSON.stringify(localStorage).includes('synthetic-code') || JSON.stringify(sessionStorage).includes('synthetic-code')
    )).toBe(false)
  })
}

test('containers: scoped controls, confirmation, live log search and mobile layout', async ({ page }) => {
  const fleet = new FakeFleet()
  await fleet.install(page)
  const id = 'a'.repeat(64)
  const row = { id, name: 'fleet-memory', image: 'example/memory:1.2.3', group: 'Core', state: 'running', health: 'healthy',
    startedAt: new Date(Date.now() - 7200000).toISOString(), restartCount: 2, cpuPercent: 18.2, memoryBytes: 268435456, actions: ['restart', 'stop'] }
  const rows = [
    { ...row, id: 'b'.repeat(64), name: 'fleet-dashboard', image: 'example/dashboard:1.2.3', actions: [], cpuPercent: null },
    row,
    { ...row, id: 'c'.repeat(64), name: 'rabbitmq', image: 'rabbitmq:4', group: 'Infrastructure', health: 'unhealthy' },
    { ...row, id: 'd'.repeat(64), name: 'fleet-agent1', image: 'example/agent:1.2.3', group: 'Agents', state: 'exited', actions: ['start'], startedAt: null, cpuPercent: null, memoryBytes: null },
  ]
  await page.route('**/api/containers', route => route.fulfill({ json: rows }))
  const writes: string[] = []
  await page.route('**/api/containers/*/*', route => {
    const request = route.request()
    writes.push(request.method() + ' ' + new URL(request.url()).pathname + ' ' + request.headers()['x-fleet-request'])
    return route.fulfill({ status: 204 })
  })
  await page.routeWebSocket(`**/ws/containers/${id}/logs`, ws => { fleet.logSocket = ws })
  await page.goto('/#containers')
  await expect(page.getByText('1 unhealthy · 1 stopped')).toBeVisible()
  await expect(page.getByText('36.4%')).toBeVisible()
  await page.screenshot({ path: test.info().outputPath('containers-desktop.png') })
  await expect(page.getByText('768 MiB')).toBeVisible()
  await expect(page.getByRole('button', { name: 'Stop fleet-dashboard' })).toHaveCount(0)
  await expect(page.getByRole('button', { name: 'Start fleet-agent1' })).toBeVisible()
  await page.getByLabel('Container state').selectOption('unhealthy')
  await expect(page.locator('.ct-row')).toHaveCount(1)
  await page.getByLabel('Container state').selectOption('')
  await page.getByLabel('Search containers').fill('memory')
  await page.getByRole('button', { name: 'Restart fleet-memory' }).click()
  await page.getByRole('button', { name: 'Cancel', exact: true }).click()
  expect(writes).toEqual([])
  await page.getByRole('button', { name: 'Restart fleet-memory' }).click()
  await page.getByRole('dialog').getByRole('button', { name: 'Restart' }).click()
  await expect(page.getByText('Restart requested for fleet-memory.')).toBeVisible()
  expect(writes).toEqual([`POST /api/containers/${id}/restart 1`])
  await page.getByLabel('Search containers').clear()
  await page.setViewportSize({ width: 375, height: 812 })
  await expect(page.locator('.ct-row')).toHaveCount(4)
  await page.screenshot({ path: test.info().outputPath('containers-mobile.png') })
  expect(await page.locator('.ct-page').evaluate(el => el.scrollWidth <= el.clientWidth)).toBe(true)
  await page.getByRole('button', { name: 'Logs for fleet-memory' }).click()
  await expect.poll(() => fleet.logSocket).toBeTruthy()
  fleet.logSocket!.send('info: ready')
  await expect(page.locator('.log-line')).toHaveCount(1)
  await page.getByRole('button', { name: 'Pause', exact: true }).click()
  fleet.logSocket!.send('warn: retry')
  await page.getByLabel('Search logs').fill('retry')
  await expect(page.locator('.log-line')).toHaveCount(0)
  await page.getByRole('button', { name: 'Resume', exact: true }).click()
  await expect(page.locator('.log-line')).toHaveText('warn: retry')
  await page.locator('.log-fullscreen-overlay').getByTitle('Close', { exact: true }).click()
  await expect(page.locator('.log-fullscreen-overlay')).toHaveCount(0)
})

const projectCatalog = {
  projects: [
    { name: 'fleet', description: 'Tools for a shared project', agents: ['agent1'], repositories: ['shop'], currentVersion: 2, isActive: true },
    { name: 'travel', description: 'Plan our next trip', agents: ['agent1'], repositories: [], currentVersion: 1, isActive: true },
  ],
  agents: ['agent1', 'agent2'],
  repositories: [{ name: 'shop', fullName: 'example/shop', isActive: true, gitHubAppId: 123456, gitHubRepositoryId: 81, gitHubInstallationId: 42 }],
}
const apps = [{
  name: 'Example app', appId: 123456, slug: 'example',
  installations: [{ id: 42, account: 'example', accountType: 'Organization', suspended: false, repositories: [
    { id: 81, fullName: 'example/shop', defaultBranch: 'main', private: true, archived: false },
    { id: 82, fullName: 'example/help', defaultBranch: 'main', private: false, archived: false },
  ] }],
}]

test('projects: members, repositories and versioned context work from the project page', async ({ page }) => {
  const fleet = new FakeFleet()
  await fleet.install(page)
  const updates: unknown[] = []
  await page.route('**/api/projects', route => {
    if (route.request().method() === 'GET') return route.fulfill({ json: projectCatalog })
    updates.push(route.request().postDataJSON())
    return route.fulfill({ status: 204 })
  })
  await page.goto('/#projects')
  await page.getByText('Tools for a shared project').click()
  await expect(page.getByText('About this project')).toBeVisible()
  await page.screenshot({ path: test.info().outputPath('project.png') })
  await page.getByRole('button', { name: 'Agents · 1' }).click()
  await page.getByRole('button', { name: 'Assign', exact: true }).click()
  await expect.poll(() => updates).toContainEqual({ name: 'fleet', action: 'assign', value: 'agent2' })
  await page.getByRole('button', { name: 'Repositories · 1' }).click()
  await page.getByRole('button', { name: 'Unlink', exact: true }).click()
  await expect.poll(() => updates).toContainEqual({ name: 'fleet', action: 'unlink', value: 'shop' })
  await page.getByRole('button', { name: 'Context', exact: true }).click()
  await expect(page.locator('textarea.instr-editor')).toHaveValue('fleet context v2')
  await page.locator('.hub-tabs').getByRole('button', { name: 'Memory', exact: true }).click()
  await expect(page.locator('.hub-tabs')).not.toContainText('Workflow')
})

test('integrations: a direct action link waits for confirmation, then notifies the agent', async ({ page }) => {
  const fleet = new FakeFleet()
  await fleet.install(page)
  await page.route('**/api/integrations/github', route => route.fulfill({ json: apps }))
  const decisions: unknown[] = []
  await page.route('**/api/integrations/requests/request1', route => {
    if (route.request().method() === 'POST') decisions.push(route.request().postDataJSON())
    return route.fulfill({ json: { action: 'access', project: 'fleet', appId: 123456, repository: 'example/shop',
      status: decisions.length ? 'completed' : 'pending', expiresAt: '2030-01-01T00:00:00Z' } })
  })
  await page.goto('/#integrations/request1')
  await expect(page.getByText('example/shop · Project fleet')).toBeVisible()
  await expect(page.getByRole('button', { name: 'Use for agents' })).toHaveCount(0)
  expect(decisions).toEqual([])
  await expect(page.getByText('Manage repository access on GitHub')).toHaveAttribute('href', 'https://github.com/organizations/example/settings/installations/42')
  await page.screenshot({ path: test.info().outputPath('integrations.png') })
  await page.getByRole('button', { name: 'Verify and notify agent' }).click()
  await expect(page.getByText('Request completed.')).toBeVisible()
  expect(decisions).toEqual([{ appId: 123456, cancel: false }])
})

test('repositories: choose a verified repository for a project on mobile', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 })
  const fleet = new FakeFleet()
  await fleet.install(page)
  await page.route('**/api/projects', route => route.fulfill({ json: projectCatalog }))
  await page.route('**/api/integrations/github', route => route.fulfill({ json: apps }))
  const writes: unknown[] = []
  await page.route('**/api/integrations/github/import', route => {
    writes.push(route.request().postDataJSON())
    return route.fulfill({ json: { fullName: 'example/help' } })
  })
  await page.goto('/#repositories/travel')
  await page.getByLabel('Search GitHub repositories').fill('help')
  await expect(page.getByText('Agents in travel · agent1')).toBeVisible()
  await page.getByRole('button', { name: 'Import', exact: true }).click()
  await expect(page.getByText('example/help registered in travel.')).toBeVisible()
  expect(writes).toEqual([{ appId: 123456, installationId: 42, repositoryId: 82, project: 'travel' }])
  await page.screenshot({ path: test.info().outputPath('repositories.png') })
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(390)
})

test('first-run: prepare a GitHub App or reuse an existing one without losing the wizard', async ({ page }) => {
  await openFirstRun(page, true)
  await page.route('**/api/integrations/github', route => route.fulfill({ json: [] }))
  await page.route('**/api/integrations/github/manifest', route => route.fulfill({ json: {
    state: 'test', url: 'https://github.com/settings/apps/new?state=test', manifest: { public: false },
  } }))
  await page.goto('/')
  await page.getByRole('button', { name: 'Continue' }).click()
  await page.locator('.wizard-integration-card', { hasText: 'GitHub App' }).getByRole('button', { name: 'Connect' }).click()
  const dialog = page.getByRole('dialog', { name: 'Connect GitHub App' })
  await dialog.getByText('Prepare GitHub App').click()
  await expect(dialog.locator('form')).toHaveAttribute('method', 'post')
  await page.screenshot({ path: test.info().outputPath('first-run.png') })
  await expect(dialog.locator('form')).toHaveAttribute('action', 'https://github.com/settings/apps/new?state=test')
  await dialog.getByRole('button', { name: 'Use existing app' }).click()
  await expect(dialog.getByLabel('App ID')).toBeVisible()
  await dialog.getByRole('button', { name: 'Cancel', exact: true }).click()
  await expect(dialog.getByLabel('App ID')).toHaveCount(0)
  await dialog.getByRole('button', { name: 'Add connection' }).click()
  await expect(dialog.getByText('Prepare GitHub App')).toBeVisible()
  await dialog.getByText('Done').click()
  await expect(page.getByRole('button', { name: 'Skip for now' })).toBeVisible()
})

test('integrations: callback clears the temporary query before sending credentials to Phleet', async ({ page }) => {
  let request: unknown
  await page.route('**/api/integrations/github/complete', route => {
    request = route.request().postDataJSON()
    return route.fulfill({ json: { slug: 'example' } })
  })
  await page.goto('/github-return.html?state=example&code=sample')
  await expect(page.getByRole('link')).toHaveAttribute('href', 'https://github.com/apps/example/installations/new')
  expect(new URL(page.url()).search).toBe('')
  expect(request).toEqual({ code: 'sample', state: 'example' })
})

test('repositories: a reused GitHub name is a conflict even on the same installation', async ({ page }) => {
  const fleet = new FakeFleet()
  await fleet.install(page)
  const different = structuredClone(projectCatalog)
  different.repositories[0].gitHubRepositoryId = 999
  await page.route('**/api/projects', route => route.fulfill({ json: different }))
  await page.route('**/api/integrations/github', route => route.fulfill({ json: apps }))
  await page.goto('/#repositories')
  await page.getByRole('button', { name: 'Import from GitHub' }).click()
  const row = page.locator('.hub-row').filter({ hasText: 'example/shop' })
  await expect(row.getByRole('button', { name: 'Name conflict' })).toBeDisabled()
  await expect(row).not.toContainText('Imported')
})

test('consultation credentials reveal a new bearer once and support one-click revoke', async ({ page }) => {
  const fleet = new FakeFleet()
  await fleet.install(page)
  const bearer = `fc_${'a'.repeat(64)}`
  const metadata = {
    id: 'sample-token', label: 'Local work', agentIds: [1], mirrorTelegram: false, telegramChatId: null,
    createdAt: '2026-12-01T10:00:00Z', lastUsedAt: null, revokedAt: null,
  }
  let minted = false
  let revoked = false
  await page.route('**/api/consultation/tokens', async route => {
    if (route.request().method() === 'POST') {
      expect(route.request().postDataJSON()).toEqual({
        label: 'Local work', agentIds: [1], mirrorTelegram: false, telegramChatId: null,
      })
      minted = true
      return route.fulfill({ status: 201, json: { token: bearer, metadata } })
    }
    return route.fulfill({ json: {
      agents: [{ id: 1, name: 'agent-a', isEnabled: true }],
      tokens: minted ? [{ ...metadata, revokedAt: revoked ? '2026-12-01T10:01:00Z' : null }] : [],
    } })
  })
  await page.route('**/api/consultation/tokens/sample-token', async route => {
    expect(route.request().method()).toBe('DELETE')
    revoked = true
    await route.fulfill({ status: 204 })
  })
  await page.goto('/#credentials')
  await page.getByLabel('Label', { exact: true }).fill('Local work')
  await page.getByLabel('Target agents').selectOption({ label: 'agent-a' })
  await expect(page.getByRole('checkbox', { name: 'Mirror to Telegram' })).not.toBeChecked()
  await page.getByRole('button', { name: 'Create token' }).click()
  await expect(page.getByLabel('New consultation token')).toHaveValue(bearer)
  await expect(page.getByLabel('MCP client config')).toHaveValue(/http:\/\/localhost:3300\/mcp/)
  await page.getByRole('button', { name: 'Done', exact: true }).click()
  await expect(page.getByLabel('New consultation token')).toHaveCount(0)
  await page.getByRole('button', { name: 'Revoke Local work' }).click()
  await expect(page.getByText('Revoked', { exact: true })).toBeVisible()
  await page.reload()
  await expect(page.getByText('Revoked', { exact: true })).toBeVisible()
  await expect(page.getByLabel('New consultation token')).toHaveCount(0)
})

test('animated GIF pauses when reduced motion turns on after load, and toggles Play/Pause cleanly', async ({ page }) => {
  // Minimal valid 2-frame looping GIF89a (2x2 red frame -> 2x2 blue frame).
  const animatedGif = Buffer.from([
    0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 0x02, 0x00, 0x02, 0x00, 0x91, 0x00, 0x00,
    0xff, 0x00, 0x00, 0x00, 0x00, 0xff, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    0x21, 0xff, 0x0b, 0x4e, 0x45, 0x54, 0x53, 0x43, 0x41, 0x50, 0x45, 0x32, 0x2e, 0x30, 0x03, 0x01, 0x00, 0x00, 0x00,
    0x21, 0xf9, 0x04, 0x04, 0x05, 0x00, 0x00, 0x00,
    0x2c, 0x00, 0x00, 0x00, 0x00, 0x02, 0x00, 0x02, 0x00, 0x00, 0x02, 0x02, 0x44, 0x01, 0x00,
    0x21, 0xf9, 0x04, 0x04, 0x05, 0x00, 0x00, 0x00,
    0x2c, 0x00, 0x00, 0x00, 0x00, 0x02, 0x00, 0x02, 0x00, 0x00, 0x02, 0x02, 0x4c, 0x01, 0x00,
    0x3b,
  ])

  const { chat } = await openChat(page, 'chat/alpha')
  await page.route('**/v1/attachments/wave/content', route => route.fulfill({
    contentType: 'image/gif',
    headers: { 'Content-Disposition': 'attachment; filename="wave.gif"' },
    body: animatedGif,
  }))
  chat.push('alpha', 'turn.final', 's1', {
    text: 'Here you go',
    completion: 'completed',
    attachments: [{ attachmentId: 'wave', kind: 'image', contentType: 'image/gif', byteSize: animatedGif.length, fileName: 'wave.gif' }],
  })

  const img = page.locator('button.chat-picture--gif[data-attachment-id="wave"] img')
  await expect(img).toHaveAttribute('src', '/v1/attachments/wave/content')
  await expect.poll(() => img.evaluate(el => (el as HTMLImageElement).complete && (el as HTMLImageElement).naturalWidth)).toBe(2)
  await expect(page.getByRole('button', { name: 'Play wave.gif' })).toHaveCount(0)

  // Switch to reduced motion AFTER the GIF has already loaded: must immediately capture a static PNG still.
  await page.emulateMedia({ reducedMotion: 'reduce' })
  const toggle = page.getByRole('button', { name: 'Play wave.gif' })
  await expect(toggle).toHaveAttribute('aria-pressed', 'false')
  await expect(img).toHaveAttribute('src', /^data:image\/png;base64,/)
  await expect(img).toBeVisible()

  // Play resumes the animated GIF URL.
  await toggle.click()
  const pause = page.getByRole('button', { name: 'Pause wave.gif' })
  await expect(pause).toHaveAttribute('aria-pressed', 'true')
  await expect(img).toHaveAttribute('src', '/v1/attachments/wave/content')
  await expect(img).toBeVisible()

  // Pause returns to the frozen PNG still.
  await pause.click()
  await expect(page.getByRole('button', { name: 'Play wave.gif' })).toHaveAttribute('aria-pressed', 'false')
  await expect(img).toHaveAttribute('src', /^data:image\/png;base64,/)
})

test('animated GIF stays hidden while paused under reduced motion when no still can be captured', async ({ page }) => {
  await page.emulateMedia({ reducedMotion: 'reduce' })
  await page.addInitScript(() => {
    HTMLCanvasElement.prototype.getContext = () => null
  })
  const animatedGif = Buffer.from([
    0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 0x02, 0x00, 0x02, 0x00, 0x91, 0x00, 0x00,
    0xff, 0x00, 0x00, 0x00, 0x00, 0xff, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    0x21, 0xf9, 0x04, 0x04, 0x05, 0x00, 0x00, 0x00,
    0x2c, 0x00, 0x00, 0x00, 0x00, 0x02, 0x00, 0x02, 0x00, 0x00, 0x02, 0x02, 0x44, 0x01, 0x00,
    0x3b,
  ])

  const { chat } = await openChat(page, 'chat/alpha')
  await page.route('**/v1/attachments/wave2/content', route => route.fulfill({
    contentType: 'image/gif',
    headers: { 'Content-Disposition': 'attachment; filename="wave2.gif"' },
    body: animatedGif,
  }))
  chat.push('alpha', 'turn.final', 's1', {
    text: '',
    completion: 'completed',
    attachments: [{ attachmentId: 'wave2', kind: 'image', contentType: 'image/gif', byteSize: animatedGif.length, fileName: 'wave2.gif' }],
  })

  const img = page.locator('button.chat-picture--gif[data-attachment-id="wave2"] img')
  const play = page.getByRole('button', { name: 'Play wave2.gif' })
  await expect(play).toHaveAttribute('aria-pressed', 'false')
  await expect(img).toBeHidden()

  // Clicking Play reveals and plays the GIF; Pause hides it again.
  await play.click()
  await expect(img).toBeVisible()
  await page.getByRole('button', { name: 'Pause wave2.gif' }).click()
  await expect(img).toBeHidden()
})

// ── pictures of people and agents (#878) ────────────────────────────────────

const V1 = 'aaaaaaaaaaaa'
const V2 = 'bbbbbbbbbbbb'
const loaded = (img: Locator) => img.evaluate((el: HTMLImageElement) => el.complete && el.naturalWidth > 0)

/** The pictures the orchestrator holds, and what was asked of it: every request, and what a write carried. */
async function fakeAvatars(page: Page, options: { gone?: string } = {}) {
  const asked: string[] = []
  const written: Array<{ method: string; path: string; header?: string; type?: string; body: Buffer | null }> = []
  const refuse: { next: number | null } = { next: null }
  await page.route('**/api/avatars/**', route => {
    const request = route.request()
    const url = new URL(request.url())
    if (request.method() === 'GET') {
      asked.push(url.pathname + url.search)
      return url.pathname === options.gone ? route.fulfill({ status: 404, json: { error: 'avatar_not_found' } })
        : route.fulfill({ contentType: 'image/png', body: PIXEL })
    }
    const headers = request.headers()
    written.push({ method: request.method(), path: url.pathname, header: headers['x-fleet-request'], type: headers['content-type'], body: request.postDataBuffer() })
    if (refuse.next !== null) {
      const status = refuse.next
      refuse.next = null
      return route.fulfill({ status, json: { error: 'refused' } })
    }
    return request.method() === 'DELETE' ? route.fulfill({ status: 204 }) : route.fulfill({ json: { avatarVersion: V2 } })
  })
  return { asked, written, refuse }
}

/** A photo larger than any avatar: 600 by 300, drawn by the browser itself. */
const photo = async (page: Page) => Buffer.from(await page.evaluate(() => {
  const canvas = document.createElement('canvas')
  canvas.width = 600
  canvas.height = 300
  canvas.getContext('2d')!.fillRect(0, 0, 600, 300)
  return canvas.toDataURL('image/png').split(',')[1]
}), 'base64')

const sizeOf = (page: Page, jpeg: Buffer) => page.evaluate(async data => {
  const bitmap = await createImageBitmap(await (await fetch(`data:image/jpeg;base64,${data}`)).blob())
  return [bitmap.width, bitmap.height]
}, jpeg.toString('base64'))

test('pictures: an agent’s is in the list, the header and over its messages; initials where there is none or it is gone', async ({ page }) => {
  const chat = new FakeChat()
  chat.agents = [
    { agentName: 'alpha', displayName: 'Alpha', replySupported: true, avatarVersion: V1 },
    { agentName: 'beta', displayName: 'Beta', replySupported: true },
    { agentName: 'gone', displayName: 'Long Gone', replySupported: true, avatarVersion: V1 },
  ]
  exchange(chat, 'alpha', 's1', 'shipped?', 'It is out.')
  exchange(chat, 'beta', 's2', 'and you?', 'Not yet.')
  await new FakeFleet().install(page)
  const { asked } = await fakeAvatars(page, { gone: '/api/avatars/agents/gone' })
  await chat.install(page)
  await page.goto('/#chat/alpha')
  const src = `/api/avatars/agents/alpha?v=${V1}`
  for (const place of [chatAgent(page, 'Alpha'), page.locator('.chat-thread-header'), page.locator('.chat-row--agent .chat-sender')]) {
    await expect(place.locator('.avatar img')).toHaveAttribute('src', src)
    await expect.poll(() => loaded(place.locator('.avatar img'))).toBe(true)
  }
  await expect(chatAgent(page, 'Alpha').locator('.dot')).toBeVisible()

  // A picture that is gone gives way to the initials, and one that never was is not asked for.
  await expect(chatAgent(page, 'Long Gone').locator('.avatar')).toHaveAttribute('data-initials', 'LG')
  await expect(chatAgent(page, 'Beta').locator('.avatar')).toHaveAttribute('data-initials', 'B')
  await chatAgent(page, 'Beta').click()
  const header = page.locator('.chat-thread-header .avatar')
  await expect(header).toHaveAttribute('data-initials', 'B')
  const color = await header.evaluate(el => getComputedStyle(el).backgroundColor)
  await expect(page.locator('.chat-row--agent .avatar')).toHaveCSS('background-color', color)
  await expect(chatAgent(page, 'Beta').locator('.avatar')).toHaveCSS('background-color', color)
  expect(asked.filter(path => path.includes('/beta'))).toEqual([])
})

test('pictures: in a room they come from the room, and a member sets and removes only their own', async ({ page }) => {
  const fetched: string[] = []
  const chat = await openRoomAsMember(page, c => {
    c.rooms.R1 = { ...release(), participants: [
      { kind: 'user', id: 'owner', avatarVersion: V1 }, { kind: 'user', id: 'u_m1' },
      { kind: 'agent', id: 'alpha', avatarVersion: V2 }, { kind: 'agent', id: 'beta' },
    ] }
  })
  const { asked, written, refuse } = await fakeAvatars(page)
  await page.route('**/v1/conversations/R1/avatars/**', route => {
    const url = new URL(route.request().url())
    fetched.push(url.pathname + url.search)
    return route.fulfill({ contentType: 'image/png', body: PIXEL })
  })
  chat.pushRoom('R1', { id: 'owner', name: 'Owner' }, 'submission.text', 'M1', { text: 'hello all' })
  chat.pushRoom('R1', 'alpha', 'turn.final', 'M1', { text: 'hello', completion: 'completed' })
  chat.pushRoom('R1', 'beta', 'turn.final', 'M1', { text: 'hi', completion: 'completed' })
  const senders = page.locator('.chat-sender')
  await expect(senders).toHaveCount(3)
  await expect(senders.nth(0).locator('img')).toHaveAttribute('src', `/v1/conversations/R1/avatars/user/owner?v=${V1}`)
  await expect(senders.nth(1).locator('img')).toHaveAttribute('src', `/v1/conversations/R1/avatars/agent/alpha?v=${V2}`)
  await expect(senders.nth(2).locator('.avatar')).toHaveAttribute('data-initials', 'B')
  await expect.poll(() => loaded(senders.nth(1).locator('img'))).toBe(true)
  expect([...new Set(fetched)]).toHaveLength(2)
  expect(asked).toEqual([])

  await page.getByRole('button', { name: 'Your picture' }).click()
  const dialog = page.getByRole('dialog', { name: 'Your picture' })
  await expect(dialog.locator('.avatar')).toHaveAttribute('data-initials', 'MO')
  await expect(dialog.getByRole('button', { name: 'Remove picture of Member One' })).toHaveCount(0)
  const file = dialog.locator('input[type=file]')

  // What is not a picture is not sent at all, and a refusal leaves things as they were.
  await file.setInputFiles({ name: 'a.png', mimeType: 'image/png', buffer: Buffer.from('<html></html>') })
  await expect(dialog.getByRole('alert')).toHaveText('This browser cannot read that file as a picture.')
  expect(written).toEqual([])
  const picked = { name: 'photo.png', mimeType: 'image/png', buffer: await photo(page) }
  refuse.next = 422
  await file.setInputFiles(picked)
  await expect(dialog.getByRole('alert')).toHaveText('This picture was not accepted. Pick another one.')
  await expect(dialog.locator('.avatar')).toHaveAttribute('data-initials', 'MO')

  // The same file again: drawn small, sent as a JPEG, and shown at once.
  await file.setInputFiles(picked)
  await expect(dialog.locator('.avatar img')).toHaveAttribute('src', `/api/avatars/users/u_m1?v=${V2}`)
  await expect(dialog.getByRole('alert')).toHaveCount(0)
  await expect(page.locator('.member-header .avatar img')).toHaveAttribute('src', `/api/avatars/users/u_m1?v=${V2}`)
  expect(written.map(w => [w.method, w.path, w.header, w.type])).toEqual(Array(2).fill(['PUT', '/api/avatars/me', '1', 'image/jpeg']))
  expect([...written[1].body!.subarray(0, 3)]).toEqual([0xff, 0xd8, 0xff])
  expect(await sizeOf(page, written[1].body!)).toEqual([256, 128])

  await dialog.getByRole('button', { name: 'Remove picture of Member One' }).click()
  await expect(dialog.locator('.avatar')).toHaveAttribute('data-initials', 'MO')
  expect(written.slice(2).map(w => [w.method, w.path, w.header])).toEqual([['DELETE', '/api/avatars/me', '1']])
  await page.keyboard.press('Escape')
  await expect(dialog).toHaveCount(0)
})

test('pictures: on a phone a member’s long name gives way to their picture and Sign out', async ({ page }) => {
  await openRoomAsMember(page)
  await page.setViewportSize({ width: 360, height: 740 })
  await page.route('**/api/auth/session', route => route.fulfill({ json: {
    authRequired: true, signedIn: true, kind: 'browser', userId: 'u_m1', displayName: 'Member One With A Long Name', role: 'member', allowedAgents: [], deviceId: 'd2',
  } }))
  await page.reload()
  for (const name of ['Your picture', 'Sign out']) await expect(page.getByRole('button', { name })).toBeInViewport({ ratio: 1 })
  await expect(page.locator('.member-header .pill')).toBeInViewport({ ratio: 1 })
})

test('pictures: the owner sets and removes anyone’s on the Users page, and an agent’s on its row', async ({ page }) => {
  const fleet = new FakeFleet()
  await fleet.install(page)
  const { written } = await fakeAvatars(page)
  const user = (userId: string, displayName: string, role: string, over: object = {}) =>
    ({ userId, displayName, role, createdAt: '2026-11-01T00:00:00Z', revokedAt: null, allowedAgents: [], activeDeviceCount: 1, ...over })
  await page.route('**/api/auth/session', route => route.fulfill({ json: {
    authRequired: true, signedIn: true, kind: 'browser', userId: 'owner', displayName: 'Owner', role: 'owner', allowedAgents: null, deviceId: 'd1',
  } }))
  await page.route('**/api/auth/users', route => route.fulfill({ json: { users: [
    user('owner', 'Owner', 'owner'), user('u_m1', 'Member One', 'member', { avatarVersion: V1 }),
    user('u_m2', 'Member Two', 'member', { revokedAt: '2026-11-02T00:00:00Z' }),
  ] } }))
  await page.goto('/#users')
  const picked = { name: 'photo.png', mimeType: 'image/png', buffer: await photo(page) }
  const row = (name: string) => page.locator('.device-row', { hasText: name })

  await expect(row('Member One').locator('.avatar img')).toHaveAttribute('src', `/api/avatars/users/u_m1?v=${V1}`)
  await row('Member One').getByRole('button', { name: 'Remove picture of Member One' }).click()
  await expect(row('Member One').locator('.avatar')).toHaveAttribute('data-initials', 'MO')
  await expect(row('Owner').locator('.avatar')).toHaveAttribute('data-initials', 'O')
  await row('Owner').locator('input[type=file]').setInputFiles(picked)
  await expect(row('Owner').locator('.avatar img')).toHaveAttribute('src', `/api/avatars/users/owner?v=${V2}`)
  await expect(row('Member Two').locator('.avatar-controls')).toHaveCount(0)

  await page.locator('.sidenav-item', { hasText: 'Agents' }).first().click()
  const alpha = agentRow(page, 'alpha')
  await expect(alpha.locator('.agent-row-summary .avatar')).toHaveAttribute('data-initials', 'A')
  await alpha.locator('.agent-row-summary').click()
  await alpha.locator('input[type=file]').setInputFiles(picked)
  await expect.poll(() => written.map(w => `${w.method} ${w.path}`)).toEqual(
    ['DELETE /api/avatars/users/u_m1', 'PUT /api/avatars/users/owner', 'PUT /api/avatars/agents/alpha'])
  // The orchestrator says so over the socket, to every open page.
  fleet.pushAgent('alpha', { avatarVersion: V2 })
  await expect(alpha.locator('.agent-row-summary .avatar img')).toHaveAttribute('src', `/api/avatars/agents/alpha?v=${V2}`)
  await expect(alpha.locator('.agent-row-dot .dot')).toBeVisible()
  await expect(alpha.getByRole('button', { name: 'Remove picture of alpha' })).toBeVisible()
})

test('users: the owner edits their own profile and members’, and is told when a Telegram ID is taken', async ({ page }) => {
  await new FakeFleet().install(page)
  const people: Record<string, unknown>[] = [
    { userId: 'u_m1', displayName: 'Member One', role: 'member', createdAt: '2026-11-01T00:00:00Z', revokedAt: null, allowedAgents: ['alpha'], activeDeviceCount: 1, notes: null, telegramUserId: 4242 },
    { userId: 'owner', displayName: 'Owner', role: 'owner', createdAt: '2026-11-02T00:00:00Z', revokedAt: null, allowedAgents: null, activeDeviceCount: 2, notes: null, telegramUserId: null },
  ]
  const written: { method: string; path: string; body: Record<string, unknown>; header: string | undefined }[] = []
  await page.route('**/api/auth/session', route => route.fulfill({ json: {
    authRequired: true, signedIn: true, kind: 'browser', userId: 'owner', displayName: 'Owner', role: 'owner', allowedAgents: null, deviceId: 'd1',
  } }))
  await page.route('**/api/chat/agents', route => route.fulfill({ json: { available: true, agents: [{ agentName: 'alpha', displayName: 'Alpha' }, { agentName: 'beta', displayName: 'Beta' }] } }))
  await page.route(/\/api\/auth\/users(\/[^/]+)?$/, async route => {
    const request = route.request()
    if (request.method() === 'GET') return route.fulfill({ json: { users: people } })
    const path = new URL(request.url()).pathname
    const body = request.postDataJSON() as Record<string, unknown>
    written.push({ method: request.method(), path, body, header: request.headers()['x-fleet-request'] })
    const target = people.find(p => path.endsWith(`/${String(p.userId)}`))
    if (people.some(p => p !== target && body.telegramUserId !== null && p.telegramUserId === body.telegramUserId))
      return route.fulfill({ status: 409, json: { error: 'telegram_user_already_linked' } })
    if (target) Object.assign(target, body)
    else people.push({ userId: 'u_m2', role: 'member', createdAt: '2026-11-03T00:00:00Z', revokedAt: null, activeDeviceCount: 0, allowedAgents: body.agents, ...body })
    return route.fulfill({ status: target ? 200 : 201, json: {} })
  })
  await page.goto('/#users')
  const rows = page.locator('.device-row')

  // The owner is on top, whoever came first, and can be edited but never revoked.
  await expect(rows.locator('.device-row-name')).toHaveText([/^Owner/, /^Member One/])
  await expect(rows.first().getByRole('button', { name: 'Revoke' })).toHaveCount(0)
  await rows.first().getByRole('button', { name: 'Edit' }).click()
  await expect(page.getByText('Assigned chat agents')).toHaveCount(0)
  await page.getByLabel('Display name').fill('Sample Owner')
  await page.getByLabel(/^Notes for the agents/).fill('Prefers short answers.')
  const telegram = page.getByLabel(/^Telegram user ID/)
  await telegram.fill('@someone')
  await page.getByRole('button', { name: 'Save changes' }).click()
  await expect(page.getByRole('alert')).toContainText('positive whole number')
  expect(written).toHaveLength(0)

  await telegram.fill('4242')
  await page.getByRole('button', { name: 'Save changes' }).click()
  await expect(page.getByRole('alert')).toHaveText('That Telegram user ID is already linked to someone else.')
  await expect(page.getByLabel(/^Notes for the agents/)).toHaveValue('Prefers short answers.')
  await telegram.fill('4343')
  await page.getByRole('button', { name: 'Save changes' }).click()
  await expect(rows.first()).toContainText('Sample Owner')
  await expect(rows.first()).toContainText('Telegram 4343')
  await expect(rows.first()).toContainText('Prefers short answers.')
  expect(written.at(-1)).toEqual({ method: 'PATCH', path: '/api/auth/users/owner', header: '1',
    body: { displayName: 'Sample Owner', notes: 'Prefers short answers.', telegramUserId: 4343 } })

  // Only what changed is sent, so a page left open does not restore an agent or a link removed elsewhere.
  await rows.nth(1).getByRole('button', { name: 'Edit' }).click()
  await page.getByLabel(/^Notes for the agents/).fill('New here.')
  await page.getByRole('button', { name: 'Save changes' }).click()
  await expect(rows.nth(1)).toContainText('New here.')
  expect(written.at(-1)!.body).toEqual({ notes: 'New here.' })
  // A cleared ID is unlinked.
  await rows.nth(1).getByRole('button', { name: 'Edit' }).click()
  await telegram.fill('')
  await page.getByRole('button', { name: 'Save changes' }).click()
  await expect(rows.nth(1)).not.toContainText('Telegram')
  expect(written.at(-1)!.body).toEqual({ telegramUserId: null })

  await page.getByRole('button', { name: 'Add member' }).click()
  await page.getByLabel('Display name').fill('Member Two')
  const long = 'x'.repeat(300)
  await page.getByLabel(/^Notes for the agents/).fill(long)
  await telegram.fill('4242')
  await page.getByRole('button', { name: 'Add member' }).click()
  await expect(rows.nth(2)).toContainText('Member Two')
  expect(written.at(-1)).toEqual({ method: 'POST', path: '/api/auth/users', header: '1',
    body: { displayName: 'Member Two', agents: [], notes: long, telegramUserId: 4242 } })
  // A note with no space in it wraps instead of widening the page.
  await expect(rows.nth(2)).toContainText(long)
  expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBe(0)
})
