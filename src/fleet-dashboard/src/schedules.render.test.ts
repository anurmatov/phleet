// Run with `npm test` (node --test, Node ≥ 22.18 strips the types). Type-checked by `tsc -b`.
import { test } from 'node:test'
import assert from 'node:assert/strict'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { createServer } from 'vite'
import { fileURLToPath } from 'node:url'
import type { ScheduleDetail } from './types.ts'

const detail: ScheduleDetail = {
  scheduleId: 'agent:agent1:weekday-check', namespace: 'fleet', workflowType: 'TaskDelegationWorkflow',
  cronExpression: '30 9 * * 1-5', cronExpressions: ['30 9 * * 1-5'], intervals: [], timeZone: 'Asia/Tokyo',
  paused: false, memo: 'weekday check', owner: 'agent1', taskQueue: 'queue1',
  recurring: false, limitedActions: true, remainingActions: 3, overlapPolicy: 'Skip', numActions: 7,
  createdAt: '2026-12-01T00:00:00Z', lastUpdatedAt: null,
  nextRunTime: '2026-12-14T00:30:00Z', nextRunTimes: ['2026-12-14T00:30:00Z', '2026-12-15T00:30:00Z'],
  lastRunTime: '2026-12-11T00:30:00Z', lastRunWorkflowId: 'TaskDelegationWorkflow-run-1', recentActions: [],
  input: { TargetAgent: 'agent1', TaskDescription: 'Check the queue.\nReport <anything> stuck.', Priority: 2 },
  inputError: null,
}

test('the detail shows the metadata, the instruction as text and the rest of the input as JSON', async () => {
  const server = await createServer({ root: fileURLToPath(new URL('..', import.meta.url)), configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null }, appType: 'custom' })
  try {
    const { default: ScheduleDetailPanel } = await server.ssrLoadModule('/src/components/ScheduleDetailPanel.tsx')
    const html = renderToStaticMarkup(createElement(ScheduleDetailPanel, { detail }))
    const item = (label: string, value: string) =>
      assert.match(html, new RegExp(`<span class="row-detail-label">${label}</span><div class="row-detail-value">${value}`))

    item('owner', 'agent1')
    item('target agent', 'agent1')
    item('task queue', '<span class="mono">queue1</span>')
    item('time zone', 'Asia/Tokyo')
    item('overlap', 'Skip')
    item('runs', '7 · 3 remaining')
    item('last workflow', '<span class="mono">TaskDelegationWorkflow-run-1</span>')
    // One line per next run time (relative time · local time).
    assert.match(html, /next runs<\/span><div class="row-detail-value"><div>[^<]+ · [^<]+<\/div><div>[^<]+ · [^<]+<\/div><\/div>/)
    // The instruction is text: its line break kept for pre-wrap, its markup escaped.
    assert.match(html, /<div class="sched-instruction">Check the queue\.\nReport &lt;anything&gt; stuck\.<\/div>/)
    // Only what is not the instruction or the target is shown as JSON.
    assert.match(html, /<pre class="sched-input">\{\n {2}&quot;Priority&quot;: 2\n\}<\/pre>/)
    assert.equal(html.includes('TaskDescription'), false)

    const undecodable = renderToStaticMarkup(createElement(ScheduleDetailPanel, {
      detail: { ...detail, input: null, inputError: "The input could not be decoded as JSON (encoding 'binary/plain')." },
    }))
    assert.match(undecodable, /could not be decoded as JSON \(encoding &#x27;binary\/plain&#x27;\)/)
    assert.equal(undecodable.includes('sched-input'), false)
    assert.equal(undecodable.includes('sched-instruction'), false)
  } finally {
    await server.close()
  }
})
