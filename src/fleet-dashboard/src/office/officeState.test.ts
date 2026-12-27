import { test } from 'node:test'
import assert from 'node:assert/strict'
import { drawOffice } from './drawOffice.ts'
import { parseViewHash } from '../activeViews.ts'
import { activityLabel, delegationPulses, hitTest, officeLayout, type Turn } from './officeState.ts'

const agent = (agentName: string, effectiveStatus = 'idle', currentTaskId: string | null = null) =>
  ({ agentName, effectiveStatus, currentTaskId, model: null, role: null })
const turn = (over: Partial<Turn> = {}): Turn => ({
  id: 2, agent: 'blue', sender: null, origin: 'workflow', kind: 'turn', status: 'running',
  lastStep: null, namespace: 'example', runId: 'run-a', ...over,
})

test('Office routing and deterministic bounds for empty, single and large fleets', () => {
  assert.deepEqual(parseViewHash('#office'), { view: 'office', param: '' })
  for (const count of [0, 1, 6, 20, 24, 33]) {
    const agents = Array.from({ length: count }, (_, i) => agent(`agent-${i}`))
    const office = officeLayout(agents, [], [])
    assert.deepEqual(office, officeLayout([...agents].reverse(), [], []))
    assert.equal(new Set(office.agents.map(a => JSON.stringify(a.desk))).size, count)
    assert.equal(new Set(office.agents.map(a => JSON.stringify(a.lounge))).size, count)
    for (const { desk, lounge } of office.agents) {
      assert.ok(desk.x > 0 && desk.x < office.width && desk.y < office.height)
      assert.ok(lounge.y < office.deskTop)
    }
  }
})

test('idle agents return to the lounge; live work and busy heartbeats target the same desk', () => {
  const idle = agent('blue')
  const [resting] = officeLayout([idle], [], []).agents
  const [working] = officeLayout([idle], [turn()], []).agents
  assert.deepEqual(resting.target, resting.lounge)
  assert.equal(resting.mode, 'lounge')
  assert.deepEqual(working.target, resting.desk)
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

test('gate chooses a relevant agent by exact run, and the amber target wins overlapping hits', () => {
  const gate = { namespace: 'example', runId: 'run-a', workflowId: 'workflow-a' }
  const agents = [agent('blue'), agent('green')]
  const [blue, green] = officeLayout(agents, [
    turn({ id: 3, agent: 'blue', namespace: 'other', sender: 'blue' }),
    turn({ agent: 'blue', status: 'done', sender: 'GREEN' }),
  ], [gate]).agents
  assert.equal(blue.gate, undefined)
  assert.equal(green.gate, gate)
  const body = { x: 10, y: 10, width: 18, height: 18, name: 'green' }
  const badge = { ...body, width: 7, height: 7, gate }
  assert.equal(hitTest([body, badge], { x: 12, y: 12 }), badge)
  assert.equal(hitTest([body, badge], { x: 17, y: 12 }), body)
  assert.equal(hitTest([body, badge], { x: 28, y: 10 }), undefined)
})

test('paper planes only show on newly observed turns linked to another active agent', () => {
  const source = turn({ id: 1, agent: 'green' })
  const target = turn({ sender: 'Green' })
  assert.deepEqual(delegationPulses([source], [source, target]), [{ from: 'green', to: 'blue' }])
  assert.deepEqual(delegationPulses([source, target], [source, target]), [])
  assert.deepEqual(delegationPulses([source], [source, turn({ runId: 'other' })]), [])
})

test('24 idle sprites and a lower-row approval stay independently clickable throughout the bounce', () => {
  const agents = Array.from({ length: 24 }, (_, i) => agent(`agent-${String(i + 1).padStart(2, '0')}`))
  const gate = { namespace: 'example', runId: 'run-a', workflowId: 'workflow-a' }
  const office = officeLayout(agents, [turn({ agent: 'agent-09', status: 'done' })], [gate])
  const ctx = { fillRect() {}, fillText() {} } as unknown as CanvasRenderingContext2D
  for (const time of [0, 90 * Math.PI, 270 * Math.PI]) {
    const hits = drawOffice(ctx, office, new Map(), null, time, [])
    const badges = hits.filter(hit => hit.gate)
    assert.equal(badges.length, 1)
    assert.equal(badges[0].name, 'agent-09')
    assert.equal(badges[0].gate, gate)
    for (const a of office.agents) {
      const sprite = hitTest(hits, a.lounge)
      assert.equal(sprite?.name, a.agent.agentName)
      assert.equal(sprite?.gate, undefined)
    }
    for (const hit of hits) {
      for (let y = hit.y; y < hit.y + hit.height; y++) {
        for (let x = hit.x; x < hit.x + hit.width; x++) {
          assert.equal(hitTest(hits, { x, y }), hit, `overlap at ${x},${y}`)
        }
      }
    }
  }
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
