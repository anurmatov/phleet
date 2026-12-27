import { test, expect } from '@playwright/test'
import { FakeChat } from './support/fakeChat'
import { activityCard, FakeFleet } from './support/fakeFleet'

test.use({ launchOptions: { args: ['--enable-unsafe-swiftshader'] }, viewport: { width: 960, height: 640 } })

test('office: iso never requests the walk scene, and unavailable WebGL offers a way back', async ({ page }) => {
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
  await page.goto('/#office')
  await expect(page.locator('.office-page > canvas')).toBeVisible()
  expect(loaded).toEqual([])
  await page.getByRole('button', { name: '3D Walk' }).click()
  await expect(page.getByText(/WebGL is unavailable/)).toBeVisible()
  expect(loaded.length).toBeGreaterThan(0)
  await page.getByRole('button', { name: 'Back to 2.5D Iso' }).click()
  await expect(page.locator('.office-page > canvas')).toBeVisible()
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
    await page.getByRole('button', { name: '3D Walk' }).click()
    const screen = page.locator('body')
    const prior = '|› done · Search|› done · Bash|› done · Edit'
    await expect(screen).toHaveAttribute('data-monitor', 'phleet / lounge' + prior + '|› done · Read')
    fleet.pushActivity(5, { status: 'running', lastStep: 'Build', endedAt: null })
    await expect(screen).toHaveAttribute('data-monitor', '> Build' + prior + '|› done · Read')
    fleet.pushActivity(5, { status: 'done' })
    await expect(screen).toHaveAttribute('data-monitor', 'phleet / lounge|› done · Build' + prior)
  })

  test('directory moves into range, E follows the real monitor and switching back removes controls', async ({ page }) => {
    const fleet = new FakeFleet()
    await fleet.install(page)
    await page.goto('/#office')
    await page.getByRole('button', { name: '3D Walk' }).click()
    await expect(page.locator('.walk-host canvas')).toBeVisible()
    await page.keyboard.press('Tab')
    await page.getByRole('button', { name: 'beta', exact: true }).click()
    await expect(page.locator('.walk-inspect')).toContainText('Inspect beta')
    await page.locator('.walk-host canvas').click()
    await expect.poll(() => page.evaluate(() => !!document.pointerLockElement)).toBe(true)
    await page.keyboard.press('g')
    await page.keyboard.press('e')
    await page.getByRole('tab', { name: 'Logs' }).click()
    await expect.poll(() => fleet.logSocket?.url()).toContain('/ws/logs/beta')
    await expect.poll(() => page.evaluate(() => !!document.pointerLockElement)).toBe(false)
    fleet.logSocket!.send('task started')
    await expect(page.locator('.office-drawer pre')).toContainText('task started')
    await page.keyboard.press('Escape')
    await page.getByRole('button', { name: '2.5D Iso' }).click()
    await page.keyboard.press('Tab')
    await expect(page.locator('.walk-stage')).toHaveCount(0)
    await expect(page.locator('.office-page > canvas')).toBeVisible()
  })

  test('embedded chat keeps typing in the composer and switches desks without navigating', async ({ page }) => {
    await new FakeFleet().install(page)
    await new FakeChat().install(page)
    await page.goto('/#office')
    await page.getByRole('button', { name: '3D Walk' }).click()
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
    test('touch controls, desk picking and drawer fit', async ({ page }) => {
      await new FakeFleet().install(page)
      await new FakeChat().install(page)
      await page.goto('/#office')
      await page.getByRole('button', { name: '3D Walk' }).tap()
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
