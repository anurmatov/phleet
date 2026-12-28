import { test } from 'node:test'
import assert from 'node:assert/strict'
import { Euler, Ray, Vector3 } from 'three'
import { restorePose, spawn } from './walkPose.ts'
import { officeLayout } from './officeState.ts'
import { board, deskView, idleOverrides, move, targetAt, walkLayout } from './walkLayout.ts'

const agents = Array.from({ length: 23 }, (_, i) => ({
  agentName: 'agent-' + i,
  effectiveStatus: i === 22 ? 'not_provisioned' : i % 2 ? 'busy' : 'idle',
  role: i < 11 ? 'engineering' : 'operations',
  model: null,
  currentTaskId: null,
}))
const floor = walkLayout(officeLayout(agents, [], []).agents)

test('walk bays follow roles and respect the offline roster filter', () => {
  assert.equal(floor.desks.length, 22)
  assert.equal(walkLayout(officeLayout(agents, [], [], true).agents).desks.length, 23)
  assert.equal(floor.bays.length, 6)
  assert.match(floor.bays[0].title, /ENGINEERING/)
  assert.match(floor.bays[5].title, /OPERATIONS/)
  for (const desk of floor.desks) {
    assert.ok(!floor.clear(desk))
    assert.ok(floor.clear(deskView(desk)))
    assert.ok(floor.desks.every((other) => other === desk || other.x !== desk.x || Math.abs(other.z - desk.z) > 2))
  }
})

test('the corridor and every entrance are passable; glass and the building boundary stop movement', () => {
  for (let z = 4; z > floor.loungeStart; z -= 0.1) assert.ok(floor.clear({ x: 0, z }))
  for (const bay of floor.bays) {
    const p = { x: 0, z: bay.z }
    for (let i = 0; i < 28; i++) move(floor, p, Math.sign(bay.x) * 0.1, 0)
    assert.ok(Math.abs(p.x) > 2.7)
    assert.equal(floor.clear({ x: bay.x, z: bay.z + 1.2 }), false)
  }
  const p = { x: 2, z: floor.back + 0.3 }
  move(floor, p, 0.1, -0.2)
  assert.equal(p.z, floor.back + 0.3)
  assert.equal(p.x, 2.1)
})

test('teleport aims at its own desk, range limits E, and looking away clears the reticle', () => {
  for (const desk of floor.desks) {
    const { x, z, pitch, yaw } = deskView(desk)
    const direction = new Vector3(0, 0, -1).applyEuler(new Euler(pitch, yaw, 0, 'YXZ'))
    const ray = new Ray(new Vector3(x, 1.58, z), direction)
    assert.equal(targetAt(floor.targets, ray), desk.name)
    ray.origin.x = 0
    assert.equal(targetAt(floor.targets, ray), null)
    assert.equal(targetAt(floor.targets, ray, Infinity), desk.name)
    ray.direction.set(0, 1, 0)
    assert.equal(targetAt(floor.targets, ray), null)
  }
})

test('an idle agent can also be inspected in the lounge', () => {
  const desk = floor.desks.find((d) => d.name === 'agent-0')!
  const ray = new Ray(new Vector3(desk.lounge.x, 1.5, desk.lounge.z + 1.7), new Vector3(0, 0, -1))
  assert.equal(targetAt(floor.targets, ray), desk.name)
})

test('camera position, angles and both light settings round-trip at a valid desk', () => {
  for (const night of [false, true]) {
    const pose = { ...deskView(floor.desks[3]), night }
    assert.deepEqual(restorePose(floor, JSON.stringify(pose)), pose)
  }
})

test('invalid storage, walls, furniture and out-of-range positions return to the corridor', () => {
  for (const raw of [null, '{', '[]', '{}', JSON.stringify({ ...spawn, yaw: null }), JSON.stringify({ ...spawn, pitch: 4 })]) {
    assert.deepEqual(restorePose(floor, raw), spawn)
  }
  for (const spot of [floor.glass[0], floor.desks[0], floor.bar, floor.sofas[0], floor.tables[0], { x: 100 }, { z: floor.back }]) {
    assert.deepEqual(restorePose(floor, JSON.stringify({ ...spawn, ...spot, night: true })), { ...spawn, night: true })
  }
})

test('large lounges have distinct stable seats and inspectable agents in every pose', () => {
  const roster = Array.from({ length: 37 }, (_, i) => ({ ...agents[0], agentName: 'guest-' + i }))
  const room = walkLayout(officeLayout(roster, [], []).agents)
  const seats = room.desks.map(d => d.lounge)
  assert.equal(new Set(seats.map(s => [s.x, s.z].join())).size, roster.length)
  assert.deepEqual(new Set(seats.map(s => s.pose)), new Set(['bar', 'smoke', 'sit', 'nap', 'cafe', 'talk']))
  assert.equal(room.targets.length, 2 * roster.length + 3) // two targets per agent and three boards
  roster[0].effectiveStatus = 'busy'
  assert.deepEqual(walkLayout(officeLayout(roster.reverse(), [], []).agents).desks.map(d => d.lounge), seats)
})

const now = Date.parse('2026-01-01T12:00:00Z')
const ago = (minutes: number) => new Date(now - minutes * 60_000).toISOString()

test('the latest completion, not turn ID or startup time, drives each relaxation threshold', () => {
  const agent = { ...agents[0], registeredAt: ago(400) }
  const done = {
    id: 1, agent: agent.agentName, kind: 'turn', origin: 'workflow', status: 'done',
    namespace: null, runId: null, lastStep: null, sender: null,
  } as const
  for (const [minutes, pose] of [[0, 'bar'], [9, 'bar'], [10, 'cafe'], [29, 'cafe'], [30, 'smoke'], [179, 'smoke'], [180, 'nap']] as const) {
    const turns = [{ ...done, endedAt: ago(minutes) }, { ...done, id: 2, endedAt: ago(360) }]
    const room = officeLayout([agent], turns, [], false, now)
    assert.equal(room.agents[0].idleMinutes, minutes)
    assert.equal(walkLayout(room.agents).desks[0].lounge.pose, pose)
  }
})

test('overflow uses a free seat without displacing agents with a matching tier', () => {
  const roster = [1, 2, 3, 12, 45, 200, 210, 220].map((minutes, i) =>
    ({ ...agents[0], agentName: 'guest-' + i, registeredAt: ago(minutes) }))
  const { desks } = walkLayout(officeLayout(roster, [], [], false, now).agents)
  assert.deepEqual(desks.map(d => d.lounge.pose), ['bar', 'bar', 'cafe', 'cafe', 'smoke', 'nap', 'nap', 'sit'])
  assert.equal(new Set(desks.map(d => d.lounge)).size, desks.length)
})

test('missing timestamps use container startup or a stable seat without inventing an idle time', () => {
  const roster = [agents[0], { ...agents[0], agentName: 'second', registeredAt: 'bad', containerStartedAt: ago(42) }]
  const room = officeLayout(roster, [], [], false, now)
  assert.equal(room.agents[0].idleMinutes, null)
  assert.equal(room.agents[0].idleLabel, '')
  assert.equal(room.agents[1].idleLabel, 'Idle · 42m')
  assert.deepEqual(walkLayout(room.agents).desks, walkLayout(officeLayout(roster.reverse(), [], [], false, now).agents).desks)
})

function idlePoses(minutes: number[]) {
  const roster = minutes.map((age, i) => ({
    ...agents[0], agentName: 'guest-' + String(i).padStart(2, '0'), registeredAt: ago(age),
  }))
  return walkLayout(officeLayout(roster, [], [], false, now).agents).desks.map(d => d.lounge.pose)
}

test('overnight overflow fills sofas, then unclaimed window spots before café seats', () => {
  const overnight = Array(9).fill(240)
  assert.deepEqual(idlePoses(overnight), ['nap', 'nap', 'sit', 'sit', 'sit', 'sit', 'smoke', 'smoke', 'cafe'])
  assert.deepEqual(idlePoses([...overnight, 30]).slice(6), ['smoke', 'cafe', 'cafe', 'smoke'])
  assert.deepEqual(idlePoses([...overnight, 30, 90]).slice(6), ['cafe', 'cafe', 'cafe', 'smoke', 'smoke'])
})

test('bar overflow prefers the café and never uses the smoking nook, even at capacity', () => {
  const poses = idlePoses(Array(22).fill(2))
  assert.deepEqual(poses.slice(0, 3), ['bar', 'bar', 'cafe'])
  assert.ok(!poses.includes('smoke'))
})

test('explicit lounge choices take seats before matching automatic tiers', () => {
  const roster = [60, 90, 200, 220, 2, 3].map((minutes, i) =>
    ({ ...agents[0], agentName: 'guest-' + i, registeredAt: ago(minutes) }))
  const idle = officeLayout(roster, [], [], false, now).agents
  const automatic = walkLayout(idle)
  assert.deepEqual(automatic.desks.map(d => d.lounge.pose), ['smoke', 'smoke', 'nap', 'nap', 'bar', 'bar'])
  const { desks } = walkLayout(idle, [], { 'guest-4': 'smoke', 'guest-5': 'nap' })
  assert.deepEqual(desks.map(d => d.lounge.pose), ['smoke', 'sit', 'nap', 'sit', 'smoke', 'nap'])
  assert.equal(new Set(desks.map(d => d.lounge)).size, desks.length)
})

test('work clears only the busy agent’s choice and it stays cleared on return', () => {
  const roster = ['first', 'second'].map(agentName => ({ ...agents[0], agentName, registeredAt: ago(3) }))
  const idle = officeLayout(roster, [], [], false, now).agents
  const choices = { first: 'nap', second: 'cafe' } as const
  const busy = officeLayout([{ ...roster[0], effectiveStatus: 'busy' }, roster[1]], [], [], false, now).agents
  const kept = idleOverrides(busy, choices)
  assert.deepEqual(kept, { second: 'cafe' })
  assert.deepEqual(walkLayout(idle, [], kept).desks.map(d => d.lounge.pose), ['bar', 'cafe'])
})

test('both workflow boards are reachable by reticle and click, with room by the lounge window', () => {
  const rear = floor.loungeBoard
  assert.ok(rear.z > floor.back && rear.z < floor.bar.z)
  assert.ok(rear.x + rear.width / 2 < 1.48)
  for (const panel of [board, rear]) {
    const eye = new Vector3(panel.x, 1.58, panel.z + 2)
    assert.ok(floor.clear(eye))
    assert.ok(!floor.clear(panel))
    const ray = new Ray(eye, new Vector3(0, panel.y - eye.y, -2).normalize())
    for (const targets of [floor.targets, floor.clickTargets]) {
      assert.equal(targets.filter(t => t.name === board.name).length, 2)
      assert.equal(targetAt(targets, ray), board.name)
    }
  }
})
