import { test } from 'node:test'
import assert from 'node:assert/strict'
import { existsSync, readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import { resolve } from 'node:path'
import {
  PATH_DEFAULT,
  PATH_FOREACH_STEP,
  PATH_NOTIFY_STEP,
  type AnyStep,
} from './components/WorkflowEditor/editorTypes.ts'
import {
  buildNodeMap,
  cloneStepWithNewIds,
  deserializeStep,
  ensureIds,
  formatStepPath,
  getStepAtPath,
  insertStepAtPath,
  moveStep,
  removeStepAtPath,
  serializeStep,
  updateStepAtPath,
  wrapStepInContainer,
} from './components/WorkflowEditor/treeUtils.ts'
import { makeStep } from './components/WorkflowEditor/stepDefaults.ts'
import { validateDefinitionJson, validateTree } from './components/WorkflowEditor/validation.ts'
import {
  collectCollapsibleIds,
  computeInitialCollapsed,
  treeToFlow,
} from './components/WorkflowEditor/treeToFlow.ts'
import { computeExecutionOverlay } from './components/WorkflowEditor/executionOverlay.ts'
import type { WorkflowEvent, WorkflowSummary } from './types.ts'

interface SeedFile {
  workflowDefinitions?: Array<{ name: string; definition: string | Record<string, unknown> }>
}

function loadSeedWorkflows(): Array<{ name: string; rawJson: string }> {
  const fromModule = fileURLToPath(new URL('../../../seed.example.json', import.meta.url))
  const seedPath = existsSync(fromModule)
    ? fromModule
    : resolve(process.cwd(), '../../seed.example.json')
  const seed = JSON.parse(readFileSync(seedPath, 'utf8')) as SeedFile
  return (seed.workflowDefinitions ?? []).map(wf => ({
    name: wf.name,
    rawJson: typeof wf.definition === 'string' ? wf.definition : JSON.stringify(wf.definition),
  }))
}

test('all seeded UWE workflows round-trip losslessly, validate cleanly, and lay out in LR and TB', () => {
  const workflows = loadSeedWorkflows()
  assert.ok(workflows.length >= 6, 'expected seeded workflow definitions in seed.example.json')

  for (const { name, rawJson } of workflows) {
    const parsed = deserializeStep(rawJson)
    const serialized = serializeStep(parsed)

    assert.deepEqual(
      JSON.parse(serialized),
      JSON.parse(rawJson),
      `${name}: deserializeStep -> serializeStep must be lossless`,
    )

    const errors = validateTree(parsed)
    const blocking = errors.filter(e => e.blocking)
    assert.deepEqual(
      blocking,
      [],
      `${name}: expected zero blocking validation errors, got ${JSON.stringify(blocking)}`,
    )

    for (const direction of ['LR', 'TB'] as const) {
      const { nodes, edges } = treeToFlow(parsed, {
        direction,
        selectedPath: [],
        collapsedIds: new Set(),
        errors,
      })

      const ids = new Set<string>()
      for (const n of nodes) {
        assert.ok(!ids.has(n.id), `${name} (${direction}): duplicate node id ${n.id}`)
        ids.add(n.id)
        assert.ok(Number.isFinite(n.position.x), `${name} (${direction}): non-finite x on ${n.id}`)
        assert.ok(Number.isFinite(n.position.y), `${name} (${direction}): non-finite y on ${n.id}`)
      }

      for (const e of edges) {
        assert.ok(ids.has(e.source), `${name} (${direction}): missing edge source ${e.source}`)
        assert.ok(ids.has(e.target), `${name} (${direction}): missing edge target ${e.target}`)
      }

      const start = nodes.find(n => n.id === '__start__')
      const done = nodes.find(n => n.id === '__done__')
      assert.ok(start && done, `${name}: Start and Done nodes required`)
      if (direction === 'LR') {
        assert.ok(done.position.x > start.position.x, `${name} LR: Done must sit right of Start`)
      } else {
        assert.ok(done.position.y > start.position.y, `${name} TB: Done must sit below Start`)
      }
    }
  }
})

test('nested special paths (branch.default, parallel.forEach.step, wait_for_signal.notifyStep) are addressable and editable', () => {
  const root = ensureIds({
    type: 'sequence',
    steps: [
      {
        type: 'branch',
        on: '{{vars.verdict}}',
        cases: { ok: { type: 'noop' } },
        default: { type: 'fail', message: 'unexpected' },
      },
      {
        type: 'parallel',
        forEach: '{{vars.items}}',
        itemVar: 'item',
        step: { type: 'delegate', target: 'agent1', instruction: 'handle {{vars.item}}' },
      },
      {
        type: 'wait_for_signal',
        signalName: 'approval',
        phase: 'review',
        notifyStep: { type: 'delegate', target: 'agent2', instruction: 'please review' },
      },
    ],
  })

  // Read
  assert.equal(getStepAtPath(root, [0, PATH_DEFAULT])?.type, 'fail')
  assert.equal(getStepAtPath(root, [1, PATH_FOREACH_STEP])?.target, 'agent1')
  assert.equal(getStepAtPath(root, [2, PATH_NOTIFY_STEP])?.target, 'agent2')

  // Format paths identically to validation.ts
  assert.equal(formatStepPath([0, PATH_DEFAULT]), 'root.steps[0].default')
  assert.equal(formatStepPath([1, PATH_FOREACH_STEP]), 'root.steps[1].step')
  assert.equal(formatStepPath([2, PATH_NOTIFY_STEP]), 'root.steps[2].notifyStep')

  // Update each special slot
  let updated = updateStepAtPath(root, [0, PATH_DEFAULT], s => ({ ...s, message: 'updated fail' }))
  updated = updateStepAtPath(updated, [1, PATH_FOREACH_STEP], s => ({ ...s, target: 'agent3' }))
  updated = updateStepAtPath(updated, [2, PATH_NOTIFY_STEP], s => ({ ...s, target: 'agent4' }))

  assert.equal(getStepAtPath(updated, [0, PATH_DEFAULT])?.message, 'updated fail')
  assert.equal(getStepAtPath(updated, [1, PATH_FOREACH_STEP])?.target, 'agent3')
  assert.equal(getStepAtPath(updated, [2, PATH_NOTIFY_STEP])?.target, 'agent4')

  // buildNodeMap indexes all nested special slots
  const map = buildNodeMap(updated)
  assert.ok(map.has(updated.steps![0].default!._id!))
  assert.ok(map.has(updated.steps![1].step!._id!))
  assert.ok(map.has(updated.steps![2].notifyStep!._id!))

  // Remove each special slot cleanly
  let trimmed = removeStepAtPath(updated, [0, PATH_DEFAULT])
  trimmed = removeStepAtPath(trimmed, [1, PATH_FOREACH_STEP])
  trimmed = removeStepAtPath(trimmed, [2, PATH_NOTIFY_STEP])
  assert.equal(trimmed.steps![0].default, undefined)
  assert.equal(trimmed.steps![1].step, undefined)
  assert.equal(trimmed.steps![2].notifyStep, undefined)
})

test('wrapStepInContainer, cloneStepWithNewIds, insertStepAtPath, and moveStep preserve valid trees', () => {
  const root = ensureIds({
    type: 'sequence',
    steps: [
      { type: 'delegate', name: 'first', target: 'agent1', instruction: 'do 1' },
      { type: 'delegate', name: 'second', target: 'agent2', instruction: 'do 2' },
    ],
  })

  const cloned = cloneStepWithNewIds(root.steps![0])
  assert.notEqual(cloned._id, root.steps![0]._id)
  assert.equal(cloned.name, 'first')

  const inserted = insertStepAtPath(root, [], 1, makeStep('sleep'))
  assert.equal(inserted.steps!.length, 3)
  assert.equal(inserted.steps![1].type, 'sleep')

  const moved = moveStep(inserted, [2], [], 0)
  assert.equal(moved.steps![0].name, 'second')
  assert.equal(moved.steps![1].name, 'first')

  const { root: wrapped, containerPath } = wrapStepInContainer(moved, [0], 'loop')
  assert.deepEqual(containerPath, [0])
  assert.equal(wrapped.steps![0].type, 'loop')
  assert.equal(wrapped.steps![0].steps![0].name, 'second')
})

test('validation catches fail, signal_workflow, sleep, and nested slot errors', () => {
  const badJson = JSON.stringify({
    type: 'sequence',
    steps: [
      { type: 'fail', message: '' },
      { type: 'signal_workflow', workflowId: '', signalName: '' },
      { type: 'sleep', seconds: 0 },
      {
        type: 'wait_for_signal',
        signalName: 'gate',
        notifyStep: { type: 'delegate', target: '', instruction: '' },
      },
    ],
  })

  const errs = validateDefinitionJson(badJson).filter(e => e.blocking)
  assert.ok(errs.some(e => e.pathStr === 'root.steps[0]' && e.message.includes('message')))
  assert.ok(errs.some(e => e.pathStr === 'root.steps[1]' && e.message.includes('workflowId')))
  assert.ok(errs.some(e => e.pathStr === 'root.steps[1]' && e.message.includes('signalName')))
  assert.ok(errs.some(e => e.pathStr === 'root.steps[2]' && e.message.includes('seconds')))
  assert.ok(errs.some(e => e.pathStr === 'root.steps[3].notifyStep' && e.message.includes('target')))
})

test('treeToFlow supports inline insert targets, search matching, and container collapsing', () => {
  const root = ensureIds({
    type: 'sequence',
    steps: [
      { type: 'delegate', name: 'draft_plan', target: 'agent1', instruction: 'write plan' },
      {
        type: 'loop',
        name: 'review_loop',
        maxIterations: 3,
        steps: [
          { type: 'delegate', name: 'review_pr', target: 'agent2', instruction: 'review' },
          { type: 'wait_for_signal', name: 'human_gate', signalName: 'approval', phase: 'review' },
        ],
      },
    ],
  })

  const expanded = treeToFlow(root, {
    direction: 'LR',
    selectedPath: [0],
    collapsedIds: new Set(),
    searchQuery: 'review_pr',
  })

  assert.equal(expanded.matchedIds.length, 1)
  assert.equal(expanded.matchedIds[0], root.steps![1].steps![0]._id)

  // Sequential edges carry insertTarget metadata in edit mode
  const insertableEdges = expanded.edges.filter(e => e.data?.insertTarget)
  assert.ok(insertableEdges.length >= 3)

  // Collapsing the loop hides its children and shrinks node count
  const loopId = root.steps![1]._id!
  const collapsed = treeToFlow(root, {
    direction: 'LR',
    selectedPath: [],
    collapsedIds: new Set([loopId]),
  })
  assert.ok(collapsed.nodes.length < expanded.nodes.length)
  assert.equal(
    collapsed.nodes.find(n => n.id === loopId)?.type,
    'stepNode',
    'collapsed loop renders as a single summary stepNode',
  )

  // collectCollapsibleIds finds the loop
  assert.ok(collectCollapsibleIds(root).has(loopId))
})

test('execution overlay maps running activities, waiting gates, failures, and preserves focus path on auto-collapse', () => {
  const root = ensureIds({
    type: 'sequence',
    steps: [
      { type: 'set_attribute', name: 'enter_design', attributes: { Phase: 'design' } },
      { type: 'delegate', name: 'draft_design', target: 'agent1', instruction: 'draft' },
      {
        type: 'wait_for_signal',
        name: 'design_gate',
        signalName: 'design-decision',
        phase: 'design-review',
        notifyStep: { type: 'delegate', name: 'notify_design', target: 'agent2', instruction: 'notify' },
      },
      { type: 'delegate', name: 'implement', target: 'agent1', instruction: 'build' },
      { type: 'fail', name: 'abort', message: 'Design rejected explicitly' },
    ],
  })

  const wf: WorkflowSummary = {
    workflowId: 'wf-design-42',
    runId: 'run-1',
    workflowType: 'TestWorkflow',
    namespace: 'fleet',
    taskQueue: 'fleet',
    status: 'Running',
    startTime: '2026-12-13T10:00:00Z',
    closeTime: null,
    issueNumber: 42,
    prNumber: null,
    repo: 'org/repo',
    docPrs: null,
    phase: 'design-review',
    gateRef: null,
  }

  const history: WorkflowEvent[] = [
    {
      eventId: 1,
      eventType: 'WorkflowStarted',
      timestamp: '2026-12-13T10:00:00Z',
      activityType: null,
      agent: null,
      inputSummary: '{}',
      outputSummary: null,
      failureMessage: null,
      signalName: null,
    },
    {
      eventId: 5,
      eventType: 'ActivityScheduled',
      timestamp: '2026-12-13T10:00:05Z',
      activityType: 'DelegateToAgent',
      agent: 'agent1',
      inputSummary: '["agent1","draft","wf-design-42/draft_design",true,3]',
      outputSummary: null,
      failureMessage: null,
      signalName: null,
    },
    {
      eventId: 6,
      eventType: 'ActivityCompleted',
      timestamp: '2026-12-13T10:01:00Z',
      activityType: 'DelegateToAgent',
      agent: 'agent1',
      inputSummary: '["agent1","draft","wf-design-42/draft_design",true,3]',
      outputSummary: '{"status":"completed"}',
      failureMessage: null,
      signalName: null,
    },
    {
      eventId: 7,
      eventType: 'ActivityScheduled',
      timestamp: '2026-12-13T10:01:05Z',
      activityType: 'DelegateToAgent',
      agent: 'agent2',
      inputSummary: '["agent2","notify","wf-design-42/notify_design",true,3]',
      outputSummary: null,
      failureMessage: null,
      signalName: null,
    },
    {
      eventId: 8,
      eventType: 'ActivityCompleted',
      timestamp: '2026-12-13T10:01:10Z',
      activityType: 'DelegateToAgent',
      agent: 'agent2',
      inputSummary: '["agent2","notify","wf-design-42/notify_design",true,3]',
      outputSummary: '{"status":"completed"}',
      failureMessage: null,
      signalName: null,
    },
  ]

  const overlay = computeExecutionOverlay(root, wf, history)
  assert.equal(overlay.byNodeId.get(root.steps![1]._id!)?.status, 'completed')
  assert.equal(overlay.byNodeId.get(root.steps![2].notifyStep!._id!)?.status, 'completed')
  assert.equal(overlay.byNodeId.get(root.steps![2]._id!)?.status, 'waiting')
  assert.equal(overlay.byNodeId.get(root.steps![3]._id!), undefined)
  assert.equal(overlay.focusNodeId, root.steps![2]._id)
  assert.equal(overlay.counts.waiting, 1)

  // Large workflow auto-collapse keeps focus ancestors open
  const bigSteps: AnyStep[] = Array.from({ length: 45 }, (_, i) => ({
    type: 'delegate',
    name: `step_${i}`,
    target: 'agent1',
    instruction: 'work',
  }))
  const bigRoot = ensureIds({
    type: 'sequence',
    steps: [
      {
        type: 'loop',
        maxIterations: 2,
        steps: [
          {
            type: 'sequence',
            steps: [
              {
                type: 'sequence',
                name: 'deep_target',
                steps: [{ type: 'delegate', name: 'active_deep', target: 'agent1', instruction: 'now' }],
              },
              {
                type: 'sequence',
                name: 'deep_other',
                steps: bigSteps,
              },
            ],
          },
        ],
      },
    ],
  })
  const bigOverlay = computeExecutionOverlay(
    bigRoot,
    { ...wf, workflowId: 'wf-big', phase: null },
    [
      {
        eventId: 10,
        eventType: 'ActivityScheduled',
        timestamp: '2026-12-13T10:02:00Z',
        activityType: 'DelegateToAgent',
        agent: 'agent1',
        inputSummary: '["agent1","now","wf-big/active_deep",true,3]',
        outputSummary: null,
        failureMessage: null,
        signalName: null,
      },
    ],
  )
  const initialCollapsed = computeInitialCollapsed(bigRoot, bigOverlay)
  const deepTargetId = bigRoot.steps![0].steps![0].steps![0]._id!
  const deepOtherId = bigRoot.steps![0].steps![0].steps![1]._id!
  assert.equal(initialCollapsed.has(deepTargetId), false, 'ancestor of running step must stay expanded')
  assert.equal(initialCollapsed.has(deepOtherId), true, 'deep inactive subtree should auto-collapse')
})
