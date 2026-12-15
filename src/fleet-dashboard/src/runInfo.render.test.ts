import { test } from 'node:test'
import assert from 'node:assert/strict'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { createServer } from 'vite'
import { fileURLToPath } from 'node:url'
import { readWorkflowStart } from './components/WorkflowEditor/runInspection.ts'
import type { WorkflowEvent, WorkflowSummary } from './types.ts'

test('Run info displays readable truncated payloads and start delays', async () => {
  const server = await createServer({ root: fileURLToPath(new URL('..', import.meta.url)), configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null }, appType: 'custom' })
  try {
    const { RunInfo } = await server.ssrLoadModule('/src/components/WorkflowHistoryPanel.tsx')
    const timestamp = '2026-12-14T10:00:00Z'
    const run = { workflowId: 'wf', status: 'Running' } as WorkflowSummary
    for (const [seconds, expected] of [[45, '45s'], [420, '7m'], [8100, '2h 15m'], [238155, '2d 18h 9m']] as const) {
      const started: WorkflowEvent = {
        eventId: 1, eventType: 'WorkflowStarted', timestamp,
        activityType: null, agent: null, outputSummary: null, signalName: null, failureMessage: null,
        startDelaySeconds: seconds, inputSummary: '{"TaskDescription":"\\u0416\\u6f22…',
      }
      const start = readWorkflowStart([started], timestamp)
      const html = renderToStaticMarkup(createElement(RunInfo, { run, start, loading: false, error: null }))
      assert.ok(html.includes(`<dt>Start delay</dt><dd>${expected}</dd>`))
      assert.match(html, /<pre class="wf-ev-payload">.*Ж漢…<\/pre>/)
    }
  } finally {
    await server.close()
  }
})
