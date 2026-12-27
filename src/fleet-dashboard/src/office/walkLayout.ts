import { Box3, Ray, Vector3 } from 'three'
import type { OfficeAgent } from './officeState.ts'

export const entrance = 7.5

export interface Spot {
  x: number
  z: number
}
interface Bay extends Spot {
  title: string
  depth: number
}
interface Desk extends Spot {
  name: string
  lounge: Spot
}
interface Target {
  name: string
  bounds: Box3
}
interface Block extends Spot {
  width: number
  depth: number
}

export function walkLayout(agents: readonly OfficeAgent[]) {
  const groups = new Map<string, OfficeAgent[]>()
  for (const a of agents) {
    const role = a.agent.role?.trim().toUpperCase() || 'TEAM'
    if (!groups.has(role)) groups.set(role, [])
    groups.get(role)!.push(a)
  }
  const teams = [...groups].flatMap(([role, team]) =>
    Array.from({ length: Math.ceil(team.length / 4) }, (_, i) => ({ role, members: team.slice(i * 4, i * 4 + 4) })),
  )
  const desks: Desk[] = []
  const bays: Bay[] = []
  const glass: Block[] = []
  const solids: Block[] = []
  const targets: Target[] = []
  const rowDepth = (i: number) => 1 + 2.4 * Math.max(teams[i].members.length, teams[i + 1]?.members.length ?? 0)
  const loungeStart = -teams.reduce((sum, _, i) => (i % 2 ? sum : sum + rowDepth(i)), 0)
  let start = 0
  for (let i = 0; i < teams.length; i += 2) {
    const depth = rowDepth(i)
    const z = start - depth / 2
    for (const [offset, { role, members }] of teams.slice(i, i + 2).entries()) {
      const side = offset ? 1 : -1
      const x = side * 1.8
      bays.push({ x, z, depth, title: String(bays.length + 1).padStart(2, '0') + '   ' + role })
      // Two glass panels flank a 1.8 m opening onto the central aisle.
      for (const sign of [-1, 1]) {
        glass.push({ x, z: z + (sign * (depth + 1.8)) / 4, width: 0.08, depth: (depth - 1.8) / 2 })
      }
      glass.push({ x: side * 4, z: start, width: 4.4, depth: 0.08 })
      if (!teams[i + 2 + offset]) {
        glass.push({ x: side * 4, z: start - depth, width: 4.4, depth: 0.08 })
      }
      for (const [j, a] of members.entries()) {
        const name = a.agent.agentName
        const deskZ = z + ((members.length - 1) / 2 - j) * 2.4
        const lounge = { x: ((desks.length % 8) - 3.5) * 1.12, z: loungeStart - 2 - Math.floor(desks.length / 8) * 1.6 }
        desks.push({ name, x: side * 5, z: deskZ, lounge })
        solids.push({ x: side * 4.6, z: deskZ, width: 1.8, depth: 1.94 })
        targets.push({
          name,
          bounds: new Box3().setFromCenterAndSize(new Vector3(side * 4.7, 1.15, deskZ), new Vector3(1.65, 2.3, 2)),
        })
        if (a.mode === 'lounge') {
          targets.push({
            name,
            bounds: new Box3().setFromCenterAndSize(new Vector3(lounge.x, 0.85, lounge.z), new Vector3(0.7, 1.7, 0.7)),
          })
        }
      }
    }
    start -= depth
  }
  const back = loungeStart - 4 - Math.ceil(agents.length / 8) * 1.6
  const bar = { x: -3, z: back + 1.3, width: 4, depth: 1 }
  const sofa = { x: 3, z: back + 1.3, width: 3.8, depth: 1.2 }
  const obstacles = [...glass, ...solids, bar, sofa]
  function clear({ x, z }: Spot) {
    return (
      Math.abs(x) < 5.95 &&
      z > back + 0.25 &&
      z < entrance - 0.25 &&
      !obstacles.some((b) => Math.abs(x - b.x) < b.width / 2 + 0.24 && Math.abs(z - b.z) < b.depth / 2 + 0.24)
    )
  }
  return { bays, desks, glass, targets, back, loungeStart, bar, sofa, clear }
}

export type Floor = ReturnType<typeof walkLayout>

// Each frame moves less than the camera radius. Resolve axes separately to slide along walls.
export function move(floor: Floor, p: Spot, dx: number, dz: number) {
  if (floor.clear({ x: p.x + dx, z: p.z })) p.x += dx
  if (floor.clear({ x: p.x, z: p.z + dz })) p.z += dz
}

export function deskView(desk: Spot) {
  return { x: Math.sign(desk.x) * 2.85, z: desk.z, yaw: (-Math.sign(desk.x) * Math.PI) / 2, pitch: -0.14 }
}

// Touch can pick a visible desk across the room. Keyboard interaction is local.
export function targetAt(targets: readonly Target[], ray: Ray, range = 2.6) {
  const hit = new Vector3()
  let name: string | null = null
  for (const target of targets) {
    if (!ray.intersectBox(target.bounds, hit)) continue
    const distance = ray.origin.distanceTo(hit)
    if (distance > range) continue
    range = distance
    name = target.name
  }
  return name
}
