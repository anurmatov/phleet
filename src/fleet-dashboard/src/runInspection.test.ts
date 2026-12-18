import { test } from 'node:test'
import assert from 'node:assert/strict'
import { previewRunInput, previewRunStep, readWorkflowStart, runSelection } from './components/WorkflowEditor/runInspection.ts'
import { computeExecutionOverlay } from './components/WorkflowEditor/executionOverlay.ts'
import { treeToFlow } from './components/WorkflowEditor/treeToFlow.ts'
import type { AnyStep } from './components/WorkflowEditor/editorTypes.ts'
import type { WorkflowEvent, WorkflowSummary } from './types.ts'

const timestamp = '2026-12-14T10:00:00Z'
const started: WorkflowEvent = {
  eventId: 1, eventType: 'WorkflowStarted', timestamp,
  activityType: null, agent: null, outputSummary: null, signalName: null, failureMessage: null,
  startDelaySeconds: 120,
  inputSummary: JSON.stringify({ TargetAgent: 'agent1', TaskDescription: 'First line\nSecond line', IssueNumber: 42 }),
}
const step: AnyStep = { _id: 'step', type: 'delegate', target: '{{input.TargetAgent}}', instruction: '{{input.TaskDescription}}' }

test('reads the delayed start and preserves multiline workflow inputs', () => {
  const info = readWorkflowStart([started], '')
  assert.equal(info.startedAt, timestamp)
  assert.equal(info.delaySeconds, 120)
  assert.equal(info.scheduledAt?.toISOString(), '2026-12-14T10:02:00.000Z')
  assert.equal(info.inputs?.TaskDescription, 'First line\nSecond line')
  assert.equal(readWorkflowStart([{ ...started, startDelaySeconds: 0 }], '').scheduledAt, null)
})

test('keeps truncated and non-object inputs as raw text instead of substituting them', () => {
  for (const inputSummary of ['{"TaskDescription":"First…', '{"one":1}\n{"two":2}', '"literal text"', '[1,2]']) {
    const info = readWorkflowStart([{ ...started, inputSummary }], '')
    assert.equal(info.inputs, null)
    assert.equal(info.raw, inputSummary)
  }
})

test('pending previews resolve literal inputs only, without mutating the definition', () => {
  const { inputs } = readWorkflowStart([started], '')
  const preview = previewRunStep(step, inputs)
  assert.equal(preview.target, 'agent1')
  assert.equal(preview.instruction, 'First line\nSecond line')
  assert.equal(step.target, '{{input.TargetAgent}}')
  assert.equal(previewRunInput('Issue {{ input.IssueNumber }} {{input.unknown}} {{input.toString}} {{input.IssueNumber | default: 0}}', inputs),
    'Issue 42 {{input.unknown}} {{input.toString}} {{input.IssueNumber | default: 0}}')
  assert.equal(previewRunInput('{{input.Name}}', { Name: '{{input.Other}}', Other: 'other' }), '{{input.Other}}')
})

test('defaults to Start when no steps ran and keeps editor nodes unchanged', () => {
  const wf = { workflowId: 'wf', status: 'Running', startTime: timestamp } as WorkflowSummary
  const overlay = computeExecutionOverlay(step, wf, [started])
  assert.equal(runSelection(null, overlay.focusPath), 'start')
  assert.deepEqual(runSelection(null, []), []) // root step is distinct from Start
  assert.deepEqual(runSelection([0], null), [0])
  assert.equal(runSelection('start', [0]), 'start')

  const opts = { direction: 'LR' as const, selectedPath: [], collapsedIds: new Set<string>(),
    execution: overlay, runInputs: readWorkflowStart([started], '').inputs }
  const graph = treeToFlow(step, { ...opts, readonly: true, inspectStart: true, startSelected: true })
  assert.equal(graph.nodes.find(n => n.id === '__start__')?.data.selected, true)
  const node = graph.nodes.find(n => n.id === 'step')
  assert.equal(node?.data.selected, false)
  assert.equal(node?.data.previewSummary, '→ agent1')

  const editor = treeToFlow(step, opts)
  assert.equal(editor.nodes.find(n => n.id === '__start__')?.data.inspectable, false)
  assert.equal(editor.nodes.find(n => n.id === 'step')?.data.previewSummary, undefined)
})

test('#812 previews input tokens inside args, task queue and namespace without mutating the step', () => {
  const start: AnyStep = {
    _id: 'start', type: 'fire_and_forget', workflowType: 'ReviewWorkflow',
    taskQueue: '{{input.Queue}}', namespace: '{{input.Ns}}',
    args: { Prompt: 'Review {{input.Pr}} for {{vars.owner}}', Nested: { Ids: ['{{input.Pr}}', 7] }, Count: 3 },
  }
  const snapshot = structuredClone(start)
  const preview = previewRunStep(start, { Queue: 'queue1', Ns: 'ns1', Pr: 42 })
  assert.equal(preview.taskQueue, 'queue1')
  assert.equal(preview.namespace, 'ns1')
  assert.deepEqual(preview.args, { Prompt: 'Review 42 for {{vars.owner}}', Nested: { Ids: ['42', 7] }, Count: 3 })
  assert.deepEqual(start, snapshot)
  assert.equal(previewRunStep(start, null), start)
})
