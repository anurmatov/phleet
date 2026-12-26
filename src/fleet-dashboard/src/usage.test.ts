// Run with `npm test` (node --test, Node ≥ 22.18 strips the types). Type-checked by `tsc -b`.
import { test } from 'node:test'
import assert from 'node:assert/strict'
import {
  DEFAULT_USAGE_FILTERS, aggregateModelUsage, allMatchingUsage, chartSeries, coverageState, coverageText, formatTurnDuration, formatValue, parseUsageSummary,
  turnDetails, usageAxisTicks, usageFailure, usageQuery, usageRange, utcHourLabel, valueLabel,
} from './usage.ts'
import type { UsageGroup, UsageSummary, UsageTopTurn } from './usage.ts'

const NOW = new Date('2026-01-05T10:30:15.123Z')

function group(over: Partial<UsageGroup> = {}): UsageGroup {
  return {
    agent: 'agent-a', provider: 'claude', model: 'model-x',
    reported_value: '150', eligible_turns: 3, measured_turns: 2, reset_excluded: 1,
    buckets: [], ...over,
  }
}

function summary(over: Partial<UsageSummary> = {}): UsageSummary {
  return {
    from: '2026-01-04T10:30:15.123Z', to: '2026-01-05T10:30:15.123Z', metric: 'output_tokens', bucket_seconds: 3600,
    matched_groups: 1, groups_shown: 1, truncated: false, groups: [group()], ...over,
  }
}

test('the request is UTC with milliseconds, a day or a week, and only sends filters that are set', () => {
  assert.deepEqual(usageRange('24h', NOW), { from: '2026-01-04T10:30:15.123Z', to: '2026-01-05T10:30:15.123Z' })
  assert.equal(usageRange('7d', NOW).from, '2025-12-29T10:30:15.123Z')

  const query = new URLSearchParams(usageQuery({ ...DEFAULT_USAGE_FILTERS, agent: '  agent-a ', model: '' }, NOW))
  assert.deepEqual([...query.keys()], ['from', 'to', 'metric', 'agent'])
  assert.equal(query.get('metric'), 'output_tokens')
  assert.equal(query.get('agent'), 'agent-a')
})

test('a response must have the contract shape; anything else is not data', () => {
  assert.ok(parseUsageSummary(summary()))
  assert.equal(parseUsageSummary(null), null)
  assert.equal(parseUsageSummary({ ...summary(), groups: 'x' }), null)
  assert.equal(parseUsageSummary(summary({ groups: [group({ reported_value: 12 as unknown as string })] })), null)
  assert.equal(parseUsageSummary(summary({ groups: [group({ reported_value: '-1' })] })), null)
  assert.equal(parseUsageSummary(summary({ groups: [group({ measured_turns: 1.5 })] })), null)
  assert.equal(parseUsageSummary(summary({ groups: [group({ buckets: [{ reported_value: '1', eligible_turns: 1, measured_turns: 1, reset_excluded: 0 } as never] })] })), null)
})

test('top turns preserve omitted and empty arrays, exact values, and nullable details', () => {
  const turn: UsageTopTurn = {
    turn_id: 'turn-1', turn_started_at: NOW.toISOString(), reported_value: '12345678901234567890',
    duration_ms: 128_000, num_turns: 2, workflow_id: 'workflow/1', input_tokens: '1000',
    output_tokens: null, cache_read_tokens: '0', cache_creation_tokens: null, cost_usd: '0.00400',
  }
  assert.equal(parseUsageSummary(summary())?.groups[0].top_turns, undefined)
  assert.deepEqual(parseUsageSummary(summary({ groups: [group({ top_turns: [] })] }))?.groups[0].top_turns, [])
  const withTurns = (top_turns: unknown) => parseUsageSummary(summary({ groups: [{ ...group(), top_turns } as UsageGroup] }))
  assert.deepEqual(withTurns([turn])?.groups[0].top_turns, [turn])
  assert.equal(withTurns(null), null)
  assert.equal(withTurns([null]), null)
  for (const bad of [
    { reported_value: 5 }, { turn_started_at: 'invalid' }, { duration_ms: -1 }, { num_turns: 1.5 },
    { cache_read_tokens: 0 }, { workflow_id: 9 },
  ]) assert.equal(withTurns([{ ...turn, ...bad }]), null)
  assert.equal(turnDetails(turn), '2m 08s · 1,000 in · 0 cache read · $0.00400')
  assert.equal(turnDetails({ ...turn, duration_ms: null, input_tokens: null, cache_read_tokens: null, cost_usd: null }), '')
})

test('turn durations stay compact and carry rounded seconds into minutes', () => {
  assert.equal(formatTurnDuration(0), '0s')
  assert.equal(formatTurnDuration(12_440), '12.4s')
  assert.equal(formatTurnDuration(59_980), '1m 00s')
  assert.equal(formatTurnDuration(128_000), '2m 08s')
})

test('the orchestrator names disabled and misconfigured; every other failure is unavailable', () => {
  assert.equal(usageFailure(503, { error: 'usage_disabled' }), 'disabled')
  assert.equal(usageFailure(503, { error: 'usage_not_configured' }), 'not_configured')
  assert.equal(usageFailure(503, { error: 'usage_unavailable' }), 'unavailable')
  assert.equal(usageFailure(502, null), 'unavailable')
  assert.equal(usageFailure(401, { error: 'usage_disabled' }), 'unavailable')
})

test('null is not reported, a reported zero stays zero, and a partial value is labelled a subtotal', () => {
  assert.equal(formatValue(null, 'output_tokens'), 'not reported')
  assert.equal(formatValue('0', 'output_tokens'), '0')
  assert.equal(formatValue('1234567', 'output_tokens'), '1,234,567')
  assert.equal(formatValue('1234.30000001', 'cost_usd'), '$1,234.30000001')

  assert.equal(valueLabel(group({ reported_value: '0', eligible_turns: 1, measured_turns: 1 }), 'output_tokens'), '0')
  assert.equal(valueLabel(group(), 'output_tokens'), '150 (subtotal)')
  assert.equal(valueLabel(group({ reported_value: null, measured_turns: 0 }), 'output_tokens'), 'not reported')
  assert.equal(valueLabel(group({ reported_value: null, eligible_turns: 0, measured_turns: 0 }), 'output_tokens'), 'reset turns only')
})

test('coverage names measured, eligible and reset turns', () => {
  assert.equal(coverageState(group()), 'partial')
  assert.equal(coverageState(group({ measured_turns: 3 })), 'measured')
  assert.equal(coverageState(group({ measured_turns: 0 })), 'not_reported')
  assert.equal(coverageState(group({ eligible_turns: 0, measured_turns: 0 })), 'reset_only')
  assert.equal(coverageText(group()), '2 of 3 turns reported · 1 turn reset, excluded')
  assert.equal(coverageText(group({ eligible_turns: 1, measured_turns: 1, reset_excluded: 0 })), '1 of 1 turn reported')
})

test('the chart has one slot per hour and breaks the line at unknown or empty hours', () => {
  const g = group({
    buckets: [
      { start: '2026-01-05T08:00:00Z', reported_value: '10', eligible_turns: 1, measured_turns: 1, reset_excluded: 0 },
      { start: '2026-01-05T09:00:00Z', reported_value: '30', eligible_turns: 1, measured_turns: 1, reset_excluded: 0 },
      { start: '2026-01-05T10:00:00Z', reported_value: null, eligible_turns: 1, measured_turns: 0, reset_excluded: 0 },
    ],
  })

  const series = chartSeries(g, '2026-01-05T06:30:00.000Z', '2026-01-05T10:30:00.000Z')

  assert.equal(series.slots, 5)   // 06:00 … 10:00
  assert.deepEqual(series.points.map(p => p.value), [null, null, 10, 30, null])
  assert.equal(series.segments.length, 1)
  assert.deepEqual(series.segments[0].map(p => p.raw), ['10', '30'])
  assert.equal(series.maxRaw, '30')
})

test('a week starting mid-hour is 169 slots, never more', () => {
  const series = chartSeries(group(), '2026-01-05T10:30:00.000Z', '2026-01-12T10:30:00.000Z')
  assert.equal(series.slots, 169)
  assert.equal(series.maxRaw, null)
})

test('chart hours stay UTC in a browser east of UTC', () => {
  const previous = process.env.TZ
  process.env.TZ = 'Asia/Bishkek'   // UTC+6, no DST
  try {
    // The zone really is UTC+6 here: a local formatter shows 16:00 for 10:00Z.
    assert.match(new Date('2026-11-15T10:00:00Z').toLocaleTimeString('en-US', { hour: '2-digit', minute: '2-digit', hourCycle: 'h23' }), /16:00/)

    const label = utcHourLabel('2026-11-15T10:00:00Z')
    assert.match(label, /10:00/)
    assert.doesNotMatch(label, /04:00|16:00/)
  } finally {
    if (previous === undefined) delete process.env.TZ
    else process.env.TZ = previous
  }
})

test('model usage sums exact integer subtotals across agents without double-counting turns', () => {
  const input = summary({ metric: 'input_tokens', groups: [
    group({ reported_value: '9007199254740993' }),
    group({ agent: 'agent-b', reported_value: '29', eligible_turns: 2 }),
    group({ agent: 'agent-c', reported_value: '5', eligible_turns: 2 }),
  ] })
  const output = summary({ truncated: true, groups: [
    group({ reported_value: '9007199254740994' }),
    group({ agent: 'agent-b', reported_value: null, measured_turns: 0, eligible_turns: 2 }),
    group({ agent: 'agent-d', reported_value: '7', eligible_turns: 4 }),
  ] })
  assert.deepEqual(aggregateModelUsage(input, output), {
    models: [{ provider: 'claude', profile: null, model: 'model-x', inputTokens: 9007199254741027n, outputTokens: 9007199254741001n, turns: 11, incomplete: true }],
    partial: true,
  })
  assert.equal(aggregateModelUsage({ ...input, truncated: true }, { ...output, truncated: false }).partial, true)
  assert.equal(aggregateModelUsage(input, { ...output, truncated: false }).partial, false)
})

test('model usage preserves unknowns and measured zeros, omits empty/reset-only groups and ranks by output then input', () => {
  const input = summary({ metric: 'input_tokens', groups: [
    group({ model: 'b', reported_value: '10' }),
    group({ model: 'a', reported_value: '10' }),
    group({ model: 'c', reported_value: '11' }),
    group({ provider: 'codex', model: 'a', reported_value: '9999' }),
    group({ model: 'unknown', reported_value: null, measured_turns: 0 }),
    group({ model: 'reset', reported_value: null, measured_turns: 0, eligible_turns: 0 }),
    group({ model: 'empty', reported_value: null, measured_turns: 0, eligible_turns: 0, reset_excluded: 0 }),
  ] })
  const output = summary({ groups: [
    ...['a', 'b', 'c'].map(model => group({ model, reported_value: '11' })),
    group({ model: 'zero', reported_value: '0' }),
  ] })
  const { models } = aggregateModelUsage(input, output)
  assert.deepEqual(models.map(m => [m.provider, m.model, m.inputTokens, m.outputTokens]), [
    ['claude', 'c', 11n, 11n], ['claude', 'a', 10n, 11n], ['claude', 'b', 10n, 11n],
    ['claude', 'zero', null, 0n], ['codex', 'a', 9999n, null], ['claude', 'unknown', null, null],
  ])
})

test('one measured zero across 20 eligible turns is a subtotal; 20 measured zeros are not', () => {
  const zero = group({ reported_value: '0', eligible_turns: 20, measured_turns: 20, reset_excluded: 0 })
  for (const [inputMeasured, outputMeasured, incomplete] of [[1, 20, true], [20, 1, true], [20, 20, false]] as const) {
    const input = summary({ metric: 'input_tokens', groups: [{ ...zero, measured_turns: inputMeasured }] })
    const output = summary({ groups: [{ ...zero, measured_turns: outputMeasured }] })
    const result = aggregateModelUsage(input, output)
    assert.deepEqual(result.models[0], {
      provider: zero.provider, profile: null, model: zero.model, inputTokens: 0n, outputTokens: 0n, turns: 20, incomplete,
    })
    assert.equal(result.partial, false) // Coverage and response truncation are independent.
  }
})

test('All matching sums exact tokens and keeps zero, null, and coverage distinct by UTC hour', () => {
  const first = '2026-01-05T08:00:00Z'
  const second = '2026-01-05T09:00:00Z'
  const third = '2026-01-05T10:00:00Z'
  const measured = { eligible_turns: 1, measured_turns: 1, reset_excluded: 0 }
  const missing = { eligible_turns: 2, measured_turns: 0, reset_excluded: 1 }
  const result = allMatchingUsage(summary({ groups: [
    group({ ...measured, reported_value: '9007199254740993', buckets: [
      { ...measured, start: second, reported_value: '0' },
      { ...measured, start: first, reported_value: '9007199254740993' },
    ] }),
    group({ ...measured, reported_value: '2', buckets: [
      { ...measured, start: '2026-01-05T08:00:00.000Z', reported_value: '2' },
      { ...missing, start: second, reported_value: null },
      { ...missing, start: third, reported_value: null },
    ] }),
  ] }))
  assert.equal(result.reported_value, '9007199254740995')
  assert.deepEqual(result.buckets, [
    { ...measured, eligible_turns: 2, measured_turns: 2, start: new Date(first).toISOString(), reported_value: '9007199254740995' },
    { eligible_turns: 3, measured_turns: 1, reset_excluded: 1, start: new Date(second).toISOString(), reported_value: '0' },
    { ...missing, start: new Date(third).toISOString(), reported_value: null },
  ])
  assert.equal(coverageState(result.buckets[1]), 'partial')
})

test('All matching adds fractional cost exactly and produces a point for a single-bucket range', () => {
  const start = '2026-01-05T10:00:00Z'
  const a = '9007199254740993.10000001'
  const b = '0.02'
  const result = allMatchingUsage(summary({ metric: 'cost_usd', groups: [a, b].map(reported_value => group({
    reported_value, buckets: [{ start, reported_value, eligible_turns: 1, measured_turns: 1, reset_excluded: 0 }],
  })) }))
  assert.equal(result.reported_value, '9007199254740993.12000001')
  const series = chartSeries(result, start, '2026-01-05T10:30:00Z')
  assert.equal(series.slots, 1)
  assert.equal(series.segments[0][0].raw, result.reported_value)
  assert.equal(allMatchingUsage(summary({ groups: [group({ reported_value: null, measured_turns: 0 })] })).reported_value, null)
})

test('Y-axis ticks round up to readable values and include a nondegenerate zero baseline', () => {
  assert.deepEqual(usageAxisTicks(0), [0, 0.5, 1])
  assert.deepEqual(usageAxisTicks(150), [0, 100, 200])
  assert.deepEqual(usageAxisTicks(2200), [0, 1250, 2500])
  assert.deepEqual(usageAxisTicks(0.03), [0, 0.025, 0.05])
})

test('#820 24h usage counts toward the credential profile each agent runs on', () => {
  const groups = [
    group({ agent: 'agent-a', provider: 'codex', model: 'gpt-x', reported_value: '100' }),
    group({ agent: 'agent-b', provider: 'codex', model: 'gpt-x', reported_value: '40' }),
  ]
  const input = summary({ metric: 'input_tokens', groups })
  const output = summary({ groups })
  const split = aggregateModelUsage(input, output, agent => agent === 'agent-b' ? 'work' : null).models
  assert.deepEqual(split.map(m => [m.provider, m.profile, m.model, m.outputTokens]), [
    ['codex', null, 'gpt-x', 100n],
    ['codex', 'work', 'gpt-x', 40n],
  ])
  // Without a lookup every agent is on the default login, as before.
  assert.deepEqual(aggregateModelUsage(input, output).models.map(m => [m.profile, m.outputTokens]), [[null, 140n]])
})
