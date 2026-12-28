import { test } from 'node:test'
import assert from 'node:assert/strict'
import { Euler, Ray, Vector3 } from 'three'
import { officeLayout } from './officeState.ts'
import { serverLight, serverRacks, serverView, targetAt, walkLayout } from './walkLayout.ts'

const rows = (['Optional', 'Agents', 'Infrastructure', 'Core', 'Setup'] as const).map(group =>
  ({ id: group, name: group, group, state: 'running', health: null }))
const services = [...rows, ...Array.from({ length: 16 }, (_, i) => ({ ...rows[3], id: String(i), name: 'service-' + i }))]
const agents = officeLayout(['design', 'engineering'].map(role => ({
  agentName: role, role, effectiveStatus: 'busy', currentTaskId: null, model: null,
})), [], []).agents
const floor = walkLayout(agents, serverRacks(services))

test('server racks are stable, grouped, separated and accessible beside the lounge', () => {
  assert.deepEqual(serverRacks(services), serverRacks([...services].reverse()))
  assert.deepEqual(floor.racks.map(r => r.group), ['Core', 'Core', 'Core', 'Infrastructure', 'Optional'])
  assert.equal(floor.racks.flatMap(r => r.blades).length, 19)
  const { z, depth } = floor.serverBay
  assert.equal(z - depth / 2, floor.loungeStart)
  assert.ok(z + depth / 2 < 0)
  assert.ok(floor.clear({ x: 5.4, z: 3 }))
  for (let x = 0; x < 4; x += 0.1) assert.ok(floor.clear({ x, z }))
  for (let i = 0; i > floor.loungeStart - 1; i -= 0.1) assert.ok(floor.clear({ x: 0, z: i }))
  for (const side of [-1, 1]) {
    assert.ok(!floor.clear({ x: 1.8, z: z + side * 1.5 }))
    assert.ok(!floor.clear({ x: 4, z: z + side * depth / 2 }))
  }
  const view = serverView(z)
  assert.ok(floor.clear(view))
  assert.equal(view.yaw, -Math.PI / 2)
  assert.equal(view.z, floor.racks[2].z)
  for (const [i, rack] of floor.racks.entries()) {
    assert.ok(!floor.clear(rack))
    assert.ok(rack.z - rack.depth / 2 > floor.loungeStart && rack.z + rack.depth / 2 < z + depth / 2)
    if (i) assert.ok(rack.z - floor.racks[i - 1].z > rack.depth)
  }
})

test('each directory destination aims at the correct blade for keyboard and pointer inspection', () => {
  for (const rack of floor.racks) {
    for (const blade of rack.blades) {
      const pose = serverView(rack.z, blade.y)
      assert.ok(floor.clear(pose))
      const direction = new Vector3(0, 0, -1).applyEuler(new Euler(pose.pitch, pose.yaw, 0, 'YXZ'))
      const ray = new Ray(new Vector3(pose.x, 1.58, pose.z), direction)
      assert.equal(targetAt(floor.targets, ray), blade.key)
      assert.equal(targetAt(floor.clickTargets, ray), blade.key)
      assert.equal(targetAt(floor.targets, ray, 1), null)
    }
  }
})

test('running blades light up, unhealthy blades warn and stopped blades ignore stale health', () => {
  assert.equal(serverLight({ state: 'running', health: null }), 'on')
  assert.equal(serverLight({ state: 'running', health: 'healthy' }), 'on')
  assert.equal(serverLight({ state: 'running', health: 'unhealthy' }), 'warning')
  for (const state of ['exited', 'stopped']) assert.equal(serverLight({ state, health: 'healthy' }), 'off')
})
