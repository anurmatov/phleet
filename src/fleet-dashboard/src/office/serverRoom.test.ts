import { test } from 'node:test'
import assert from 'node:assert/strict'
import { Euler, Ray, Vector3 } from 'three'
import { serverLight, serverRacks, serverView, targetAt, walkLayout } from './walkLayout.ts'

const rows = (['Optional', 'Agents', 'Infrastructure', 'Core', 'Setup'] as const).map(group =>
  ({ id: group, name: group, group, state: 'running', health: null }))
const services = [...rows, ...Array.from({ length: 16 }, (_, i) => ({ ...rows[3], id: String(i), name: 'service-' + i }))]
const floor = walkLayout([], serverRacks(services))

test('server racks are stable, grouped, separated and accessible from the lobby', () => {
  assert.deepEqual(serverRacks(services), serverRacks([...services].reverse()))
  assert.deepEqual(floor.racks.map(r => r.group), ['Core', 'Core', 'Core', 'Infrastructure', 'Optional'])
  assert.equal(floor.racks.flatMap(r => r.blades).length, 19)
  for (let x = 0; x < 4; x += 0.1) assert.ok(floor.clear({ x, z: floor.front / 2 }))
  assert.ok(!floor.clear({ x: 1.8, z: 1 }))
  for (const [i, rack] of floor.racks.entries()) {
    assert.ok(!floor.clear(rack))
    assert.ok(rack.z > rack.depth / 2 && rack.z + rack.depth / 2 < floor.front)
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
