import { test } from 'node:test'
import assert from 'node:assert/strict'
import { existsSync, readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import { resolve } from 'node:path'
import {
  STEP_TYPES,
  PATH_DEFAULT,
  PATH_FOREACH_STEP,
  PATH_NOTIFY_STEP,
  type AnyStep,
} from './components/WorkflowEditor/editorTypes.ts'
import {
  buildNodeMap,
  cloneStepWithNewIds,
  deserializeStep,
  dropStepIntoFrame,
  ensureIds,
  formatStepPath,
  getStepAtPath,
  insertStepAtPath,
  kvRowsToPayload,
  moveStep,
  payloadToKvRows,
  removeStepAtPath,
  serializeStep,
  setParallelForEach,
  updateStepAtPath,
  wrapStepInContainer,
} from './components/WorkflowEditor/treeUtils.ts'
import { makeStep } from './components/WorkflowEditor/stepDefaults.ts'
import { saveBlocker, validateDefinitionJson, validateTree } from './components/WorkflowEditor/validation.ts'
import {
  collectCollapsibleIds,
  computeInitialCollapsed,
  isPlainNoop,
  treeToFlow,
} from './components/WorkflowEditor/treeToFlow.ts'
import { computeExecutionOverlay, definitionChangedSinceRun, type ExecutionOverlayResult } from './components/WorkflowEditor/executionOverlay.ts'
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
        // Without a size on every rebuild, React Flow hides the node until it measures it again.
        assert.ok(n.measured?.width && n.measured.height, `${name} (${direction}): no measured size on ${n.id}`)
        assert.deepEqual(n.measured, n.style, `${name} (${direction}): measured size differs from the layout on ${n.id}`)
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

// ── Review regressions ──────────────────────────────────────────────────────────────────────────

const RUN: WorkflowSummary = {
  workflowId: 'wf-1',
  runId: 'run-1',
  workflowType: 'TestWorkflow',
  namespace: 'fleet',
  taskQueue: 'fleet',
  status: 'Running',
  startTime: '2026-12-13T10:00:00Z',
  closeTime: null,
  issueNumber: null,
  prNumber: null,
  repo: null,
  docPrs: null,
  phase: null,
  gateRef: null,
}

function ev(over: Partial<WorkflowEvent> & Pick<WorkflowEvent, 'eventId' | 'eventType'>): WorkflowEvent {
  return {
    timestamp: '2026-12-13T10:00:00Z',
    activityType: null,
    agent: null,
    inputSummary: null,
    outputSummary: null,
    failureMessage: null,
    signalName: null,
    ...over,
  }
}

const delegateInput = (agent: string, name: string) => `["${agent}","work","wf-1/${name}",true,3]`

test('#1 editing one signal_workflow payload field keeps its typed siblings', () => {
  const payload = { flag: true, count: 3, ratio: 0.5, nested: { a: [1, 2] }, list: ['x'], none: null, text: 'hello' }
  const rows = payloadToKvRows(payload)
  assert.deepEqual(rows.map(r => r.value), ['true', '3', '0.5', '{"a":[1,2]}', '["x"]', 'null', 'hello'])

  const edited = rows.map(r => (r.key === 'text' ? { ...r, value: 'bye {{vars.x}}' } : r))
  const next = kvRowsToPayload(edited, payload)
  assert.deepEqual(next, { ...payload, text: 'bye {{vars.x}}' })

  // Through the tree and onto the wire, the untouched values keep their JSON types.
  const root = ensureIds({ type: 'sequence', steps: [{ type: 'signal_workflow', workflowId: 'w', signalName: 's', payload }] })
  const updated = updateStepAtPath(root, [0], s => ({ ...s, payload: kvRowsToPayload(edited, s.payload) }))
  assert.deepEqual(JSON.parse(serializeStep(updated)).steps[0].payload, { ...payload, text: 'bye {{vars.x}}' })

  // A string that happens to read like JSON stays a string; removing every row removes the payload.
  assert.deepEqual(kvRowsToPayload([{ key: 's', value: 'true' }], { s: 'true' }), { s: 'true' })
  assert.equal(kvRowsToPayload([], payload), undefined)
})

test('#2 a notifyStep without "type" opens, edits and saves as a delegate, and the wire stays without it', () => {
  const raw = JSON.stringify({
    type: 'sequence',
    steps: [{
      type: 'wait_for_signal',
      signalName: 'approval',
      notifyStep: { target: 'agent1', instruction: 'please review' },
    }],
  })

  // Validates as the delegate the engine reads it as.
  assert.deepEqual(validateDefinitionJson(raw).filter(e => e.blocking), [])

  // Opens: the editor sees a delegate and draws it.
  const root = deserializeStep(raw)
  const notify = getStepAtPath(root, [0, PATH_NOTIFY_STEP])!
  assert.equal(notify.type, 'delegate')
  const { nodes } = treeToFlow(root, { direction: 'LR', selectedPath: [], collapsedIds: new Set() })
  assert.ok(nodes.some(n => n.id === notify._id))
  assert.deepEqual(validateTree(root).filter(e => e.blocking), [])

  // Unedited, the round trip is lossless.
  assert.deepEqual(JSON.parse(serializeStep(root)), JSON.parse(raw))

  // Edited and saved: the edit lands, still no "type" on the wire, and the saved JSON validates.
  const edited = updateStepAtPath(root, [0, PATH_NOTIFY_STEP], s => ({ ...s, target: 'agent2' }))
  assert.deepEqual(validateTree(edited).filter(e => e.blocking), [])
  const saved = serializeStep(edited)
  assert.deepEqual(JSON.parse(saved).steps[0].notifyStep, { target: 'agent2', instruction: 'please review' })
  assert.deepEqual(validateDefinitionJson(saved).filter(e => e.blocking), [])

  // An explicit "delegate" is kept; any other type in this slot is refused.
  const explicit = JSON.stringify({ type: 'wait_for_signal', signalName: 'a', notifyStep: { type: 'delegate', target: 't', instruction: 'i' } })
  assert.deepEqual(JSON.parse(serializeStep(deserializeStep(explicit))), JSON.parse(explicit))
  const wrong = validateDefinitionJson(JSON.stringify({ type: 'wait_for_signal', signalName: 'a', notifyStep: { type: 'sequence', steps: [] } }))
  assert.ok(wrong.some(e => e.pathStr === 'root.notifyStep' && e.blocking && e.structural))
})

test('#3 wrong JSON field types are reported, never thrown, and keep the draft off the canvas', () => {
  const cases: Array<[unknown, string, string]> = [
    [{ type: 'sequence', steps: [{ type: 'delegate', target: 42, instruction: 'x' }] }, 'root.steps[0]', '"target" must be a string'],
    [{ type: 'sequence', steps: [{ type: 'fail', message: ['no'] }] }, 'root.steps[0]', '"message" must be a string'],
    [{ type: 'sequence', steps: [{ type: 'noop', ignoreFailure: 'yes' }] }, 'root.steps[0]', '"ignoreFailure" must be true or false'],
    [{ type: 'sequence', steps: 'abc' }, 'root', '"steps" must be an array'],
    [{ type: 'branch', on: '{{x}}', cases: { a: null } }, 'root.cases["a"]', 'Step must be an object'],
    [{ type: 'branch', on: 7, cases: { a: { type: 'noop' } } }, 'root', '"on" must be a string'],
    [{ type: 'wait_for_signal', signalName: 'a', notifyStep: 'agent1' }, 'root', '"notifyStep" must be an object'],
    [{ type: 'signal_workflow', workflowId: 'w', signalName: 's', payload: [1] }, 'root', '"payload" must be an object'],
    [{ type: 42 }, 'root', 'Unknown step type "42"'],
  ]
  for (const [def, pathStr, message] of cases) {
    let errs: ReturnType<typeof validateDefinitionJson> = []
    assert.doesNotThrow(() => { errs = validateDefinitionJson(JSON.stringify(def)) }, `${message} must not throw`)
    const hit = errs.find(e => e.pathStr === pathStr && e.message === message)
    assert.ok(hit, `expected ${pathStr}: ${message}, got ${JSON.stringify(errs)}`)
    assert.equal(hit.blocking, true)
    assert.equal(hit.structural, true, `${message} keeps the draft off the canvas`)
  }

  // A missing required value is an ordinary error: the step still draws, so it may be applied.
  const missing = validateDefinitionJson(JSON.stringify({ type: 'sequence', steps: [{ type: 'delegate', target: '', instruction: '' }] }))
  assert.ok(missing.some(e => e.blocking))
  assert.ok(missing.every(e => !e.structural))

  // Numeric strings are numbers to the engine (JsonSerializerDefaults.Web).
  const numeric = validateDefinitionJson(JSON.stringify({ type: 'loop', maxIterations: '3', steps: [{ type: 'noop' }] }))
  assert.deepEqual(numeric.filter(e => e.blocking), [])
})

test('#4 Save refuses while the JSON view holds an unapplied draft', () => {
  const blockingErr = { pathStr: 'root', message: 'x', blocking: true }
  const warning = { pathStr: 'root', message: 'w', blocking: false }
  assert.equal(saveBlocker(true, []), 'unapplied-json')
  assert.equal(saveBlocker(true, [blockingErr]), 'unapplied-json')
  assert.equal(saveBlocker(false, [blockingErr]), 'invalid')
  assert.equal(saveBlocker(false, [warning]), null)
  assert.equal(saveBlocker(false, []), null)
})

test('#5 switching a parallel between static and forEach is one edit that keeps only the active mode', () => {
  const root = ensureIds({
    type: 'sequence',
    steps: [{ type: 'parallel', name: 'fan', steps: [{ type: 'noop' }, { type: 'noop' }] }],
  })

  const forEach = updateStepAtPath(root, [0], s => setParallelForEach(s, true))
  const par = forEach.steps![0]
  assert.equal(par.forEach, '{{vars.items}}')
  assert.equal(par.itemVar, 'item')
  assert.equal(par.step?.type, 'delegate')
  assert.ok(par.step?._id, 'template gets an editor id')
  const wire = JSON.parse(serializeStep(forEach)).steps[0]
  assert.deepEqual(Object.keys(wire).sort(), ['forEach', 'itemVar', 'name', 'step', 'type'])

  // An existing template and expression are kept when the mode is switched on.
  const kept = setParallelForEach({ type: 'parallel', forEach: '{{vars.prs}}', step: { type: 'noop' } }, true)
  assert.equal(kept.forEach, '{{vars.prs}}')
  assert.equal(kept.step?.type, 'noop')

  const back = updateStepAtPath(forEach, [0], s => setParallelForEach(s, false))
  const staticWire = JSON.parse(serializeStep(back)).steps[0]
  assert.deepEqual(staticWire, { type: 'parallel', name: 'fan', steps: [] })
  assert.deepEqual(validateTree(back).filter(e => e.blocking), [])
})

test('#6 a palette drop on a forEach frame never replaces an existing template', () => {
  const root = ensureIds({
    type: 'sequence',
    steps: [
      { type: 'parallel', forEach: '{{vars.items}}', itemVar: 'item', step: { type: 'sequence', steps: [{ type: 'noop', name: 'keep' }] } },
      { type: 'parallel', forEach: '{{vars.items}}', itemVar: 'item' },
      { type: 'loop', maxIterations: 2, steps: [{ type: 'noop' }] },
      { type: 'branch', on: '{{x}}', cases: { a: { type: 'noop' } } },
    ],
  })

  assert.equal(dropStepIntoFrame(root, [0], ensureIds(makeStep('sleep'))), 'decline')

  const empty = dropStepIntoFrame(root, [1], ensureIds(makeStep('sleep')))
  assert.ok(empty && empty !== 'decline')
  assert.deepEqual(empty.path, [1, PATH_FOREACH_STEP])
  assert.equal(getStepAtPath(empty.root, [1, PATH_FOREACH_STEP])?.type, 'sleep')

  const loop = dropStepIntoFrame(root, [2], ensureIds(makeStep('sleep')))
  assert.ok(loop && loop !== 'decline')
  assert.deepEqual(loop.path, [2, 1])
  assert.equal(getStepAtPath(loop.root, [2, 1])?.type, 'sleep')

  assert.equal(dropStepIntoFrame(root, [3], ensureIds(makeStep('sleep'))), null)
})

test('#7 an empty sequence is a valid no-op, also as a branch default', () => {
  const noBlocking = (def: unknown) => validateDefinitionJson(JSON.stringify(def)).filter(e => e.blocking)
  assert.deepEqual(noBlocking({ type: 'sequence', steps: [] }), [])
  assert.deepEqual(noBlocking({
    type: 'sequence',
    steps: [{ type: 'branch', on: '{{vars.v}}', cases: { ok: { type: 'noop' }, skip: { type: 'sequence', steps: [] } }, default: { type: 'sequence', steps: [] } }],
  }), [])
  // The engine still needs the array itself, and a loop still needs a body.
  assert.ok(noBlocking({ type: 'sequence' }).some(e => e.message.includes('"steps"')))
  assert.ok(noBlocking({ type: 'loop', steps: [] }).some(e => e.message.includes('non-empty')))
})

test('#8 activity results are tied to their own scheduled event, and a failed run infers no completion', () => {
  const root = ensureIds({
    type: 'sequence',
    steps: [{
      type: 'parallel',
      steps: [
        { type: 'delegate', name: 'A', target: 'agent1', instruction: 'a' },
        { type: 'delegate', name: 'B', target: 'agent1', instruction: 'b' },
      ],
    }],
  })
  const idA = root.steps![0].steps![0]._id!
  const idB = root.steps![0].steps![1]._id!
  const scheduled = [
    ev({ eventId: 5, eventType: 'ActivityScheduled', activityType: 'DelegateToAgent', agent: 'agent1', inputSummary: delegateInput('agent1', 'A') }),
    ev({ eventId: 6, eventType: 'ActivityScheduled', activityType: 'DelegateToAgent', agent: 'agent1', inputSummary: delegateInput('agent1', 'B') }),
  ]

  // B finishes first. The orchestrator copies B's input onto its completion.
  const byInput = computeExecutionOverlay(root, RUN, [
    ...scheduled,
    ev({ eventId: 7, eventType: 'ActivityCompleted', activityType: 'DelegateToAgent', agent: 'agent1', inputSummary: delegateInput('agent1', 'B') }),
  ])
  assert.equal(byInput.byNodeId.get(idA)?.status, 'running')
  assert.equal(byInput.byNodeId.get(idB)?.status, 'completed')

  // With scheduledEventId the link is exact, whatever else the event carries.
  const byId = computeExecutionOverlay(root, RUN, [
    ...scheduled,
    ev({ eventId: 7, eventType: 'ActivityCompleted', activityType: 'DelegateToAgent', agent: 'agent1', scheduledEventId: 6 }),
  ])
  assert.equal(byId.byNodeId.get(idA)?.status, 'running')
  assert.equal(byId.byNodeId.get(idB)?.status, 'completed')

  // A failure carries no input: with two candidates it is not attributed to either.
  const ambiguous = computeExecutionOverlay(root, RUN, [
    ...scheduled,
    ev({ eventId: 7, eventType: 'ActivityFailed', activityType: 'DelegateToAgent', agent: 'agent1', failureMessage: 'boom' }),
  ])
  assert.equal(ambiguous.byNodeId.get(idA)?.status, 'running')
  assert.equal(ambiguous.byNodeId.get(idB)?.status, 'running')

  // On a failed run an activity that never closed is not shown as completed.
  const failedRun = computeExecutionOverlay(root, { ...RUN, status: 'Failed', closeTime: '2026-12-13T10:05:00Z' }, [
    ...scheduled,
    ev({ eventId: 7, eventType: 'ActivityCompleted', activityType: 'DelegateToAgent', agent: 'agent1', inputSummary: delegateInput('agent1', 'B') }),
    ev({ eventId: 8, eventType: 'WorkflowFailed', failureMessage: 'boom' }),
  ])
  assert.notEqual(failedRun.byNodeId.get(idA)?.status, 'completed')
  assert.equal(failedRun.byNodeId.get(idB)?.status, 'completed')
  assert.equal(failedRun.counts.completed, 1)

  // A completed run proves nothing about an activity whose result was never matched.
  const completedRun = computeExecutionOverlay(root, { ...RUN, status: 'Completed' }, scheduled)
  assert.notEqual(completedRun.byNodeId.get(idA)?.status, 'completed')
})

test('#8b on a completed run only a matched completion is success: an ignored failure stays unknown', () => {
  const root = ensureIds({
    type: 'sequence',
    steps: [{
      type: 'parallel',
      steps: [
        { type: 'delegate', name: 'A', target: 'agent1', instruction: 'a', ignoreFailure: true },
        { type: 'delegate', name: 'B', target: 'agent1', instruction: 'b' },
      ],
    }],
  })
  const idA = root.steps![0].steps![0]._id!
  const idB = root.steps![0].steps![1]._id!
  // A fails first (ignored; a failure carries no input, so with two candidates it is unattributed),
  // then B completes and the run completes.
  const overlay = computeExecutionOverlay(root, { ...RUN, status: 'Completed', closeTime: '2026-12-13T10:05:00Z' }, [
    ev({ eventId: 5, eventType: 'ActivityScheduled', activityType: 'DelegateToAgent', agent: 'agent1', inputSummary: delegateInput('agent1', 'A') }),
    ev({ eventId: 6, eventType: 'ActivityScheduled', activityType: 'DelegateToAgent', agent: 'agent1', inputSummary: delegateInput('agent1', 'B') }),
    ev({ eventId: 7, eventType: 'ActivityFailed', activityType: 'DelegateToAgent', agent: 'agent1', failureMessage: 'boom' }),
    ev({ eventId: 8, eventType: 'ActivityCompleted', activityType: 'DelegateToAgent', agent: 'agent1', inputSummary: delegateInput('agent1', 'B') }),
    ev({ eventId: 9, eventType: 'WorkflowCompleted' }),
  ])
  assert.notEqual(overlay.byNodeId.get(idA)?.status, 'completed')
  assert.equal(overlay.byNodeId.get(idB)?.status, 'completed')
  assert.equal(overlay.counts.completed, 1)
})

test('#11 set_attribute attributes the engine cannot load are refused inline before Apply and Save', () => {
  // The engine reads attributes as Dictionary<string, string>: an array, even of legacy
  // { name, value } rows, or a non-text value fails its load.
  for (const attributes of [[{ name: 'Phase', value: 'review' }], [], [null], [1], { Phase: 3 }, { Phase: { a: 1 } }, 'text', 7]) {
    let errs: ReturnType<typeof validateDefinitionJson> = []
    const json = JSON.stringify({ type: 'sequence', steps: [{ type: 'set_attribute', attributes }] })
    assert.doesNotThrow(() => { errs = validateDefinitionJson(json) })
    const hit = errs.find(e => e.pathStr === 'root.steps[0]' && e.message === '"attributes" must be an object of names and text values')
    assert.ok(hit, `expected an attributes error for ${JSON.stringify(attributes)}, got ${JSON.stringify(errs)}`)
    assert.equal(hit.structural, true, 'a structural error disables Apply and keeps the draft off the canvas')
    assert.equal(saveBlocker(false, errs), 'invalid', 'and Save is refused')
  }
  // The engine's object form validates.
  for (const attributes of [{ Phase: 'review' }, {}, { Phase: null }]) {
    const errs = validateDefinitionJson(JSON.stringify({ type: 'sequence', steps: [{ type: 'set_attribute', attributes }] }))
    assert.deepEqual(errs.filter(e => e.blocking), [])
  }
})

test('#12 a null signal payload is an absent one: its first entry is added and saved', () => {
  assert.deepEqual(payloadToKvRows(null as unknown as undefined), [])
  assert.deepEqual(kvRowsToPayload([{ key: 'decision', value: 'approved' }], null), { decision: 'approved' })
  assert.equal(kvRowsToPayload([], null), undefined)

  // As a definition loaded from JSON carries it.
  const root = ensureIds(JSON.parse('{"type":"sequence","steps":[{"type":"signal_workflow","workflowId":"w","signalName":"s","payload":null}]}'))
  const updated = updateStepAtPath(root, [0], s => ({ ...s, payload: kvRowsToPayload([{ key: 'decision', value: 'approved' }], s.payload) }))
  assert.deepEqual(JSON.parse(serializeStep(updated)).steps[0].payload, { decision: 'approved' })
})

test('#9 a received signal marks only the wait known to consume it', () => {
  const root = ensureIds({
    type: 'sequence',
    steps: [
      { type: 'wait_for_signal', name: 'gate1', signalName: 'approval' },
      { type: 'wait_for_signal', name: 'gate2', signalName: 'approval' },
      { type: 'wait_for_signal', name: 'solo', signalName: 'go' },
    ],
  })
  const [gate1, gate2, solo] = root.steps!.map(s => s._id!)
  const overlay = computeExecutionOverlay(root, RUN, [
    ev({ eventId: 3, eventType: 'SignalReceived', signalName: 'approval' }),
    ev({ eventId: 4, eventType: 'SignalReceived', signalName: 'go' }),
  ])
  // Two waits share the name: which one took the signal is not known, so neither is marked.
  assert.notEqual(overlay.byNodeId.get(gate1)?.status, 'completed')
  assert.notEqual(overlay.byNodeId.get(gate2)?.status, 'completed')
  // A single listener consumed its one signal exactly once.
  assert.equal(overlay.byNodeId.get(solo)?.status, 'completed')
  assert.equal(overlay.byNodeId.get(solo)?.attempts, 1)
  assert.equal(overlay.byNodeId.get(solo)?.events.length, 1)
})

test('#10 a definition saved after the run started is detected (server times without a zone are UTC)', () => {
  const start = '2026-12-13T10:00:00Z'
  assert.equal(definitionChangedSinceRun('2026-12-13T11:00:00Z', start), true)
  assert.equal(definitionChangedSinceRun('2026-12-13T10:00:01.1234567', start), true)
  assert.equal(definitionChangedSinceRun('2026-12-13T10:00:00Z', start), false)
  assert.equal(definitionChangedSinceRun('2026-12-13T09:59:59.1234567', start), false)
  assert.equal(definitionChangedSinceRun('2026-12-13T12:00:00+02:00', start), false)
  assert.equal(definitionChangedSinceRun(undefined, start), false)
  assert.equal(definitionChangedSinceRun('not a date', start), false)
})

test('#812 plain no-op branch cases share one lane; other cases keep their own', () => {
  const root = ensureIds({
    type: 'branch',
    on: '{{vars.flag}}',
    cases: {
      '1': { type: 'noop' },
      True: { type: 'noop' },
      named: { type: 'noop', name: 'skip review' },
      true: { type: 'noop' },
      false: { type: 'delegate', target: 'agent1', instruction: 'retry' },
    },
    default: { type: 'fail', message: 'unexpected' },
  })
  const cases = root.cases!
  assert.equal(isPlainNoop(cases['1']), true)
  assert.equal(isPlainNoop({ type: 'noop', ignoreFailure: false }), true)
  assert.equal(isPlainNoop(cases.named), false)
  assert.equal(isPlainNoop({ type: 'noop', ignoreFailure: true }), false)
  assert.equal(isPlainNoop(cases.false), false)

  const opts = { direction: 'LR' as const, selectedPath: [], collapsedIds: new Set<string>(), readonly: true }
  const { nodes, edges } = treeToFlow(root, opts)
  const stepIds = new Set(nodes.filter(n => n.type === 'stepNode').map(n => n.id))
  assert.ok(stepIds.has(cases['1']._id!))
  assert.ok(!stepIds.has(cases.True._id!))
  assert.ok(!stepIds.has(cases.true._id!))
  for (const kept of [cases.named, cases.false, root.default!]) assert.ok(stepIds.has(kept._id!))
  const labels = edges.map(e => e.data?.label).filter(Boolean)
  assert.ok(labels.includes('1 / True / true'))
  for (const label of ['named', 'false']) assert.ok(labels.includes(label))

  // The grouped lane shows a run through any of its cases.
  const info = (status: 'completed') => ({ status, attempts: 1, events: [] })
  const execution = {
    byNodeId: new Map([[root._id!, info('completed')], [cases.true._id!, info('completed')]]),
    counts: { completed: 2, running: 0, waiting: 0, failed: 0, pending: 0 },
    focusNodeId: null,
    focusPath: null,
  } as unknown as ExecutionOverlayResult
  const ran = treeToFlow(root, { ...opts, execution, readonly: true })
  const lane = ran.nodes.find(n => n.id === cases['1']._id)
  assert.equal((lane?.data as { execution?: { status: string } }).execution?.status, 'completed')
  const laneEdge = ran.edges.find(e => e.data?.label === '1 / True / true')
  assert.equal(laneEdge?.data?.executionActive, true)
  assert.equal(ran.edges.find(e => e.data?.label === 'false')?.data?.executionActive, false)

  // One plain no-op is not grouped.
  const single = treeToFlow(ensureIds({ type: 'branch', on: '{{x}}', cases: { a: { type: 'noop' }, b: { type: 'fail' } } }), opts)
  assert.ok(single.edges.some(e => e.data?.label === 'a'))
})

test('workflow canvas: every type survives projection, with exact lane and slot targets', () => {
  const raw = {
    type: 'sequence',
    steps: [
      { type: 'wait_for_signal', signalName: 'decision', notifyStep: { target: 'agent1', instruction: 'Ask' } },
      { type: 'branch', on: '{{vars.decision}}', cases: {
        Approved: { type: 'noop' }, approved: { type: 'noop' },
        Rejected: { type: 'sequence', name: 'Revise', steps: [{ type: 'sleep', seconds: 90 }] },
      }, default: { type: 'sequence', steps: [] } },
      { type: 'parallel', forEach: '{{input.items}}', itemVar: 'item', step: { type: 'noop' } },
      { type: 'signal_workflow', payload: { count: 3, reviewed: false, tags: ['draft'] } },
      ...STEP_TYPES.map(makeStep),
    ],
  }
  const root = deserializeStep(JSON.stringify(raw))
  for (const direction of ['LR', 'TB'] as const) {
    const options = { direction, selectedPath: [], collapsedIds: new Set<string>() }
    const { nodes, edges } = treeToFlow(root, options)
    const decision = root.steps![1]._id
    const outputs = edges.filter(e => e.source === decision)
    assert.deepEqual(outputs.map(e => e.data?.label), ['Approved', 'approved', 'Rejected', 'default'])
    assert.deepEqual(outputs.map(e => e.sourceHandle), ['case-0', 'case-1', 'case-2', 'case-3'])
    assert.deepEqual(outputs.map(e => e.data?.insertTarget), [
      { kind: 'before', path: [1, 'Approved'] }, { kind: 'before', path: [1, 'approved'] },
      { kind: 'array', parentPath: [1, 'Rejected'], index: 0 },
      { kind: 'array', parentPath: [1, PATH_DEFAULT], index: 0 },
    ])
    assert.deepEqual(edges.filter(e => e.source === root.steps![0]._id).map(e => e.data?.label), ['notify', undefined])
    assert.ok(nodes.some(n => n.id === root.steps![1].cases!.Rejected._id))
    assert.equal(nodes.some(n => n.id === root.steps![1].default!._id), false)
    const history = treeToFlow(root, { ...options, readonly: true })
    assert.ok(history.edges.every(edge => !edge.data?.insertTarget))
    assert.ok(history.nodes.every(node => !node.data.insertTarget))
    assert.deepEqual(JSON.parse(serializeStep(root)), raw)
  }
  const edited = updateStepAtPath(root, [0, PATH_NOTIFY_STEP], s => ({ ...s, instruction: 'Ask again' }))
  raw.steps[0].notifyStep!.instruction = 'Ask again'
  assert.deepEqual(JSON.parse(serializeStep(edited)), raw)
})
