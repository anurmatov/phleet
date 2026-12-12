import { test } from 'node:test'
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { createRequire } from 'node:module'
import ts from 'typescript'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import type { SignalDef, WorkflowSummary } from './types.ts'
import {
  GO_AUTONOMOUS_SIGNAL,
  getAvailableSignals,
  getGateSignals,
  isAwaitingDecision,
  isHumanGateSignal,
  wfStatusClass,
} from './workflowSignals.ts'

const GO_AUTONOMOUS: SignalDef = {
  name: GO_AUTONOMOUS_SIGNAL,
  label: 'autonomous mode',
  buttons: [{ label: 'Go Autonomous', payload: '{"Autonomous":true}', requiresComment: false }],
  validPhases: null,
  isHumanGate: false,
}

const MERGE_APPROVAL: SignalDef = {
  name: 'merge-approval',
  label: 'merge approval',
  buttons: [{ label: 'Approve Merge', payload: '{"Decision":"approved"}', requiresComment: false }],
  validPhases: ['merge-approval'],
  isHumanGate: true,
}

const ESCALATION: SignalDef = {
  name: 'escalation-decision',
  label: 'escalation',
  buttons: [{ label: 'Approve', payload: '{"Decision":"approved"}', requiresComment: false }],
  validPhases: ['escalation'],
  isHumanGate: true,
}

const REGISTRY: Record<string, SignalDef[]> = {
  UwePrImplementationWorkflow: [MERGE_APPROVAL, ESCALATION, GO_AUTONOMOUS],
  UweDesignToPrWorkflow: [GO_AUTONOMOUS],
}

function wf(over: Partial<WorkflowSummary> = {}): WorkflowSummary {
  return {
    workflowId: 'wf-1',
    runId: 'run-1',
    workflowType: 'UwePrImplementationWorkflow',
    namespace: 'fleet',
    taskQueue: 'fleet',
    status: 'Running',
    startTime: '2026-01-01T00:00:00Z',
    closeTime: null,
    issueNumber: null,
    prNumber: null,
    repo: null,
    docPrs: null,
    phase: 'implementing',
    gateRef: null,
    autonomous: false,
    ...over,
  }
}

test('isHumanGateSignal respects isHumanGate and falls back cleanly for older orchestrators', () => {
  assert.equal(isHumanGateSignal(GO_AUTONOMOUS), false)
  assert.equal(isHumanGateSignal(MERGE_APPROVAL), true)
  assert.equal(isHumanGateSignal({ ...GO_AUTONOMOUS, isHumanGate: undefined }), false)
  assert.equal(isHumanGateSignal({ ...MERGE_APPROVAL, isHumanGate: undefined }), true)
})

test('non-autonomous running workflow offers Go Autonomous without waiting-for-you or amber highlight', () => {
  const run = wf({ phase: 'implementing', autonomous: false })
  const available = getAvailableSignals(run, REGISTRY)
  assert.deepEqual(available.map(s => s.name), [GO_AUTONOMOUS_SIGNAL])
  assert.deepEqual(getGateSignals(run, REGISTRY), [])
  assert.equal(isAwaitingDecision(run, REGISTRY, null), false)
  assert.equal(wfStatusClass(run, available), 'wf-row-running')
})

test('autonomous running workflow suppresses Go Autonomous and does not wait or highlight amber', () => {
  const run = wf({ phase: 'implementing', autonomous: true })
  const available = getAvailableSignals(run, REGISTRY)
  assert.deepEqual(available, [])
  assert.deepEqual(getGateSignals(run, REGISTRY), [])
  assert.equal(isAwaitingDecision(run, REGISTRY, null), false)
  assert.equal(wfStatusClass(run, available), 'wf-row-running')
})

test('UweDesignToPrWorkflow without a phase offers Go Autonomous only when non-autonomous', () => {
  const nonAuto = wf({ workflowType: 'UweDesignToPrWorkflow', phase: null, autonomous: false })
  const auto = wf({ workflowType: 'UweDesignToPrWorkflow', phase: null, autonomous: true })

  assert.deepEqual(getAvailableSignals(nonAuto, REGISTRY).map(s => s.name), [GO_AUTONOMOUS_SIGNAL])
  assert.equal(isAwaitingDecision(nonAuto, REGISTRY, null), false)
  assert.equal(wfStatusClass(nonAuto, getAvailableSignals(nonAuto, REGISTRY)), 'wf-row-running')

  assert.deepEqual(getAvailableSignals(auto, REGISTRY), [])
  assert.equal(isAwaitingDecision(auto, REGISTRY, null), false)
})

test('workflow parked on a real human gate counts as waiting for you and highlights amber', () => {
  const mergeWait = wf({ phase: 'merge-approval', autonomous: false })
  const available = getAvailableSignals(mergeWait, REGISTRY)
  assert.deepEqual(available.map(s => s.name), ['merge-approval', GO_AUTONOMOUS_SIGNAL])
  assert.deepEqual(getGateSignals(mergeWait, REGISTRY).map(s => s.name), ['merge-approval'])
  assert.equal(isAwaitingDecision(mergeWait, REGISTRY, null), true)
  assert.equal(isAwaitingDecision(mergeWait, REGISTRY, 'Approve Merge'), false)
  assert.equal(wfStatusClass(mergeWait, available), 'wf-row-signal-waiting')

  // Autonomous workflow parked on a non-auto-approvable gate (escalation) hides Go Autonomous but still waits.
  const autoEscalation = wf({ phase: 'escalation', autonomous: true })
  const escAvailable = getAvailableSignals(autoEscalation, REGISTRY)
  assert.deepEqual(escAvailable.map(s => s.name), ['escalation-decision'])
  assert.equal(isAwaitingDecision(autoEscalation, REGISTRY, null), true)
  assert.equal(wfStatusClass(autoEscalation, escAvailable), 'wf-row-signal-waiting')
})

test('waiting-for-you count across running workflows counts only real human gates', () => {
  const runs = [
    wf({ workflowId: 'w1', phase: 'implementing', autonomous: false }),
    wf({ workflowId: 'w2', phase: 'implementing', autonomous: true }),
    wf({ workflowId: 'w3', workflowType: 'UweDesignToPrWorkflow', phase: null, autonomous: false }),
    wf({ workflowId: 'w4', phase: 'merge-approval', autonomous: false }),
    wf({ workflowId: 'w5', phase: 'escalation', autonomous: true }),
  ]
  const waiting = runs.filter(r => isAwaitingDecision(r, REGISTRY, null))
  assert.deepEqual(waiting.map(r => r.workflowId), ['w4', 'w5'])
})

test('production AutonomousBadge renders quiet pill only when autonomous is true', () => {
  const text = readFileSync(new URL('./components/WorkflowBits.tsx', import.meta.url), 'utf8')
  const sourceFile = ts.createSourceFile('./components/WorkflowBits.tsx', text, ts.ScriptTarget.Latest, true, ts.ScriptKind.TSX)
  const node = sourceFile.statements.find(n => ts.isFunctionDeclaration(n) && n.name?.text === 'AutonomousBadge')
  assert.ok(node, 'AutonomousBadge must exist in WorkflowBits.tsx')
  const source = node.getText(sourceFile).replace('export ', '') + '\nexports.AutonomousBadge = AutonomousBadge'
  const compiled = ts.transpileModule(source, {
    compilerOptions: { jsx: ts.JsxEmit.ReactJSX, module: ts.ModuleKind.CommonJS },
  }).outputText
  const exports: { AutonomousBadge?: React.ComponentType<{ autonomous?: boolean }> } = {}
  new Function('require', 'exports', compiled)(createRequire(import.meta.url), exports)
  assert.ok(exports.AutonomousBadge)

  const onHtml = renderToStaticMarkup(createElement(exports.AutonomousBadge, { autonomous: true }))
  assert.ok(onHtml.includes('wf-autonomous-badge'))
  assert.ok(onHtml.includes('autonomous'))
  assert.equal(renderToStaticMarkup(createElement(exports.AutonomousBadge, { autonomous: false })), '')
  assert.equal(renderToStaticMarkup(createElement(exports.AutonomousBadge, { autonomous: undefined })), '')
})
