import { test } from 'node:test'
import assert from 'node:assert/strict'
import { parseViewHash } from '../activeViews.ts'
import { toggleFullscreen, activityLabel, officeLayout, shortLabel, type Turn, type WorkflowRef } from './officeState.ts'

const agent = (agentName: string, effectiveStatus = 'idle', currentTaskId: string | null = null) =>
  ({ agentName, effectiveStatus, currentTaskId, model: null, role: null })
const turn = (over: Partial<Turn> = {}): Turn => ({
  id: 2, agent: 'blue', sender: null, origin: 'workflow', kind: 'turn', status: 'running',
  lastStep: null, namespace: 'example', runId: 'run-a', ...over,
})
const workflow = (over: Partial<WorkflowRef> = {}): WorkflowRef => ({
  workflowId: 'workflow-a', runId: 'run-a', namespace: 'example', title: 'Review PR', ...over,
})

test('Office routing', () => {
  assert.deepEqual(parseViewHash('#office'), { view: 'office', param: '' })
})

test('idle agents return to the lounge; live work and busy heartbeats target the same desk', () => {
  const idle = agent('blue')
  const [resting] = officeLayout([idle], [], []).agents
  const [working] = officeLayout([idle], [turn()], []).agents
  assert.equal(resting.mode, 'lounge')
  assert.equal(working.mode, 'work')
  assert.equal(officeLayout([agent('blue', 'busy')], [], []).agents[0].mode, 'work')
  assert.equal(officeLayout([idle], [turn({ status: 'done' })], []).agents[0].mode, 'lounge')
  for (const status of ['dead', 'stopped', 'error']) {
    assert.equal(officeLayout([agent('blue', status)], [turn()], []).agents[0].mode, 'away')
  }
})

test('only already-redacted labels enter the office; chat, Telegram and heartbeat prompts do not', () => {
  for (const origin of ['chat', 'telegram'] as const) {
    assert.equal(activityLabel(turn({ origin, lastStep: 'never show this' })), 'Chatting...')
  }
  const heartbeat = { ...agent('blue', 'busy'), currentTask: 'not an office label' }
  assert.equal(officeLayout([heartbeat], [], []).agents[0].task, 'Working...')
  const tool = turn({ lastStep: 'Read: [redacted]\n' + 'x'.repeat(60) })
  const label = activityLabel(tool)
  assert.ok(label.startsWith('Read: [redacted] '))
  assert.equal(label.length, 34)
  assert.ok(label.endsWith('…'))
})

test('monitor trail excludes the active tool, duplicate cards, other agents and private messages', () => {
  const live = turn({ id: 7, lastStep: 'Edit' })
  const [desk] = officeLayout([agent('blue')], [
    live, live, turn({ id: 6, agent: 'green' }),
    turn({ id: 5, status: 'done', origin: 'chat', lastStep: 'private' }),
    turn({ id: 4, status: 'done', origin: 'telegram', lastStep: 'private' }),
    turn({ id: 3, status: 'failed', agent: 'BLUE', lastStep: 'Bash' }),
    turn({ id: 2, status: 'done', lastStep: 'Read' }),
    turn({ id: 1, status: 'done', lastStep: 'Older' }),
  ], []).agents
  assert.equal(desk.task, 'Edit')
  assert.deepEqual(desk.trail, ['done · chat', 'done · telegram', 'failed · Bash', 'done · Read'])
})

test('gate chooses a relevant agent by exact run', () => {
  const gate = { namespace: 'example', runId: 'run-a', workflowId: 'workflow-a' }
  const agents = [agent('blue'), agent('green')]
  const [blue, green] = officeLayout(agents, [
    turn({ id: 3, agent: 'blue', namespace: 'other', sender: 'blue' }),
    turn({ agent: 'blue', status: 'done', sender: 'GREEN' }),
  ], [gate]).agents
  assert.equal(blue.gate, undefined)
  assert.equal(green.gate, gate)
})

test('an exact namespace and run beat a different agent reporting the same workflow ID', () => {
  const gate = { namespace: 'example', runId: 'run-a', workflowId: 'workflow-a' }
  const agents = [agent('blue', 'idle', 'workflow-a/approval'), agent('green')]
  const wrongNamespace = turn({ id: 4, namespace: 'other', status: 'done' })
  const wrongRun = turn({ id: 5, runId: 'older-run', status: 'done' })
  const exact = turn({ agent: 'green', status: 'done' })
  const [blue, green] = officeLayout(agents, [wrongNamespace, wrongRun, exact], [gate]).agents
  assert.equal(blue.gate, undefined)
  assert.equal(green.gate, gate)
  assert.equal(officeLayout(agents, [wrongNamespace, wrongRun], [gate]).agents[0].gate, gate)
})

test('offline toggle only adds unprovisioned records, not duplicate idle or stopped desks', () => {
  const roster = [agent('ready'),agent('cold','not_provisioned'),agent('paused','stopped')]
  assert.deepEqual(officeLayout(roster,[],[]).agents.map(a => a.agent.agentName),['paused','ready'])
  assert.equal(officeLayout(roster,[],[]).offline,1)
  assert.equal(officeLayout(roster,[],[],true).agents.length,3)
})

test('workflow title matches the active turn or pending gate by run and namespace', () => {
  const [turnDesk] = officeLayout([agent('blue')], [turn()], [], false, 0, [workflow()]).agents
  assert.equal(turnDesk.workflowTitle, 'Review PR')
  assert.equal(officeLayout([agent('blue')], [turn({ namespace: 'other' })], [], false, 0, [workflow()]).agents[0].workflowTitle, undefined)
  assert.equal(officeLayout([agent('blue')], [turn({ runId: 'other-run' })], [], false, 0, [workflow()]).agents[0].workflowTitle, undefined)
  const gate = { namespace: 'example', runId: 'run-a', workflowId: 'workflow-a' }
  const [gateDesk] = officeLayout([agent('blue')], [turn({ status: 'done', sender: 'blue' })], [gate], false, 0, [workflow({ title: 'Approve' })]).agents
  assert.equal(gateDesk.gate, gate)
  assert.equal(gateDesk.workflowTitle, 'Approve')
})

test('workflow title falls back to workflowId when the title is empty', () => {
  for (const title of ['', '   ', null, undefined]) {
    const [desk] = officeLayout([agent('blue')], [turn()], [], false, 0, [workflow({ title })]).agents
    assert.equal(desk.workflowTitle, 'workflow-a')
  }
})

test('workflow title matches currentTaskId exactly or by workflow prefix', () => {
  const wf = workflow({ workflowId: 'workflow-a', title: 'Build' })
  assert.equal(officeLayout([agent('blue', 'busy', 'workflow-a')], [], [], false, 0, [wf]).agents[0].workflowTitle, 'Build')
  assert.equal(officeLayout([agent('blue', 'busy', 'workflow-a/approval')], [], [], false, 0, [wf]).agents[0].workflowTitle, 'Build')
  assert.equal(officeLayout([agent('blue', 'busy', 'workflow-ab')], [], [], false, 0, [wf]).agents[0].workflowTitle, undefined)
})

test('workflow titles are truncated to fit the label width', () => {
  const long = 'Review the quarterly deployment checklist and summarize findings'
  const [desk] = officeLayout([agent('blue')], [turn()], [], false, 0, [workflow({ title: long })]).agents
  assert.equal(desk.workflowTitle, shortLabel(long, 34))
  assert.equal(desk.workflowTitle?.length, 34)
  assert.ok(desk.workflowTitle?.endsWith('…'))
})

test('workflow title never leaks private turns or heartbeat text and stays hidden when idle', () => {
  const wf = workflow({ title: 'Secret Prompt' })
  for (const origin of ['chat', 'telegram'] as const) {
    const [desk] = officeLayout([agent('blue')], [turn({ origin, lastStep: 'private' })], [], false, 0, [wf]).agents
    assert.equal(desk.workflowTitle, undefined)
    const [busy] = officeLayout([agent('blue', 'busy', 'workflow-a')], [turn({ origin, lastStep: 'private' })], [], false, 0, [wf]).agents
    assert.equal(busy.workflowTitle, undefined)
  }
  const [idle] = officeLayout([agent('blue')], [], [], false, 0, [wf]).agents
  assert.equal(idle.workflowTitle, undefined)
  const heartbeat = { ...agent('blue', 'busy'), currentTask: 'not an office label' }
  assert.equal(officeLayout([heartbeat], [], [], false, 0, [wf]).agents[0].workflowTitle, undefined)
})

test('fullscreen falls back when denied and leaves native fullscreen when active', async () => {
  const page = { requestFullscreen: async () => { throw new Error('denied') } } as unknown as HTMLElement
  assert.equal(await toggleFullscreen(page,false),true)
  let exited = false
  Object.assign(globalThis,{document:{ fullscreenElement:page, exitFullscreen:() => { exited = true } }})
  try {
    assert.equal(await toggleFullscreen(page,true),false)
    assert.ok(exited)
  } finally {
    Reflect.deleteProperty(globalThis,'document')
  }
})
