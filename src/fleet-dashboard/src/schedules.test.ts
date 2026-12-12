// Run with `npm test` (node --test, Node ≥ 22.18 strips the types). Type-checked by `tsc -b`.
import { test } from 'node:test'
import assert from 'node:assert/strict'
import { cronHumanReadable, formatRelativeOrFuture, recurrenceBadge, scheduleCadence, scheduleInput } from './schedules.ts'
import type { ScheduleDetail, ScheduleSummary } from './types.ts'

const summary = (fields: Partial<ScheduleSummary> = {}): ScheduleSummary => ({
  scheduleId: 'agent:agent1:check', namespace: 'fleet', workflowType: 'TaskDelegationWorkflow',
  cronExpression: null, paused: false, memo: null, ...fields,
})

test('the crons the orchestrator reads back from calendars read as words; other shapes stay cron', () => {
  assert.equal(cronHumanReadable('30 9 * * 1-5'), 'Mon–Fri at 09:30')
  assert.equal(cronHumanReadable('0 6 * * *'), 'daily at 06:00')
  assert.equal(cronHumanReadable('0 9,17 * * *'), 'daily at 09:00, 17:00')
  assert.equal(cronHumanReadable('0 9 * * 1'), 'weekly on Mon at 09:00')
  assert.equal(cronHumanReadable('0 9 * * 0,6'), 'Sun, Sat at 09:00')
  assert.equal(cronHumanReadable('0 9 1 * *'), 'monthly on day 1 at 09:00')
  assert.equal(cronHumanReadable('*/15 * * * *'), 'every 15 minutes')
  assert.equal(cronHumanReadable('5 * * * *'), 'every hour at :05')
  assert.equal(cronHumanReadable('0 */6 * * *'), 'every 6 hours at :00')
  assert.equal(cronHumanReadable('0 9 * 1 *'), '0 9 * 1 *')
  assert.equal(cronHumanReadable('30 0 6 * * *'), '30 0 6 * * *')
  assert.equal(cronHumanReadable(null), '')
})

test('every trigger is listed: calendars as words with their cron, then intervals', () => {
  assert.deepEqual(scheduleCadence(summary({
    cronExpression: '30 9 * * 1-5', cronExpressions: ['30 9 * * 1-5'], intervals: ['every 6h (offset 5m)'], timeZone: 'Asia/Tokyo',
  })), [
    { text: 'Mon–Fri at 09:30', cron: '30 9 * * 1-5' },
    { text: 'every 6h (offset 5m)', cron: null },
  ])
  // An orchestrator from before #681 sends only cronExpression.
  assert.deepEqual(scheduleCadence(summary({ cronExpression: '0 6 * * *' })), [{ text: 'daily at 06:00', cron: '0 6 * * *' }])
  assert.deepEqual(scheduleCadence(summary()), [])
})

test('the badge waits for the action limit before saying recurring or limited', () => {
  const s = summary({ cronExpressions: ['0 6 * * *'] })
  // The list carries no limit: unknown is not shown as recurring.
  assert.equal(recurrenceBadge(s, null), null)
  // An orchestrator from before #681 sends no limit in the detail either.
  assert.equal(recurrenceBadge(s, { ...s } as ScheduleDetail), null)
  assert.equal(recurrenceBadge(s, { ...s, limitedActions: false } as ScheduleDetail), 'recurring')
  assert.equal(recurrenceBadge(s, { ...s, limitedActions: true, remainingActions: 2 } as ScheduleDetail), 'limited · 2 left')
  assert.equal(recurrenceBadge(summary({ cronExpressions: [], intervals: [] }), null), 'manual')
})

test('a delegation input splits into its instruction, its target and the rest', () => {
  assert.deepEqual(scheduleInput({ TargetAgent: 'agent1', TaskDescription: 'Check.\nReport.', Priority: 2 }), {
    instruction: 'Check.\nReport.', targetAgent: 'agent1', rest: { Priority: 2 },
  })
  assert.deepEqual(scheduleInput({ targetAgent: 'agent1', taskDescription: 'Check.' }), {
    instruction: 'Check.', targetAgent: 'agent1', rest: null,
  })
  assert.deepEqual(scheduleInput({ Query: 'x' }), { instruction: null, targetAgent: null, rest: { Query: 'x' } })
  assert.deepEqual(scheduleInput('plain'), { instruction: null, targetAgent: null, rest: 'plain' })
  assert.deepEqual(scheduleInput(null), { instruction: null, targetAgent: null, rest: null })
  assert.deepEqual(scheduleInput(undefined), { instruction: null, targetAgent: null, rest: null })
})

test('times read relative to now, ahead or behind', () => {
  const now = Date.parse('2026-12-12T10:00:00Z')
  assert.equal(formatRelativeOrFuture('2026-12-12T10:04:00Z', now), 'in 4m')
  assert.equal(formatRelativeOrFuture('2026-12-12T12:30:00Z', now), 'in 2h 30m')
  assert.equal(formatRelativeOrFuture('2026-12-11T10:00:00Z', now), '1d ago')
})
