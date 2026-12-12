import { test } from 'node:test'
import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import { SITE_DIR } from './sync-docs.mjs'

test('homepage docs links resolve on a plain static host', () => {
  const dist = path.join(SITE_DIR, 'dist')
  const home = fs.readFileSync(path.join(dist, 'index.html'), 'utf8')
  const hrefs = Array.from(home.matchAll(/<a\b[^>]*\bhref="(\/docs\/[^"#?]*)/g), match => match[1])
  assert.ok(hrefs.length, 'no homepage docs links found')
  for (const href of new Set(hrefs)) {
    const target = href.endsWith('/') ? `${href}index.html` : href
    assert.ok(fs.statSync(path.join(dist, target), { throwIfNoEntry: false })?.isFile(), `No static file for ${href}`)
  }
})
