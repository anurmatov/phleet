import { test } from 'node:test'
import assert from 'node:assert/strict'
import { Euler, PerspectiveCamera, Ray, Vector3 } from 'three'
import { officeLayout } from './officeState.ts'
import { serverBoardView, serverDoorView, serverLight, serverRacks, serverView, targetAt, walkLayout } from './walkLayout.ts'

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

test('health panel is solid, front-facing and reachable only with racks, including portrait', () => {
  const panel = floor.serverBoard
  assert.deepEqual(panel, { name: '#server-board', x: 3.3, y: 1.66, z: floor.loungeStart + 0.15, width: 2.72, height: 1.36 })
  assert.ok(!walkLayout(agents).targets.some(t => t.name === panel.name))
  assert.ok(!floor.clear({ x: panel.x, z: panel.z + 0.2 }))
  const bounds = floor.clickTargets.find(t => t.name === panel.name)!.bounds
  const back = new Ray(new Vector3(panel.x, panel.y, panel.z - 1), new Vector3(0, 0, 1))
  assert.equal(targetAt(floor.clickTargets, back), null)
  for (const aspect of [0.4, 0.45, 0.6, 0.8, 1, 1.6]) {
    const fov = aspect < 0.8 ? 88 : 72
    for (const view of [serverDoorView(floor.serverBay, aspect), serverBoardView(panel.z, aspect, fov)]) {
      assert.ok(floor.clear(view))
      const camera = new PerspectiveCamera(fov, aspect, 0.04, 90)
      camera.position.set(view.x, 1.58, view.z)
      camera.rotation.set(view.pitch, view.yaw, 0, 'YXZ')
      camera.updateMatrixWorld()
      const ray = new Ray(camera.position, camera.getWorldDirection(new Vector3()))
      assert.equal(targetAt(floor.clickTargets, ray, 4, floor.serverBay.depth), panel.name)
      for (const x of [bounds.min.x, bounds.max.x]) for (const y of [bounds.min.y, bounds.max.y]) {
        const point = new Vector3(x, y, bounds.max.z).project(camera)
        assert.ok(Math.abs(point.x) < 1 && Math.abs(point.y) < 1)
      }
    }
  }
})

test('portrait doorway shows the first rack alongside the health board', () => {
  const room = walkLayout(agents, serverRacks(rows))
  const view = serverDoorView(room.serverBay, 0.45)
  const camera = new PerspectiveCamera(88, 0.45, 0.04, 90)
  camera.position.set(view.x, 1.58, view.z)
  camera.rotation.set(view.pitch, view.yaw, 0, 'YXZ')
  camera.updateMatrixWorld()
  assert.ok(room.clear(view))
  for (const side of [-1, 1]) {
    const corner = new Vector3(4.79, 2.92, room.racks[0].z + side * 0.71).project(camera)
    assert.ok(Math.abs(corner.x) < 1 && Math.abs(corner.y) < 1)
  }
})
