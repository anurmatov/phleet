import { Box3 } from 'three'
import type { Desk, Floor, Seat, Spot } from './walkLayout.ts'
import type { OfficeAgent } from './officeState.ts'

// Paths run outwards from the spine. Each row shares a doorway and an
// inside aisle. Approach chairs from the side, not through the backrest.
export function deskPath(desk: Desk) {
  const side = Math.sign(desk.x)
  const aisle = side * 2.9
  return [
    { x: 0, z: desk.door.z }, desk.door, { x: aisle, z: desk.door.z },
    { x: aisle, z: desk.z - 0.3 }, { x: side * 4.14, z: desk.z - 0.3 },
    { x: side * 4.14, z: desk.z + 0.53 },
  ]
}

// The two front tables flank the spine. The rear aisle skirts the
// central table, including for overflow conversation circles.
export function loungePath(start: number, seat: Seat): Spot[] {
  const { x, z, pose } = seat
  const side = Math.sign(x)
  const path: Spot[] = []
  const add = (x: number, z: number) => path.push({ x, z })
  if (pose === 'nap' || pose === 'sit') {
    add(side * 4.23, start - 0.85)
    add(side * 4.23, z)
  } else if (pose === 'cafe' && z > start - 5) {
    if (Math.abs(Math.sin(seat.yaw)) > 0.5) add(x, start - 0.85)
    else add(0, z)
  } else {
    add(0, start - 5.2)
    const lane = (x < -0.1 ? -1 : 1) * 2.2
    add(lane, start - 5.2)
    if (pose === 'cafe') {
      if (Math.abs(x) > 0.5) add(x, start - 5.2)
      else add(lane, z)
    } else {
      add(lane, start - 9.1)
      if (pose === 'talk') {
        add(0, start - 9.1)
        const middle = z + Math.cos(seat.yaw) * 1.13
        add(0, middle)
        add(x, middle)
      } else {
        add(side * 1.1, start - 9.1)
        add(side * 1.1, z + 0.7)
        add(x, z + 0.7)
      }
    }
  }
  path.push(seat)
  return path
}

type Mode = OfficeAgent['mode']
export type Journey = Spot & {
  mode: Mode
  seat: Seat
  yaw: number
  path: Spot[]
  junction: number
  next: number
  stride: number
  phoneSeconds: number
  rise: number
  settle: number
  from: Seat['pose']
  facing: number
  bounds: Box3
}

export function phoneVisible(j: Journey) {
  return j.next < j.path.length && !j.rise && !j.settle && (j.mode === 'work' || j.phoneSeconds > 0)
}

export function journey(desk: Desk, start: number, mode: Mode, previous?: Journey): Journey {
  const work = mode === 'work'
  const destination = work ? deskPath(desk) : loungePath(start, desk.lounge)
  const end = destination[destination.length - 1]
  const yaw = work ? Math.sign(desk.x) * Math.PI / 2 : desk.lounge.yaw
  const bounds = new Box3()
  if (!previous || mode === 'away' || previous.mode === 'away') {
    return {
      x: end.x, z: end.z, mode, seat: desk.lounge, yaw, bounds, from: desk.lounge.pose, facing: yaw,
      path: [], next: 0, junction: 0, stride: 0, phoneSeconds: 0, rise: 0, settle: 0,
    }
  }
  const { path, next, junction, seat } = previous
  const moving = next < path.length
  if (previous.mode === mode && (work || (seat.x === end.x && seat.z === end.z))) return previous
  // A task can end mid-stride. Retrace only as far as the shared junction.
  const approach = moving
    ? next <= junction ? path.slice(next, junction) : path.slice(junction + 1, next).reverse()
    : (previous.mode === 'work' ? deskPath(desk) : loungePath(start, seat)).reverse().slice(1)
  return {
    ...previous, mode, seat: desk.lounge, facing: yaw, stride: 0, rise: moving ? 0 : 1, settle: 0,
    // Finish a short reply in place before starting the return trip.
    phoneSeconds: work ? 0 : previous.mode === 'work' && moving && !previous.settle ? 2 : previous.phoneSeconds,
    from: moving ? 'talk' : previous.mode === 'work' ? 'sit' : seat.pose, next: 0, junction: approach.length, bounds,
    path: [...approach, { x: 0, z: start - 0.85 }, ...destination],
  }
}

export function advance(j: Journey, dt: number, reduced: boolean) {
  j.rise = reduced ? 0 : Math.max(0, j.rise - dt * 4)
  const hold = Math.min(dt, j.phoneSeconds)
  j.phoneSeconds = reduced ? 0 : j.phoneSeconds - hold
  dt -= hold
  let remaining = reduced ? Infinity : j.rise ? 0 : dt * 2.4
  while (j.next < j.path.length) {
    const point = j.path[j.next]
    const dx = point.x - j.x, dz = point.z - j.z
    const length = Math.hypot(dx, dz)
    if (length > 0 && !j.rise) {
      const turn = Math.atan2(dx, dz) - j.yaw
      j.yaw += Math.atan2(Math.sin(turn), Math.cos(turn)) * Math.min(1, dt * 14)
    }
    j.stride += Math.min(length, remaining)
    if (length > remaining) {
      j.x += dx * remaining / length
      j.z += dz * remaining / length
      break
    }
    j.x = point.x
    j.z = point.z
    remaining -= length
    if (!reduced && j.next === j.path.length - 1) {
      j.settle = Math.min(1, j.settle + dt * 4)
      if (j.settle < 1) break
    }
    j.next++
  }
  if (j.next === j.path.length) {
    j.yaw = j.facing
    if (j.mode === 'lounge') {
      const depth = j.seat.pose === 'nap' ? 1.25 : 0.41
      j.bounds.min.set(j.x - 0.41, 0, j.z - depth)
      j.bounds.max.set(j.x + 0.41, 1.9, j.z + depth)
    } else j.bounds.makeEmpty()
  } else {
    j.bounds.min.set(j.x - 0.38, 0, j.z - 0.38)
    j.bounds.max.set(j.x + 0.38, 1.95, j.z + 0.38)
  }
}

export function syncJourneys(floor: Floor, agents: ReadonlyMap<string, OfficeAgent>, prior?: Map<string, Journey>) {
  const journeys = new Map<string, Journey>()
  for (const desk of floor.desks) {
    const j = journey(desk, floor.loungeStart, agents.get(desk.name)!.mode, prior?.get(desk.name))
    journeys.set(desk.name, j)
    if (j.next === j.path.length) continue
    const lounge = floor.targets.find(t => t.lounge && t.name === desk.name)
    if (lounge) lounge.bounds = j.bounds
    else {
      const target = { name: desk.name, bounds: j.bounds }
      floor.targets.push(target)
      floor.clickTargets.push(target)
    }
  }
  return journeys
}
