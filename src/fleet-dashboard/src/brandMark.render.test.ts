// Run with `npm test` (node --test, Node ≥ 22.18 strips the types). Type-checked by `tsc -b`.
import { test } from 'node:test'
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { createElement, Fragment } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { createServer } from 'vite'
import { fileURLToPath } from 'node:url'

const root = fileURLToPath(new URL('..', import.meta.url))
const repo = fileURLToPath(new URL('../../..', import.meta.url))
// The mark's drawing: tributaries, the lead capsule and the three agent nodes.
// In a lockup the wordmark follows the mark, so the mark is the first two paths and three circles.
const markParts = (svg: string) => [
  ...[...svg.matchAll(/<path d="([^"]+)"/g)].slice(0, 2),
  ...[...svg.matchAll(/<circle cx="(\d+)" cy="(\d+)" r="([\d.]+)"/g)].slice(0, 3),
].map(m => m.slice(1).join(' '))

test('the brand badge is decorative, and two on one page keep their own gradient', async () => {
  const server = await createServer({ root, configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null }, appType: 'custom' })
  try {
    const { default: BrandMark } = await server.ssrLoadModule('/src/components/BrandMark.tsx')
    const html = renderToStaticMarkup(createElement(Fragment, null, createElement(BrandMark), createElement(BrandMark)))
    const svgs = html.match(/<svg[\s\S]*?<\/svg>/g) ?? []
    assert.equal(svgs.length, 2)
    const ids = svgs.map(svg => {
      assert.match(svg, /^<svg class="brand-mark"[^>]* aria-hidden="true"/)
      const id = /<linearGradient id="([^"]+)"/.exec(svg)?.[1]
      assert.ok(id && !id.includes(':'), `gradient id ${id}`)
      assert.ok(svg.includes(`fill="url(#${id})"`))
      return id
    })
    assert.notEqual(ids[0], ids[1])

    // One mark everywhere: the favicon and both README lockups draw exactly what the component draws.
    const mark = markParts(svgs[0])
    assert.equal(mark.length, 5)
    for (const file of [`${root}/public/favicon.svg`, `${repo}/.github/assets/phleet-logo-dark.svg`,
      `${repo}/.github/assets/phleet-logo-light.svg`]) {
      assert.deepEqual(markParts(readFileSync(file, 'utf8')), mark, file)
    }
  } finally {
    await server.close()
  }
})
