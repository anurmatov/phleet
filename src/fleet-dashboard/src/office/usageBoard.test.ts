import { test } from 'node:test'
import assert from 'node:assert/strict'
import { PerspectiveCamera, Ray, Vector3 } from 'three'
import { board, targetAt, usageBoard, usageView, walkLayout } from './walkLayout.ts'
import { quotaBar, topTurns, usageSummary } from './usageBoard.ts'
import type { UsageGroup, UsageSummary } from '../usage.ts'

test('right lobby board mirrors Workflows, blocks walking and is framed and interactive after teleport', () => {
  const floor = walkLayout([])
  assert.deepEqual(usageBoard, { ...board, name: '#usage', x: 3.98 })
  assert.equal(usageBoard.x, -board.x)
  assert.ok(usageBoard.x - usageBoard.width / 2 > board.x + board.width / 2)
  assert.ok(!floor.clear(usageBoard))
  assert.ok(floor.clear({ x: 0, z: usageBoard.z }))
  assert.ok(floor.clear(usageView))
  const camera = new PerspectiveCamera(72, 4 / 3, 0.04, 90)
  camera.position.set(usageView.x, 1.58, usageView.z)
  camera.rotation.set(usageView.pitch, usageView.yaw, 0, 'YXZ')
  camera.updateMatrixWorld()
  const ray = new Ray(camera.position, camera.getWorldDirection(new Vector3()))
  for (const targets of [floor.targets, floor.clickTargets]) assert.equal(targetAt(targets, ray), '#usage')
  const bounds = floor.targets.find(t => t.name === '#usage')!.bounds
  for (const corner of [bounds.min, bounds.max]) {
    const point = corner.clone().project(camera)
    assert.ok(Math.abs(point.x) < 1 && Math.abs(point.y) < 1 && Math.abs(point.z) < 1)
  }
})

test('quota bars show the tightest remaining window, resets and provider warnings', () => {
  const q = { provider: 'codex', plan: null, observedAt: '', status: 'ok', windows: [
    { kind: 'five_hour', usedPercent: 12, resetsAt: null },
    { kind: 'seven_day', usedPercent: 83, resetsAt: '2026-01-01T01:30:00Z' },
  ] }
  const now = Date.parse('2026-01-01T00:00:00Z')
  assert.deepEqual(quotaBar(q, now), { remaining: 17, label: 'Weekly', tone: 'warn', reset: 'Refreshes in 1h 30m' })
  assert.equal(quotaBar({ ...q, status: 'limited' }, now).tone, 'danger')
  assert.equal(quotaBar({ ...q, windows: [] }, now).remaining, null)
  assert.equal(quotaBar({ ...q, windows: q.windows.slice(0, 1) }, now).tone, 'ok')
})

const group: UsageGroup = {
  agent: 'builder', model: 'fast', provider: 'example', buckets: [],
  reported_value: '1000', eligible_turns: 1, measured_turns: 1, reset_excluded: 0,
}
const data: UsageSummary = {
  from: '', to: '', metric: 'output_tokens', bucket_seconds: 3600, matched_groups: 2,
  groups_shown: 2, truncated: false, groups: [{ ...group, agent: 'lead', reported_value: '90' }, group],
}
const state = { data, loading: false, failure: null, fetchedAt: null }

test('24h output totals use exact labels, rank numerically and do not mutate the response', () => {
  const summary = usageSummary(state)
  assert.equal(summary.total, '1,090 output tokens')
  assert.deepEqual(summary.groups[0], { label: 'fast · builder', value: '1,000' })
  assert.equal(data.groups[0].agent, 'lead')
})

test('failures replace stale totals; empty and loading are not zero usage', () => {
  for (const failure of ['disabled', 'not_configured', 'unavailable'] as const) {
    const summary = usageSummary({ ...state, failure })
    assert.match(summary.total, /off|not configured|unavailable/)
    assert.deepEqual(summary.groups, [])
  }
  assert.match(usageSummary({ ...state, data: null, loading: true }).total, /Loading/)
  assert.match(usageSummary({ ...state, data: { ...data, groups: [] } }).total, /No usage/)
})

test('turns retain receiver rank and metadata, capped at five', () => {
  const turns = Array.from({ length: 6 }, (_, i) => ({
    turn_id: String(i), turn_started_at: '', reported_value: String(10 - i), duration_ms: 1200, workflow_id: 'review',
  }))
  assert.deepEqual(topTurns({ ...group, top_turns: turns }), turns.slice(0, 5))
  assert.deepEqual(topTurns(group), [])
})
