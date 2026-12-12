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

test('llms.txt URLs resolve to HTML files on a plain static host', () => {
  const dist = path.join(SITE_DIR, 'dist')
  const llms = fs.readFileSync(path.join(dist, 'llms.txt'), 'utf8')
  const urls = Array.from(llms.matchAll(/\]\(([^)]+)\)/g), match => match[1])
  assert.ok(urls.length, 'no llms.txt URLs found')
  for (const href of urls) {
    const url = new URL(href)
    assert.equal(url.origin, 'https://phleet.org')
    const target = url.pathname.endsWith('/') ? `${url.pathname}index.html` : url.pathname
    assert.ok(target.endsWith('.html'), `Not an HTML path: ${href}`)
    assert.ok(fs.statSync(path.join(dist, target), { throwIfNoEntry: false })?.isFile(), `No static file for ${href}`)
  }
})
