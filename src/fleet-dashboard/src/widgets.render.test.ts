// Run with `npm test` (node --test, Node ≥ 22.18 strips the types). Type-checked by `tsc -b`.
import { after, before, test } from 'node:test'
import assert from 'node:assert/strict'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { createServer, type ViteDevServer } from 'vite'
import { fileURLToPath } from 'node:url'
import type { WidgetCard } from './widgets.ts'

let server: ViteDevServer
before(async () => {
  server = await createServer({ root: fileURLToPath(new URL('..', import.meta.url)), configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null }, appType: 'custom' })
})
after(() => server.close())

const base = { accent: 'green', readOnly: false, createdByAgent: 'agent1', updatedAt: new Date().toISOString() }

test('a metric, a progress and a list card render their values, bars and tones', async () => {
  const { default: Tile } = await server.ssrLoadModule('/src/components/WidgetCardTile.tsx')
  const metric = renderToStaticMarkup(createElement(Tile, { card: { ...base, id: 'm', title: 'Open PRs', layout: 'metric',
    payload: { value: '12', delta: '+3 today' } } as WidgetCard }))
  assert.match(metric, /widget-accent-green/)
  assert.match(metric, /<span class="widget-value">12<\/span><span class="widget-delta">\+3 today<\/span>/)
  assert.match(metric, /Updated just now/)

  const progress = renderToStaticMarkup(createElement(Tile, { card: { ...base, id: 'p', title: 'Sprint', layout: 'progress',
    payload: { value: '40%', progress: 0.4 } } as WidgetCard }))
  assert.match(progress, /aria-valuenow="0.4"/)
  assert.match(progress, /width:40%/)

  const list = renderToStaticMarkup(createElement(Tile, { card: { ...base, id: 'l', title: 'Hosts', layout: 'list',
    payload: { rows: [{ label: 'build', value: 'up', tone: 'good' }, { label: 'db', value: 'down', tone: 'bad', progress: 0.1 }] } } as WidgetCard }))
  assert.match(list, /widget-row widget-tone-good"><span class="widget-row-label">build<\/span><span class="widget-row-value">up<\/span>/)
  assert.match(list, /widget-tone-bad.*width:10%/)
})

test('Refresh shows only for a refreshable card when the page offers it', async () => {
  const { default: Tile } = await server.ssrLoadModule('/src/components/WidgetCardTile.tsx')
  const refreshable = { ...base, id: 'r', title: 'R', layout: 'metric', payload: {}, refreshPrompt: 'Count' } as WidgetCard
  assert.match(renderToStaticMarkup(createElement(Tile, { card: refreshable, onRefresh: () => {} })), /aria-label="Refresh R"/)
  assert.doesNotMatch(renderToStaticMarkup(createElement(Tile, { card: refreshable })), /Refresh R/)
  assert.doesNotMatch(renderToStaticMarkup(createElement(Tile, { card: { ...refreshable, refreshPrompt: null }, onRefresh: () => {} })), /Refresh R/)
  assert.match(renderToStaticMarkup(createElement(Tile, { card: refreshable, onRefresh: () => {}, refreshing: true, note: 'Asked agent1 to refresh it.' })),
    /Refreshing….*role="status">Asked agent1 to refresh it./)
})
