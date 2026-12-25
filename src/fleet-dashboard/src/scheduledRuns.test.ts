import { test } from 'node:test'
import assert from 'node:assert/strict'
import { isScheduledRun, navCounts, scheduledRuns, untilTime } from './scheduledRuns.ts'

const now = Date.parse('2026-12-14T10:00:00Z')
const run = (workflowId: string, startTime: string, executionTime?: string | null) => ({ workflowId, startTime, executionTime })

test('a run is scheduled only while its execution time is after its start and still ahead', () => {
  assert.equal(isScheduledRun(run('a', '2026-12-14T09:30:00Z', '2027-01-10T09:30:00Z'), now), true)
  // Fired on start: no execution time, or one that equals the start time.
  assert.equal(isScheduledRun(run('b', '2026-12-14T09:59:00Z'), now), false)
  assert.equal(isScheduledRun(run('c', '2026-12-14T09:59:00Z', null), now), false)
  // A brand-new run whose server times are equal is not scheduled, even if this browser's clock is behind.
  assert.equal(isScheduledRun(run('d', '2026-12-14T10:05:00Z', '2026-12-14T10:05:00Z'), now), false)
  assert.equal(isScheduledRun(run('e', '2026-12-14T09:00:00Z', 'not a time'), now), false)
})

test('a scheduled run counts as running once its execution time arrives', () => {
  const r = run('a', '2026-12-14T09:00:00Z', '2026-12-14T10:00:00Z')
  assert.equal(isScheduledRun(r, now - 1), true)
  assert.equal(isScheduledRun(r, now), false)
  assert.equal(isScheduledRun(r, now + 1), false)
})

test('scheduled runs are listed soonest first, without the others', () => {
  const runs = [
    run('later', '2026-12-14T09:00:00Z', '2027-01-01T00:00:00Z'),
    run('running', '2026-12-14T09:00:00Z'),
    run('soon', '2026-12-14T09:00:00Z', '2026-12-14T10:12:00Z'),
    run('fired', '2026-12-14T09:00:00Z', '2026-12-14T09:30:00Z'),
  ]
  assert.deepEqual(scheduledRuns(runs, now).map(r => r.workflowId), ['soon', 'later'])
})

test('the fire time reads as how long until it', () => {
  const at = (ms: number) => new Date(now + ms).toISOString()
  assert.equal(untilTime(at(30_000), now), 'in 30s')
  assert.equal(untilTime(at(12 * 60_000), now), 'in 12m')
  assert.equal(untilTime(at(4 * 3_600_000 + 59 * 60_000), now), 'in 4h')
  assert.equal(untilTime(at(27 * 86_400_000), now), 'in 27d')
  assert.equal(untilTime(at(-5_000), now), 'in 0s')
})

test('the sidenav counts a waiting run under Schedules until it fires, then under Workflows (#853)', () => {
  const running = run('running', '2026-12-14T09:00:00Z')
  const waiting = run('waiting', '2026-12-14T09:00:00Z', '2026-12-14T11:00:00Z')
  const fired = run('fired', '2026-12-14T09:00:00Z', '2026-12-14T09:30:00Z')

  assert.deepEqual(navCounts([running, waiting, fired], 4, now), { workflows: 2, schedules: 5 })
  // When it fires it moves: one more under Workflows, one fewer under Schedules.
  assert.deepEqual(navCounts([running, waiting, fired], 4, Date.parse('2026-12-14T11:00:00Z')), { workflows: 3, schedules: 4 })
  // Until the schedule list is read there is no Schedules count: the waiting runs alone would understate it.
  assert.deepEqual(navCounts([running, waiting], null, now), { workflows: 1, schedules: undefined })
})
