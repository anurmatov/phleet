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
      localStorage.setItem('phleet.office.pose.v1', JSON.stringify({ x: -4, z: -5.9, yaw: Math.PI / 2, pitch: -0.42, night: false }))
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
