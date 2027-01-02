import { expect, test } from '@playwright/test'
import { FakeFleet } from './support/fakeFleet'

test('Live Mac Display fetches only while visible and drops stale pixels', async ({ page }) => {
  await new FakeFleet().install(page)
  await page.addInitScript(() => {
    const original = window.fetch
    window.fetch = (input, init) => {
      if (input === '/api/mac-display/frame' && init?.cache !== 'no-store') throw new Error('Missing no-store')
      return original(input, init)
    }
  })
  const jpeg = await page.evaluate(() => document.createElement('canvas').toDataURL('image/jpeg').split(',')[1])
  await page.route('**/api/mac-display', route => route.fulfill({ json: { enabled: true } }))
  let status = 200
  let calls = 0
  await page.route('**/api/mac-display/frame', async route => {
    calls++
    const request = route.request()
    expect(request.method()).toBe('GET')
    expect(new URL(request.url()).origin).toBe(new URL(page.url()).origin)
    expect(await request.headerValue('authorization')).toBeNull()
    await route.fulfill(status === 200 ? {
      status, contentType: 'image/jpeg', headers: { 'X-Frame-Sequence': String(calls) },
      body: Buffer.from(jpeg, 'base64'),
    } : { status })
  })
  await page.goto('/#agents')
  const button = page.getByRole('button', { name: 'Live Mac Display' })
  const image = page.getByAltText('Shared Mac display')
  await expect(button).toBeVisible()
  expect(calls).toBe(0)
  await button.click()
  await expect(image).toBeVisible()
  status = 204
  await expect(page.getByText('Waiting for Mac sharing')).toBeVisible()
  await expect(image).toHaveCount(0)
  status = 200
  await expect(image).toBeVisible()
  status = 502
  await expect(page.getByText('Mac unavailable')).toBeVisible()
  await expect(image).toHaveCount(0)
  status = 200
  await expect(image).toBeVisible()

  const hide = (hidden: boolean) => page.evaluate(value => {
    Object.defineProperty(document, 'hidden', { configurable: true, value })
    document.dispatchEvent(new Event('visibilitychange'))
  }, hidden)
  await hide(true)
  await expect(image).toHaveCount(0)
  const hidden = calls
  await page.waitForTimeout(650)
  expect(calls).toBe(hidden)
  await hide(false)
  await expect(image).toBeVisible()
  await page.getByRole('button', { name: 'Close display' }).click()
  await expect(image).toHaveCount(0)
  const closed = calls
  await page.waitForTimeout(650)
  expect(calls).toBe(closed)
  status = 204
  await button.click()
  await expect.poll(() => calls).toBeGreaterThan(closed)
  await expect(image).toHaveCount(0)
  await expect(page.getByText('Waiting for Mac sharing')).toBeVisible()
})

test('a slow frame never overlaps another poll or survives closing', async ({ page }) => {
  await new FakeFleet().install(page)
  await page.route('**/api/mac-display', route => route.fulfill({ json: { enabled: true } }))
  let calls = 0
  let release!: () => void
  const wait = new Promise<void>(resolve => { release = resolve })
  await page.route('**/api/mac-display/frame', async route => {
    calls++
    if (calls === 1) {
      await wait
      await route.fulfill({ status: 502 })
    } else await route.fulfill({ status: 204 })
  })
  await page.goto('/#agents')
  const button = page.getByRole('button', { name: 'Live Mac Display' })
  await button.click()
  await expect.poll(() => calls).toBe(1)
  await page.waitForTimeout(650)
  expect(calls).toBe(1)
  await page.keyboard.press('Escape')
  await expect(page.getByRole('dialog', { name: 'Live Mac Display' })).toHaveCount(0)
  await button.click()
  await expect.poll(() => calls).toBeGreaterThan(1)
  release()
  await expect(page.getByText('Waiting for Mac sharing')).toBeVisible()
})
