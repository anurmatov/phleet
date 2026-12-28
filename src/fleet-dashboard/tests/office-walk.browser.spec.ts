import { test, expect } from '@playwright/test'
import { FakeChat } from './support/fakeChat'
import { activityCard, FakeFleet } from './support/fakeFleet'

test.use({ launchOptions: { args: ['--enable-unsafe-swiftshader'] }, viewport: { width: 960, height: 640 } })

test('office: only Office loads the scene and unavailable WebGL offers links to other views', async ({ page }) => {
  const loaded: string[] = []
  page.on('request', (request) => {
    if (/WalkView\.tsx|walkScene\.ts|\/three\.js/.test(request.url())) loaded.push(request.url())
  })
  await page.addInitScript(() => {
    const original = HTMLCanvasElement.prototype.getContext
    Object.defineProperty(HTMLCanvasElement.prototype, 'getContext', {
      value(this: HTMLCanvasElement, kind: string, ...args: unknown[]) {
        return kind === 'webgl2' ? null : Reflect.apply(original, this, [kind, ...args])
      },
    })
  })
  await new FakeFleet().install(page)
  await page.goto('/#agents')
  await expect(page.locator('.agent-row').first()).toBeVisible()
  expect(loaded).toEqual([])
  await page.goto('/#office')
  await expect(page.getByText(/WebGL is unavailable/)).toBeVisible()
  expect(loaded.length).toBeGreaterThan(0)
  for (const view of ['agents', 'chat', 'activity']) {
    await expect(page.locator('.walk-fallback a[href="#' + view + '"]')).toBeVisible()
  }
  await page.locator('.walk-fallback a[href="#agents"]').click()
  await expect(page.locator('.agent-row').first()).toBeVisible()
})

test.describe('office: WebGL controls', () => {
  test('monitor paints earlier turns on entry and retains the newest four after work ends', async ({ page }) => {
    const fleet = new FakeFleet()
    fleet.agents = fleet.agents.slice(0, 1)
    fleet.workflows = []
    fleet.activity = ['Read', 'Edit', 'Bash', 'Search'].map((lastStep, i) => activityCard(i + 1, { lastStep }))
    await fleet.install(page)
    // Observe text drawn to the single desk texture, not the inspector or the nameplate.
    await page.addInitScript(() => {
      const draw = CanvasRenderingContext2D.prototype.fillText
      CanvasRenderingContext2D.prototype.fillText = function (text, x, y, maxWidth) {
        if (this.canvas.width === 384) {
          const data = document.body.dataset
          if (text.startsWith('phleet / ') || text.startsWith('> ')) data.monitor = text
          if (text.startsWith('› ')) data.monitor += '|' + text
        }
        draw.call(this, text, x, y, maxWidth)
      }
    })
    await page.goto('/#office')
    await expect(page.getByTitle('Live activity')).toBeVisible()
    const screen = page.locator('body')
    const prior = '|› done · Search|› done · Bash|› done · Edit'
    await expect(screen).toHaveAttribute('data-monitor', 'phleet / lounge' + prior + '|› done · Read')
    fleet.pushActivity(5, { status: 'running', lastStep: 'Build', endedAt: null })
    await expect(screen).toHaveAttribute('data-monitor', '> Build' + prior + '|› done · Read')
    fleet.pushActivity(5, { status: 'done' })
    await expect(screen).toHaveAttribute('data-monitor', 'phleet / lounge|› done · Build' + prior)
  })

  test('directory, log search and navigation preserve the desk pose and lighting', async ({ page }) => {
    const fleet = new FakeFleet()
    await fleet.install(page)
    await page.goto('/#office')
    await expect(page.locator('.walk-host canvas')).toBeVisible()
    await page.keyboard.press('Tab')
    await page.getByRole('button', { name: 'beta', exact: true }).click()
    await expect(page.locator('.walk-inspect')).toContainText('Inspect beta')
    // Lock at the viewport center so Chromium's pointer recentering cannot move the aim.
    const viewport = page.viewportSize()!
    await page.mouse.click(viewport.width / 2, viewport.height / 2)
    await expect.poll(() => page.evaluate(() => !!document.pointerLockElement)).toBe(true)
    await page.keyboard.press('g')
    await page.keyboard.press('e')
    await page.getByRole('tab', { name: 'Logs' }).click()
    await expect.poll(() => fleet.logSocket?.url()).toContain('/ws/logs/beta')
    await expect.poll(() => page.evaluate(() => !!document.pointerLockElement)).toBe(false)
    fleet.logSocket!.send('task started')
    await expect(page.locator('.office-drawer .log-body')).toContainText('task started')
    const search = page.getByLabel('Search logs')
    await search.pressSequentially('wasdegf')
    await expect(search).toHaveValue('wasdegf')
    await expect(page.locator('.office-full, .walk-directory')).toHaveCount(0)
    await page.locator('.office-drawer .log-close-btn').click()
    await expect(page.getByRole('tab', { name: 'Activity' })).toHaveAttribute('aria-selected', 'true')
    await page.keyboard.press('Escape')
    const pose = () => page.evaluate(() => JSON.parse(localStorage.getItem('phleet.office.pose.v1')!))
    const saved = await pose()
    expect(saved.night).toBe(true)
    await page.goto('/#agents')
    await expect(page.locator('.walk-stage')).toHaveCount(0)
    await page.goto('/#office')
    await expect(page.locator('.walk-inspect')).toContainText('Inspect beta')
    await page.reload()
    await expect(page.locator('.walk-inspect')).toContainText('Inspect beta')
    await page.keyboard.press('g')
    await expect.poll(pose).toEqual({ ...saved, night: false })
  })

  test('the lobby board follows workflow updates and opens the waiting approval', async ({ page }) => {
    const fleet = new FakeFleet()
    await fleet.install(page)
    await page.addInitScript(() => {
      localStorage.setItem('phleet.office.pose.v1', JSON.stringify({ x: -4, z: 2, yaw: 0, pitch: 0, night: false }))
      const draw = CanvasRenderingContext2D.prototype.fillText
      CanvasRenderingContext2D.prototype.fillText = function (text, x, y, maxWidth) {
        if (text.startsWith('WORKFLOWS ·')) document.body.dataset.board = text
        if (text.startsWith('All quiet')) document.body.dataset.board += text
        draw.call(this, text, x, y, maxWidth)
      }
    })
    await page.goto('/#office')
    await expect(page.locator('.walk-inspect')).toContainText('Open Workflows')
    const original = fleet.workflows
    const header = 'WORKFLOWS · 1 running · 1 waiting'
    await expect(page.locator('body')).toHaveAttribute('data-board', header)
    fleet.pushWorkflows([])
    await expect(page.locator('body')).toHaveAttribute('data-board', /All quiet/)
    fleet.pushWorkflows(original)
    await expect(page.locator('body')).toHaveAttribute('data-board', header)
    await page.keyboard.press('e')
    await expect(page).toHaveURL(/#workflows$/)
    await expect(page.locator('.attention-card.highlight-flash')).toContainText('ReviewWorkflow')
  })

  test('clicking a reclining lounge agent opens its inspector', async ({ page }) => {
    const fleet = new FakeFleet()
    fleet.agents = fleet.agents.slice(0, 1)
    fleet.activity = [activityCard(1, { endedAt: new Date(Date.now() - 4 * 3600_000).toISOString() })]
    await fleet.install(page)
    await page.addInitScript(() => {
      localStorage.setItem('phleet.office.pose.v1', JSON.stringify({ x: -4, z: -13.4, yaw: Math.PI / 2, pitch: -0.42, night: false }))
    })
    await page.goto('/#office')
    await expect(page.locator('.walk-inspect')).toContainText('Inspect alpha · Idle · 4h')
    await page.locator('.walk-host canvas').click()
    await expect(page.locator('.office-drawer strong')).toHaveText('alpha')
    await expect(page.locator('.office-drawer')).toContainText('Idle · 4h')
  })

  test('embedded chat keeps typing in the composer and switches desks without navigating', async ({ page }) => {
    await new FakeFleet().install(page)
    await new FakeChat().install(page)
    await page.goto('/#office')
    await expect(page.locator('.walk-host canvas')).toBeVisible()
    const roster = page.getByLabel('Inspect agent')
    await roster.selectOption('beta')
    const drawer = page.locator('.office-drawer')
    await drawer.getByRole('tab', { name: 'Chat' }).click()
    await expect(drawer.locator('.chat-agents')).toHaveCount(0)
    const input = drawer.getByLabel('Message Beta')
    await expect(input).toBeEnabled()
    await input.pressSequentially('wasdegf')
    await input.press('ArrowLeft')
    await input.press('Shift+A')
    await expect(input).toHaveValue('wasdegAf')
    await input.press('Tab')
    await expect(page.locator('.walk-directory, .office-full')).toHaveCount(0)
    await expect(page).toHaveURL(/#office$/)
    await roster.selectOption('alpha')
    await expect(drawer.getByRole('tab', { name: 'Activity' })).toHaveAttribute('aria-selected', 'true')
    await drawer.getByRole('tab', { name: 'Chat' }).click()
    await expect(drawer.getByLabel('Message Alpha')).toHaveValue('')
    await drawer.getByText('Open full chat').click()
    await expect(page).toHaveURL(/#chat\/alpha$/)
  })

  test.describe('phone', () => {
    test.use({ hasTouch: true, viewport: { width: 390, height: 800 } })
    test('tapping the lobby board opens Workflows', async ({ page }) => {
      await new FakeFleet().install(page)
      await page.addInitScript(() => {
        localStorage.setItem('phleet.office.pose.v1', JSON.stringify({ x: -4, z: 2, yaw: 0, pitch: 0, night: false }))
      })
      await page.goto('/#office')
      await expect(page.locator('.walk-inspect')).toContainText('Open Workflows')
      await page.locator('.walk-host canvas').tap()
      await expect(page).toHaveURL(/#workflows$/)
    })

    test('touch controls, desk picking and drawer fit', async ({ page }) => {
      await new FakeFleet().install(page)
      await new FakeChat().install(page)
      await page.goto('/#office')
      await expect(page.locator('.walk-stick')).toBeVisible()
      const lights = page.getByRole('button', { name: 'Lights' })
      await lights.tap()
      await expect(lights).toHaveAttribute('aria-pressed', 'true')
      await page.getByRole('button', { name: 'Directory' }).tap()
      await page.getByRole('button', { name: 'alpha', exact: true }).tap()
      await expect(page.locator('.walk-inspect')).toContainText('Inspect alpha')
      await page.locator('.walk-host canvas').tap()
      await expect(page.locator('.office-drawer strong')).toHaveText('alpha')
      await expect(page.getByRole('button', { name: 'View Agent' })).toBeInViewport()
      await page.getByRole('tab', { name: 'Chat' }).tap()
      await expect(page.getByLabel('Message Alpha')).toBeInViewport()
      await expect(page.locator('.walk-stick, .chat-back')).toHaveCount(0)
      await page.getByRole('button', { name: 'Close monitor' }).tap()
      await page.locator('.walk-inspect').tap()
      await expect(page.locator('.office-drawer strong')).toHaveText('alpha')
      expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(390)
    })
  })
})

const server = {
  id: 'a'.repeat(64), name: 'queue', group: 'Infrastructure', state: 'running', health: 'healthy',
  startedAt: new Date(Date.now() - 7200000).toISOString(), restartCount: 2, cpuPercent: 18.2,
  memoryBytes: 268435456, actions: ['restart', 'stop'],
}

test('office: server inspection confirms actions, refreshes state and streams only on demand', async ({ page }) => {
  const fleet = new FakeFleet()
  await fleet.install(page)
  let row = server
  const writes: string[] = []
  await page.route('**/api/containers', route => route.fulfill({ json: [row] }))
  await page.route('**/api/containers/*/*', route => {
    const request = route.request()
    const path = new URL(request.url()).pathname
    writes.push(request.method() + ' ' + path)
    row = path.endsWith('/stop') ? { ...server, state: 'exited', actions: ['start'] } : server
    return route.fulfill({ status: 204 })
  })
  let closed = false
  await page.routeWebSocket(`**/ws/containers/${server.id}/logs`, ws => {
    fleet.logSocket = ws
    ws.onClose(() => { closed = true })
  })
  await page.goto('/#office')
  await expect(page.locator('.walk-host canvas')).toBeVisible()
  await page.keyboard.press('Tab')
  await expect(page.getByRole('button', { name: 'Server Room' })).toBeVisible()
  await page.getByRole('button', { name: 'queue', exact: true }).click()
  await expect(page.locator('.walk-inspect')).toContainText('Press E · Inspect queue')
  await page.keyboard.press('e')
  const drawer = page.getByLabel('Server inspector')
  await expect(drawer).toContainText('Infrastructure healthy')
  await expect(drawer).toContainText('CPU 18.2% · RAM 256 MiB')
  await expect(drawer).toContainText('Restarts 2')
  const button = (name: string) => drawer.getByRole('button', { name, exact: true })
  for (const action of ['Stop', 'Start', 'Restart']) {
    const count = writes.length
    await button(action).click()
    await expect(drawer.getByRole('heading')).toHaveText(action + ' queue?')
    if (action !== 'Start') await expect(drawer).toContainText('can lose their connections')
    expect(writes).toHaveLength(count)
    await button(action).click()
    await expect(drawer.getByRole('status')).toContainText(action + ' requested')
    expect(writes[count]).toBe(`POST /api/containers/${server.id}/${action.toLowerCase()}`)
    await expect(drawer).toContainText(action === 'Stop' ? 'stopped' : 'healthy')
  }
  expect(fleet.logSocket).toBeFalsy()
  await button('Logs').click()
  await expect.poll(() => !!fleet.logSocket).toBe(true)
  fleet.logSocket!.send('info: online')
  await expect(drawer.locator('.log-line')).toHaveText('info: online')
  await drawer.getByLabel('Search logs').pressSequentially('wasdegf')
  await expect(drawer.getByLabel('Search logs')).toHaveValue('wasdegf')
  await expect(page.locator('.office-full, .walk-directory')).toHaveCount(0)
  await button('Close server').click()
  await expect.poll(() => closed).toBe(true)
})

test.describe('office: mobile server room', () => {
  test.use({ hasTouch: true, viewport: { width: 390, height: 800 } })
  test('tap the health panel and keep it above the drawer in portrait', async ({ page }) => {
    await new FakeFleet().install(page)
    await page.route('**/api/containers', route => route.fulfill({ json: [server] }))
    await page.goto('/#office')
    await page.getByRole('button', { name: 'Directory' }).tap()
    await page.getByRole('button', { name: 'Server Room' }).tap()
    await expect(page.locator('.walk-inspect')).toContainText('Server health')
    const canvas = page.locator('.walk-host canvas')
    await canvas.tap()
    const drawer = page.getByRole('complementary', { name: 'Server Room' })
    await expect(drawer).toContainText('queue')
    const box = (await canvas.boundingBox())!
    expect(box.y + box.height).toBeLessThanOrEqual((await drawer.boundingBox())!.y + 1)
  })
  test('tap opens a read-only blade', async ({ page }) => {
    await new FakeFleet().install(page)
    await page.route('**/api/containers', route => route.fulfill({ json: [{ ...server, actions: [] }] }))
    await page.goto('/#office')
    await page.getByRole('button', { name: 'Directory' }).tap()
    await page.getByRole('button', { name: 'queue', exact: true }).tap()
    await expect(page.locator('.walk-inspect')).toContainText('Inspect queue')
    await page.locator('.walk-host canvas').tap()
    await expect(page.getByLabel('Server inspector')).toContainText('Read only')
    await expect(page.getByRole('button', { name: 'Stop', exact: true })).toHaveCount(0)
  })
})

test('office: a live turn walks into the hallway reticle and E opens the correct drawer', async ({ page }) => {
  const fleet = new FakeFleet()
  fleet.agents = fleet.agents.slice(0, 1)
  fleet.workflows = []
  fleet.activity = []
  await fleet.install(page)
  // Look along the center aisle; neither the sofa nor the desk is on this ray.
  await page.addInitScript(() => {
    localStorage.setItem('phleet.office.pose.v1', JSON.stringify({ x: 0, z: -1.4, yaw: 0, pitch: -0.12, night: false }))
  })
  await page.goto('/#office')
  await expect(page.getByTitle('Live activity')).toBeVisible()
  await expect(page.locator('.walk-stage')).toHaveAttribute('aria-busy', 'false')
  await expect(page.locator('.walk-inspect')).toHaveCount(0)
  fleet.pushActivity(2, { status: 'running', lastStep: 'Build', endedAt: null })
  await expect(page.locator('.walk-inspect')).toContainText('Inspect alpha', { timeout: 20000 })
  await page.keyboard.press('e')
  await expect(page.locator('.office-drawer strong')).toHaveText('alpha')
})

test('office: lounge controls toggle, stay per agent and clear on work', async ({ page }) => {
  const fleet = new FakeFleet()
  await fleet.install(page)
  await page.goto('/#office')
  const inspect = page.getByLabel('Inspect agent')
  const bar = page.getByRole('group', { name: 'Lounge activity' })
  await inspect.selectOption('alpha')
  await expect(bar.getByRole('button')).toHaveText(['Espresso', 'Snacks', 'Smoke', 'Nap'])
  const smoke = bar.getByRole('button', { name: 'Smoke' })
  await smoke.click()
  await expect(smoke).toHaveAttribute('aria-pressed', 'true')
  await smoke.click()
  await expect(smoke).toHaveAttribute('aria-pressed', 'false')
  await smoke.click()
  for (const name of ['beta', 'gamma']) {
    await inspect.selectOption(name)
    await expect(bar).toHaveCount(0)
  }
  await inspect.selectOption('alpha')
  await expect(smoke).toHaveAttribute('aria-pressed', 'true')
  fleet.pushAgent('alpha', { effectiveStatus: 'busy', reportedStatus: 'busy' })
  await expect(bar).toHaveCount(0)
  fleet.pushAgent('alpha', { effectiveStatus: 'idle', reportedStatus: 'idle' })
  await expect(smoke).toHaveAttribute('aria-pressed', 'false')
})

test('office: the lounge board opens the same waiting approval on click', async ({ page }) => {
  const fleet = new FakeFleet()
  fleet.agents = fleet.agents.slice(0, 1)
  await fleet.install(page)
  await page.addInitScript(() => {
    localStorage.setItem('phleet.office.pose.v1', JSON.stringify({ x: -0.4, z: -21.7, yaw: 0, pitch: 0.4, night: false }))
  })
  await page.goto('/#office')
  await expect(page.locator('.walk-inspect')).toContainText('Open Workflows')
  await page.locator('.walk-host canvas').click()
  await expect(page.locator('.attention-card.highlight-flash')).toContainText('ReviewWorkflow')
})

test('office: server health wall opens service and agent inspectors from the same inventory', async ({ page }) => {
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  await new FakeFleet().install(page)
  await page.addInitScript(() => {
    const draw = CanvasRenderingContext2D.prototype.fillText
    CanvasRenderingContext2D.prototype.fillText = function (text, x, y, maxWidth) {
      draw.call(this, text, x, y, maxWidth)
      if (this.canvas.width === 1536 && text.endsWith(' running')) document.body.dataset.serverBoard = text
    }
  })
  const rows = [server, { ...server, group: 'Agents', name: 'fleet-beta', id: 'b', cpuPercent: 25, memoryBytes: 1024 },
    { ...server, group: 'Agents', name: 'unmatched', id: 'c', cpuPercent: null, memoryBytes: null, health: 'unhealthy' }]
  await page.route('**/api/containers', route => route.fulfill({ json: rows }))
  await page.goto('/#office')
  await page.getByLabel('Inspect agent').selectOption({ label: 'Server Room' })
  await expect(page.locator('.walk-inspect')).toContainText('Server health')
  await expect(page.locator('body')).toHaveAttribute('data-server-board', '3/3 running')
  const canvas = page.locator('.walk-host canvas')
  await canvas.click()
  const drawer = page.getByRole('complementary', { name: 'Server Room' })
  await expect(drawer).toContainText('3/3 running')
  await expect(drawer).toContainText('Health check failing')
  await expect(drawer.locator('.office-container').first()).toContainText('fleet-beta')
  await drawer.getByRole('button', { name: 'RAM', exact: true }).click()
  await expect(drawer.locator('.office-container').first()).toContainText('queue')
  await drawer.getByRole('button', { name: /queue/ }).click()
  await expect(page.getByLabel('Server inspector')).toContainText('queue')
  await page.keyboard.press('Escape')
  await page.keyboard.press('Tab')
  await page.getByRole('button', { name: 'Server health' }).click()
  await drawer.getByRole('button', { name: /fleet-beta/ }).click()
  await expect(page.getByLabel('Monitor inspector')).toContainText('beta')
  await page.keyboard.press('Escape')
  await expect(page.locator('.walk-inspect')).toContainText('Server health')
  await page.keyboard.press('e')
  await drawer.getByRole('button', { name: /Health check failing/ }).click()
  await expect(page.getByLabel('Server inspector')).toContainText('unmatched')
  expect(errors).toEqual([])
})

test('office: inspect usage from the directory, expand turns and refresh without leaving the floor', async ({ page }) => {
  await new FakeFleet().install(page)
  const now = new Date().toISOString()
  await page.route('**/api/setup/providers/quota', route => route.fulfill({ json: [{
    provider: 'codex', status: 'ok', observedAt: now, windows: [{ kind: 'primary', usedPercent: 20, resetsAt: null }],
  }] }))
  let disabled = false
  await page.route('**/api/usage?*', route => {
    if (disabled) return route.fulfill({ status: 503, json: { error: 'usage_disabled' } })
    const query = new URL(route.request().url()).searchParams
    const from = query.get('from')!, to = query.get('to')!
    const days = (Date.parse(to) - Date.parse(from)) / 86400000
    return route.fulfill({ json: {
      from, to, metric: query.get('metric'), bucket_seconds: 3600, matched_groups: 1, groups_shown: 1, truncated: false,
      groups: [{
        agent: 'builder', model: 'fast', provider: 'codex', reported_value: String(days * 100),
        eligible_turns: 1, measured_turns: 1, reset_excluded: 0, buckets: [],
        top_turns: [{ turn_id: 'turn', turn_started_at: now, reported_value: '100', duration_ms: 2500, workflow_id: 'review/one' }],
      }],
    } })
  })
  await page.goto('/#office')
  await expect(page.locator('.walk-host canvas')).toBeVisible()
  await page.keyboard.press('Tab')
  await page.getByRole('button', { name: 'Usage & Quotas' }).click()
  await expect(page.locator('.walk-inspect')).toContainText('Usage & Quotas')
  await page.keyboard.press('e')
  const drawer = page.getByRole('complementary', { name: 'Usage & Quotas' })
  await expect(drawer).toContainText('80%')
  await drawer.locator('summary').click()
  await expect(drawer).toContainText('2.5s')
  await expect(drawer.getByRole('link')).toHaveAttribute('href', '#workflows/review%2Fone')
  await drawer.getByText('7d').click()
  await drawer.getByLabel('Usage metric').selectOption('cost_usd')
  await expect(drawer.locator('summary')).toContainText('$700')
  disabled = true
  await drawer.getByText('Refresh', { exact: true }).click()
  await expect(drawer).toContainText('Usage collection is off')
  await expect(page).toHaveURL(/#office$/)
  await page.keyboard.press('Escape')
  await page.locator('.walk-host canvas').click()
  await drawer.getByText('Open Usage').click()
  await expect(page).toHaveURL(/#usage$/)
})
