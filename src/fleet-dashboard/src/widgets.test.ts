import { test } from 'node:test'
import assert from 'node:assert/strict'
import { parseViewHash } from './activeViews.ts'
import { navItem } from './navigation.ts'
import {
  LAYOUTS, canRefresh, emptyWidgetForm, pinnedWidgets, refreshOutcome, segmentShares, sparklinePath, updatedAgo, widgetFormFor,
  widgetSaveBody,
  type WidgetCard,
} from './widgets.ts'

const card = (id: string, over: Partial<WidgetCard> = {}): WidgetCard => ({
  id, title: id, accent: 'blue', layout: 'metric', readOnly: false, createdByAgent: 'agent1',
  updatedAt: '2026-12-15T10:00:00Z', payload: { value: '1' }, ...over,
})

test('the Widgets page is a view the hash and the navigation know', () => {
  assert.deepEqual(parseViewHash('#widgets'), { view: 'widgets', param: '' })
  assert.equal(navItem('widgets').label, 'Widgets')
})

test('pinned cards are the stored ones that are pinned, by order and then the newest first', () => {
  const cards = [
    card('provider-quotas', { readOnly: true, pinnedOnDashboard: true }),
    card('b', { pinnedOnDashboard: true, dashboardOrder: 1 }),
    card('a', { pinnedOnDashboard: true, dashboardOrder: 0, updatedAt: '2026-12-15T09:00:00Z' }),
    card('c', { pinnedOnDashboard: true, dashboardOrder: 0, updatedAt: '2026-12-15T11:00:00Z' }),
    card('d', { pinnedOnDashboard: false }),
    card('older-orchestrator'),
  ]
  assert.deepEqual(pinnedWidgets(cards).map(c => c.id), ['c', 'a', 'b'])
})

test('Refresh is offered for the built-in card and for cards with an instruction', () => {
  assert.equal(canRefresh(card('provider-quotas', { readOnly: true })), true)
  assert.equal(canRefresh(card('x', { refreshPrompt: 'Count' })), true)
  assert.equal(canRefresh(card('x', { refreshPrompt: '  ' })), false)
  assert.equal(canRefresh(card('x')), false)
})

test('a form becomes the PUT body, with empty refresh fields sent as "" to clear them', () => {
  const form = { ...widgetFormFor(card('build', { refreshPrompt: 'Count', refreshAgent: 'agent2', dashboardOrder: 2 })),
    refreshPrompt: '', refreshAgent: '', subtitle: ' ' }
  const saved = widgetSaveBody(form)
  assert.ok(saved.ok)
  assert.equal(saved.id, 'build')
  assert.deepEqual(saved.body, {
    title: 'build', subtitle: null, accent: 'blue', icon: null, layout: 'metric', payload: { value: '1' },
    pinnedOnDashboard: false, dashboardOrder: 2, refreshPrompt: '', refreshAgent: '',
  })

  const bad = (patch: Record<string, unknown>) => widgetSaveBody({ ...emptyWidgetForm(), id: 'x', title: 'X', ...patch })
  assert.match((bad({ id: 'Bad ID' }) as { error: string }).error, /lowercase/)
  assert.match((bad({ title: ' ' }) as { error: string }).error, /title/)
  assert.match((bad({ payloadJson: '{' }) as { error: string }).error, /not valid JSON/)
  assert.match((bad({ payloadJson: '[]' }) as { error: string }).error, /JSON object/)
  assert.match((bad({ dashboardOrder: '1.5' }) as { error: string }).error, /whole number/)
})

test('every refresh answer reads as what happened', () => {
  assert.equal(refreshOutcome(202, { targetAgent: 'agent1' }, null), 'Asked agent1 to refresh it.')
  assert.equal(refreshOutcome(200, null, null), 'Updated.')
  assert.equal(refreshOutcome(429, { error: 'widget_refresh_cooldown' }, '40'), 'Refreshed a moment ago. Try again in 40s.')
  assert.match(refreshOutcome(400, { error: 'widget_refresh_prompt_missing' }, null), /no refresh instruction/)
  assert.match(refreshOutcome(400, { error: 'widget_refresh_agent_unavailable' }, null), /missing or disabled/)
  assert.match(refreshOutcome(503, { error: 'widget_refresh_unavailable' }, null), /unavailable/)
})

test('the tile says how old a card is', () => {
  const now = Date.parse('2026-12-15T10:00:00Z')
  assert.equal(updatedAgo('2026-12-15T09:59:30Z', now), 'just now')
  assert.equal(updatedAgo('2026-12-15T09:15:00Z', now), '45m ago')
  assert.equal(updatedAgo('2026-12-15T05:00:00Z', now), '5h ago')
  assert.equal(updatedAgo('2026-12-12T10:00:00Z', now), '3d ago')
})

test('a fresh read settles a card whose updatedAt moved or that is gone; a wait past 90 s times out', async () => {
  const { REFRESH_POLL_LIMIT_MS, settleRefreshes } = await import('./widgets.ts')
  const pending = {
    moved: { baseline: '2026-12-15T10:00:00Z', startedAt: 0 },
    gone: { baseline: '2026-12-15T10:00:00Z', startedAt: 0 },
    same: { baseline: '2026-12-15T10:00:00Z', startedAt: 0 },
  }
  const list = [card('moved', { updatedAt: '2026-12-15T10:01:00Z' }), card('same', { updatedAt: '2026-12-15T10:00:00Z' })]
  assert.deepEqual(settleRefreshes(pending, list, 3000), { done: ['moved', 'gone'], timedOut: [] })
  assert.deepEqual(settleRefreshes(pending, list, REFRESH_POLL_LIMIT_MS), { done: ['moved', 'gone'], timedOut: ['same'] })
  // A failed read settles nothing but timeouts.
  assert.deepEqual(settleRefreshes(pending, null, 3000), { done: [], timedOut: [] })
  assert.deepEqual(settleRefreshes(pending, null, REFRESH_POLL_LIMIT_MS), { done: [], timedOut: ['moved', 'gone', 'same'] })
})

test('a trend line spans the width, lowest at the bottom and highest at the top (#992)', () => {
  assert.equal(sparklinePath([10, 30, 20]), 'M0 22 L50 2 L100 12')
  assert.equal(sparklinePath([-5, -1]), 'M0 22 L100 2')
  assert.equal(sparklinePath([7, 7, 7]), 'M0 12 L50 12 L100 12')
  assert.doesNotMatch(sparklinePath([-1e15, 1e15, 0]), /NaN|Infinity/)
})

test('segments are shares of their sum, in order, with their own or the next colour (#992)', () => {
  assert.deepEqual(segmentShares([{ label: 'Media', value: 3, accent: 'blue' }, { label: 'Apps', value: 1, accent: null }]), [
    { label: 'Media', accent: 'blue', width: 75, text: '75%' },
    { label: 'Apps', accent: 'purple', width: 25, text: '25%' },
  ])
  assert.deepEqual(segmentShares([{ label: 'All', value: 0.2 }]), [{ label: 'All', accent: 'blue', width: 100, text: '100%' }])
  assert.deepEqual(segmentShares([{ label: 'a', value: 991 }, { label: 'b', value: 9 }]).map(s => s.text), ['99%', '<1%'])
  assert.deepEqual(segmentShares(Array.from({ length: 8 }, () => ({ label: 'x', value: 1 }))).map(s => s.accent),
    ['blue', 'purple', 'green', 'amber', 'neutral', 'red', 'blue', 'purple'])
  const named = ['blue', 'purple', 'green', 'amber', 'neutral', 'red'].map(accent => ({ label: accent, value: 1, accent }))
  assert.equal(segmentShares([...named, { label: 'x', value: 1 }])[6].accent, 'blue')
})

test('the form offers every layout and keeps the new payload fields through an edit (#992)', () => {
  assert.deepEqual([...LAYOUTS], ['metric', 'list', 'progress', 'grid', 'table'])
  const payload = { value: '1', sparkline: [1, 2], segments: [{ label: 'a', value: 1 }], table: { columns: [{ label: 'a' }], rows: [{ cells: ['b'] }] } }
  const saved = widgetSaveBody(widgetFormFor(card('t', { layout: 'table', payload })))
  assert.ok(saved.ok)
  assert.deepEqual([saved.body.layout, saved.body.payload], ['table', payload])
})
