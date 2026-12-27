import { test } from 'node:test'
import assert from 'node:assert/strict'
import { drawOffice } from './drawOffice.ts'
import { parseViewHash } from '../activeViews.ts'
import { project, fitRoom, monitorTail, toggleFullscreen, overlaps, activityLabel, delegationPulses, hitTest, officeLayout, type Turn } from './officeState.ts'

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
      assert.ok(lounge.x > 0 && lounge.x < office.width && lounge.y < office.height)
    }
  }
})

test('idle agents return to the lounge; live work and busy heartbeats target the same desk', () => {
  const idle = agent('blue')
  const [resting] = officeLayout([idle], [], []).agents
  const [working] = officeLayout([idle], [turn()], []).agents
  assert.deepEqual(resting.target, resting.lounge)
  assert.equal(resting.mode, 'lounge')
  assert.deepEqual(working.target, resting.chair)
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
    assert.ok(!hits.some(h => h.kind === 'sprite' && overlaps(h,badges[0])))
    assert.equal(hitTest(hits, {x:badges[0].x+8,y:badges[0].y+6})?.gate,gate)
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

const ctx = { fillRect() {}, fillText() {}, beginPath() {}, closePath() {}, lineTo() {}, fill() {},
  save() {}, restore() {}, transform() {} } as unknown as CanvasRenderingContext2D

test('offline toggle only adds unprovisioned records, not duplicate idle or stopped desks', () => {
  const roster = [agent('ready'),agent('cold','not_provisioned'),agent('paused','stopped')]
  assert.deepEqual(officeLayout(roster,[],[]).agents.map(a => a.agent.agentName),['paused','ready'])
  assert.equal(officeLayout(roster,[],[]).offline,1)
  assert.equal(officeLayout(roster,[],[],true).agents.length,3)
})

test('iso axes mirror and viewport fit contains the whole floor including walls at any DPR', () => {
  const origin = project(0,0,4), x = project(1,0,4), y = project(0,1,4)
  assert.equal(x.x-origin.x, origin.x-y.x)
  assert.equal(x.y,y.y)
  assert.ok(x.y>origin.y)
  const room = officeLayout(Array.from({length:20},(_,i) => agent(String(i))),[],[])
  for (const [w,h] of [[1024,680],[1184,780],[2880,1660],[320,540]]) {
    const fit = fitRoom(room,w,h)
    assert.ok(fit.x >= -0.001 && fit.y >= -0.001)
    assert.ok(Math.abs(fit.x*2 + room.width*fit.scale-w)<0.001)
    assert.ok(Math.abs(fit.y*2 + room.height*fit.scale-h)<0.001)
  }
})

test('desk corners miss and a moving sprite in front wins, not one behind', () => {
  const room = officeLayout([agent('one'),agent('two')],[],[])
  const {x,y} = room.agents[0].desk
  for (const offset of [-2,4]) {
    const hits = drawOffice(ctx,room,new Map([['two',{x,y:y+offset}]]),null,0,[])
    assert.equal(hitTest(hits,{x,y})?.name, offset>0 ? 'two' : 'one')
    assert.equal(hitTest(hits,{x:x+28,y:y-14}),undefined)
  }
})

test('every busy desk has an unobstructed bubble, even in a dense office', () => {
  for (const n of [1,20,33,64]) {
    const room = officeLayout(Array.from({length:n},(_,i) => agent(String(i),'busy')),[],[])
    const hits = drawOffice(ctx,room,new Map(),null,0,[])
    const bubbles = hits.filter(h => h.kind === 'bubble')
    assert.equal(bubbles.length,n)
    for (const b of bubbles) assert.ok(!hits.some(h => h !== b && overlaps(b,h)))
  }
})

test('the monitor keeps the newest twenty lines across websocket frames', () => {
  const lines = Array.from({length:25},(_,i) => 'log '+i)
  assert.equal(monitorTail(lines),lines.slice(5).join('\n'))
  assert.equal(monitorTail([lines.join('\r\n')]),lines.slice(5).join('\n'))
  assert.equal(monitorTail([]),'')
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
