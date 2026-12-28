import { test } from 'node:test'
import assert from 'node:assert/strict'
import { Ray, Vector3 } from 'three'
import { officeLayout, type Turn } from './officeState.ts'
import { targetAt, walkLayout } from './walkLayout.ts'
import { advance, journey, phoneVisible, syncJourneys } from './walkMotion.ts'

const roster = Array.from({ length: 38 }, (_, i) => ({
  agentName: 'agent-' + i, role: 'team-' + Math.floor(i / 7), effectiveStatus: 'idle', model: null, currentTaskId: null,
}))
const idle = officeLayout(roster, [], []).agents
const room = walkLayout(idle)

test('every lounge route uses the assigned doorway and clears glass, desks and other furniture', () => {
  // Include spare overflow seats as well as every assigned seat.
  assert.ok(room.seats.length >= room.desks.length)
  for (const [i, lounge] of room.seats.entries()) {
    const desk = { ...room.desks[i % room.desks.length], lounge }
    const rest = journey(desk, room.loungeStart, 'lounge')
    const walk = journey(desk, room.loungeStart, 'work', rest)
    assert.ok(walk.path.includes(desk.door))
    const end = walk.path.at(-1)!
    while (walk.next < walk.path.length) {
      advance(walk, 1 / 60, false)
      // Only the two endpoint seats themselves may occupy the path.
      if (Math.hypot(walk.x - rest.x, walk.z - rest.z) < 1.05 || Math.hypot(walk.x - end.x, walk.z - end.z) < 0.65) continue
      assert.ok(room.clear(walk), desk.name + ' ' + desk.lounge.pose + ' at ' + walk.x + ',' + walk.z)
    }
  }
})

test('mount places immediately; both directions interpolate, survive rebuilds and arrive', () => {
  const desk = room.desks[0]
  let current = journey(desk, room.loungeStart, 'lounge')
  assert.equal(current.path.length, 0)
  assert.equal(current.x, desk.lounge.x)
  for (const mode of ['work', 'lounge'] as const) {
    const next = journey(desk, room.loungeStart, mode, current)
    assert.equal(next.x, current.x)
    advance(next, 0.1, false)
    assert.equal(next.x, current.x) // Stand before stepping.
    advance(next, 0.15, false)
    assert.ok(next.next < next.path.length)
    assert.ok(Math.abs(Math.hypot(next.x - current.x, next.z - current.z) - 0.36) < 1e-6)
    assert.equal(journey(desk, room.loungeStart, mode, next), next)
    advance(next, 100, false)
    assert.equal(next.next, next.path.length)
    const snapped = journey(desk, room.loungeStart, mode)
    assert.deepEqual([next.x, next.z, next.yaw], [snapped.x, snapped.z, snapped.yaw])
    current = next
  }
})

test('a mid-walk task reversal preserves position and reduced motion immediately settles', () => {
  const desk = room.desks[2]
  const home = journey(desk, room.loungeStart, 'lounge')
  const walk = journey(desk, room.loungeStart, 'work', home)
  advance(walk, 2, false)
  const back = journey(desk, room.loungeStart, 'lounge', walk)
  assert.deepEqual([back.x, back.z], [walk.x, walk.z])
  advance(back, 0, true)
  assert.equal(back.next, back.path.length)
  assert.deepEqual([back.x, back.z], [home.x, home.z])
  advance(walk, 0, true)
  assert.ok(walk.bounds.isEmpty())
})

test('reticle and click bounds move with the walker rather than the destination seat', () => {
  const agents = officeLayout([{ ...roster[0], effectiveStatus: 'busy' }], [], []).agents
  const busy = walkLayout(agents)
  const name = roster[0].agentName
  const prior = syncJourneys(busy, new Map([[name, agents[0]]]))
  const floor = walkLayout([idle[0]])
  const j = syncJourneys(floor, new Map([[name, idle[0]]]), prior).get(name)!
  while (j.x < -0.01) advance(j, 0.02, false)
  const ray = new Ray(new Vector3(j.x - 1, 1.3, j.z), new Vector3(1, 0, 0))
  for (const targets of [floor.targets, floor.clickTargets]) assert.equal(targetAt(targets, ray), name)
  advance(j, 0.6, false)
  assert.equal(targetAt(floor.targets, ray), null)
  ray.origin.z = j.z
  assert.equal(targetAt(floor.targets, ray), name)
  advance(j, 0, true)
  assert.equal(targetAt(floor.targets, ray), null)
})

test('handoffs use active peer senders or the preceding peer in the same workflow run', () => {
  const turn: Turn = { id: 2, kind: 'turn', agent: 'agent-0', sender: 'AGENT-1', origin: 'relay',
    status: 'running', lastStep: null, namespace: 'test', runId: 'review' }
  const cue = (...turns: Turn[]) => officeLayout(roster, turns, []).agents[0].handoff
  assert.equal(cue(turn), 'agent-1')
  const review = { ...turn, origin: 'workflow', sender: null } as const
  const prior = { ...review, id: 1, agent: 'agent-2', status: 'done' } as const
  assert.equal(cue(review, prior), 'agent-2')
  assert.ok(!cue(review, { ...prior, namespace: 'other' }))
  assert.ok(!cue({ ...turn, origin: 'chat' }))
  assert.ok(!cue({ ...turn, status: 'done' }))
})

test('only the outbound walker uses a phone, never the lounge or seated worker', () => {
  for (const desk of room.desks) {
    const home = journey(desk, room.loungeStart, 'lounge')
    assert.equal(phoneVisible(home), false)
    const work = journey(desk, room.loungeStart, 'work', home)
    assert.equal(phoneVisible(work), false) // Still rising.
    advance(work, 1, false)
    assert.equal(phoneVisible(work), true)
    advance(work, 100, false)
    assert.equal(phoneVisible(work), false)
    const back = journey(desk, room.loungeStart, 'lounge', work)
    advance(back, 0.5, false)
    assert.equal(phoneVisible(back), false)
    assert.ok(back.stride > 0)
    advance(back, 100, false)
    assert.equal(phoneVisible(back), false)
  }
})

test('a quick reply holds position and phone for two seconds, then returns hands free', () => {
  const desk = room.desks[0]
  const home = journey(desk, room.loungeStart, 'lounge')
  const work = journey(desk, room.loungeStart, 'work', home)
  advance(work, 1.2, false)
  const back = journey(desk, room.loungeStart, 'lounge', work)
  advance(back, 1.9, false)
  assert.equal(phoneVisible(back), true)
  assert.deepEqual([back.x, back.z, back.yaw], [work.x, work.z, work.yaw])
  assert.ok(back.bounds.containsPoint(new Vector3(work.x, 1, work.z)))
  assert.equal(journey(desk, room.loungeStart, 'lounge', back), back)
  advance(back, 0.2, false)
  assert.equal(phoneVisible(back), false)
  assert.ok(back.stride > 0)
  const reduced = journey(desk, room.loungeStart, 'lounge', work)
  advance(reduced, 0, true)
  assert.equal(phoneVisible(reduced), false)
  assert.equal(reduced.next, reduced.path.length)
})
