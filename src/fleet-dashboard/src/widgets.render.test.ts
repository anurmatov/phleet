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

/** A tile's HTML from its body on, without the footer, which names the time. */
async function bodyOf(card: Partial<WidgetCard>): Promise<string> {
  const { default: Tile } = await server.ssrLoadModule('/src/components/WidgetCardTile.tsx')
  const html = renderToStaticMarkup(createElement(Tile, { card: { ...base, id: 'c', title: 'C', ...card } as WidgetCard }))
  const start = '<div class="widget-tile widget-accent-green" data-widget="c"><div class="widget-tile-head"><div class="widget-tile-titles">'
    + '<span class="widget-tile-title">C</span></div></div>'
  assert.ok(html.startsWith(start), html)
  return html.slice(start.length, html.indexOf('<div class="widget-tile-foot"'))
}

// Taken from the tile as it was before #992.
test('metric, progress and list cards render exactly what they did before (#992)', async () => {
  assert.equal(await bodyOf({ layout: 'metric', payload: { value: '12', delta: '+3 today', progress: null, rows: null } }),
    '<div class="widget-metric"><span class="widget-value">12</span><span class="widget-delta">+3 today</span></div>')
  assert.equal(await bodyOf({ layout: 'progress', payload: { value: '40%', delta: null, progress: 0.4, rows: null } }),
    '<div class="widget-progress"><span class="widget-value">40%</span><div class="widget-bar" role="meter" aria-valuemin="0" aria-valuemax="1" '
    + 'aria-valuenow="0.4"><div class="widget-bar-fill" style="width:40%"></div></div></div>')
  assert.equal(await bodyOf({ layout: 'list', payload: { value: '2 hosts', delta: '+1', progress: null,
    rows: [{ label: 'build', value: 'up', progress: null, tone: 'good' }, { label: 'db', value: 'down', progress: 0.1, tone: 'bad' }] } }),
    '<ul class="widget-rows"><li class="widget-row widget-tone-good"><span class="widget-row-label">build</span><span class="widget-row-value">up</span></li>'
    + '<li class="widget-row widget-tone-bad"><span class="widget-row-label">db</span><span class="widget-row-value">down</span><div class="widget-bar" '
    + 'role="meter" aria-valuemin="0" aria-valuemax="1" aria-valuenow="0.1"><div class="widget-bar-fill" style="width:10%"></div></div></li></ul>')
})

const mark = (tone: string, glyph: string) => `<span class="widget-mark widget-mark-${tone}" role="img" aria-label="${tone}">${glyph}</span>`
const headline = '<div class="widget-metric"><span class="widget-value">3 up</span><span class="widget-delta">+1</span></div>'

test('a sparkline takes the accent or its own tone, and says its range (#992)', async () => {
  const line = await bodyOf({ layout: 'metric', payload: { value: '3', sparkline: [380, 391, 412] } })
  assert.match(line, /<\/div><svg class="widget-spark" viewBox="0 0 100 24" preserveAspectRatio="none" role="img" aria-label="Trend of 3 values, lowest 380, highest 412">/)
  assert.match(line, /class="widget-spark-area" d="M0 22 L50 15.13 L100 2 L100 24 L0 24 Z"/)
  assert.match(line, /class="widget-spark-line" d="M0 22 L50 15.13 L100 2"/)
  const flat = await bodyOf({ layout: 'progress', payload: { value: '3', sparkline: [5, 5], sparklineTone: 'bad' } })
  assert.match(flat, /<svg class="widget-spark widget-spark-bad"/)
  assert.match(flat, /class="widget-spark-line" d="M0 12 L100 12"/)
})

test('a list card shows its trend line, then its segments, then its rows (#992)', async () => {
  const html = await bodyOf({ layout: 'list', payload: { sparkline: [1, 2], rows: [{ label: 'build' }],
    segments: [{ label: 'Media', value: 3, accent: 'red' }, { label: 'Apps', value: 1 }] } })
  assert.match(html, /^<svg.*<\/svg><div class="widget-segments">.*<\/ul><\/div><ul class="widget-rows">/)
  assert.match(html, /<div class="widget-segment-bar" aria-hidden="true"><span class="widget-accent-red" style="width:75%"><\/span><span class="widget-accent-blue" style="width:25%"><\/span><\/div>/)
  assert.match(html, /<li class="widget-accent-red"><span class="widget-legend-label">Media<\/span><span class="widget-legend-share">75%<\/span><\/li><li class="widget-accent-blue">/)
  const one = await bodyOf({ layout: 'metric', payload: { value: '1', segments: [{ label: 'All', value: 7 }] } })
  assert.match(one, /<span class="widget-accent-blue" style="width:100%"><\/span><\/div>.*All<\/span><span class="widget-legend-share">100%/)
})

test('a grid card shows its rows as tiles, each tone with its mark, and a headline only with a value (#992)', async () => {
  const rows = [{ label: 'api', value: 'up', tone: 'good', progress: 0.9 }, { label: 'queue', value: 'slow', tone: 'warn' },
    { label: 'db', value: 'down', tone: 'bad' }, { label: 'jobs', value: '7', tone: 'neutral' }]
  const html = await bodyOf({ layout: 'grid', payload: { rows } })
  assert.match(html, /^<ul class="widget-cells"><li class="widget-cell widget-tone-good">/)
  assert.ok(html.includes(`${mark('good', '✓')}api</span><span class="widget-row-value">up</span><div class="widget-bar"`), html)
  assert.ok(html.includes(`${mark('warn', '!')}queue</span><span class="widget-row-value">slow</span></li>`), html)
  assert.ok(html.includes(`${mark('bad', '✕')}db</span><span class="widget-row-value">down</span></li>`), html)
  assert.ok(html.includes('<li class="widget-cell widget-tone-neutral"><span class="widget-row-label">jobs</span>'), html)
  assert.ok((await bodyOf({ layout: 'grid', payload: { value: '3 up', delta: '+1', rows } })).startsWith(`${headline}<ul class="widget-cells">`))
})

test('a table card shows its table and not the rows kept for older clients (#992)', async () => {
  const table = {
    columns: [{ label: 'Service' }, { label: 'p95', align: 'right' }, { label: '', align: 'center' }],
    rows: [{ cells: ['api', '120 ms', 'a'], tone: 'good' }, { cells: ['search', '900 ms', 'b'], tone: 'warn' }, { cells: ['jobs', '', 'c'], tone: 'bad' }, { cells: ['web', '1', 'd'] }],
  }
  const html = await bodyOf({ layout: 'table', payload: { table, rows: [{ label: 'for older clients' }] } })
  assert.match(html, /^<table class="widget-table"><thead><tr><th scope="col" class="widget-align-left">Service<\/th><th scope="col" class="widget-align-right">p95<\/th><th scope="col" class="widget-align-center"><\/th>/)
  assert.ok(html.includes(`<tr class="widget-tone-good"><td class="widget-align-left">${mark('good', '✓')}api</td>`
    + '<td class="widget-row-value widget-align-right">120 ms</td><td class="widget-row-value widget-align-center">a</td></tr>'), html)
  assert.ok(html.includes(`${mark('warn', '!')}search</td>`) && html.includes(`${mark('bad', '✕')}jobs</td>`), html)
  assert.ok(html.includes('<tr class="widget-tone-neutral"><td class="widget-align-left">web</td>'), html)
  assert.doesNotMatch(html, /for older clients|widget-rows/)
  assert.ok((await bodyOf({ layout: 'table', payload: { value: '3 up', delta: '+1', table } })).startsWith(`${headline}<table`))
})

test('text in a card is only ever text (#992)', async () => {
  const evil = '<img src=x onerror=alert(1)>'
  for (const card of [
    { layout: 'grid', payload: { rows: [{ label: evil, value: evil }] } },
    { layout: 'metric', payload: { value: evil, segments: [{ label: evil, value: 1 }] } },
    { layout: 'table', payload: { table: { columns: [{ label: evil }], rows: [{ cells: [evil] }] } } },
  ]) {
    const html = await bodyOf(card)
    assert.equal(html.split('&lt;img src=x onerror=alert(1)&gt;').length, 3, html)
    assert.doesNotMatch(html, /<img/)
  }
})
