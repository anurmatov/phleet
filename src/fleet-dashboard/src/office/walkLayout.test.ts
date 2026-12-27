import { test } from 'node:test'
import assert from 'node:assert/strict'
import { Euler, Ray, Vector3 } from 'three'
import { officeLayout } from './officeState.ts'
import { deskView, move, targetAt, walkLayout } from './walkLayout.ts'

const agents = Array.from({ length: 23 }, (_, i) => ({
  agentName: 'agent-' + i,
  effectiveStatus: i === 22 ? 'not_provisioned' : i % 2 ? 'busy' : 'idle',
  role: i < 11 ? 'engineering' : 'operations',
  model: null,
  currentTaskId: null,
}))
const floor = walkLayout(officeLayout(agents, [], []).agents)

test('walk bays follow roles and share the isometric roster filter', () => {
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
  const p = { x: 0, z: floor.back + 0.3 }
  move(floor, p, 0.1, -0.2)
  assert.equal(p.z, floor.back + 0.3)
  assert.equal(p.x, 0.1)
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
  const ray = new Ray(new Vector3(desk.lounge.x, 1.5, desk.lounge.z + 0.8), new Vector3(0, 0, -1))
  assert.equal(targetAt(floor.targets, ray), desk.name)
})
