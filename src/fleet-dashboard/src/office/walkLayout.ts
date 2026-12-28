import type { Container } from '../components/ContainersView.tsx'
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
export interface Desk extends Spot {
  door: Spot
  name: string
  lounge: Seat
}
interface Target {
  name: string
  bounds: Box3
  lounge?: boolean
}
interface Block extends Spot {
  width: number
  depth: number
}

export const board = { name: '#workflows', x: -3.98, y: 1.55, z: 0.15, width: 4.12, height: 2.06 }

export const usageBoard = { ...board, name: '#usage', x: -board.x }
export const usageView = { x: usageBoard.x, z: usageBoard.z + 2.5, yaw: 0, pitch: 0 }

export type Seat = Spot & { yaw: number; pose: 'nap' | 'sit' | 'cafe' | 'bar' | 'smoke' | 'talk' }

export function loungeTier(minutes: number | null) {
  if (minutes === null) return null
  if (minutes < 10) return 'bar'
  if (minutes < 30) return 'cafe'
  if (minutes < 180) return 'smoke'
  return 'nap'
}

export type LoungeOverrides = Record<string, NonNullable<ReturnType<typeof loungeTier>>>

export function idleOverrides(agents: readonly OfficeAgent[], overrides: LoungeOverrides) {
  const entries = Object.entries(overrides)
  const idle = entries.filter(([name]) => agents.some(a => a.agent.agentName === name && a.mode === 'lounge'))
  return idle.length === entries.length ? overrides : Object.fromEntries(idle)
}

function loungeLayout(start: number, count: number) {
  // Six sofa spots, twelve café chairs, two at the bar and two by the window.
  const back = start - 13 - Math.ceil(Math.max(0, count - 22) / 8) * 3.6
  const bar = { x: -3, z: back + 1.3, width: 4, depth: 1 }
  const sofas = [-1, 1].flatMap(side => [2.5, 6.6].map(offset =>
    ({ x: side * 5.44, z: start - offset, width: 1.36, depth: 3.6 })))
  const tables = [{ x: -2.3, z: start - 3 }, { x: 2.3, z: start - 3 }, { x: 0, z: start - 7.3 }]
  const ring = (center: Spot, pose: 'cafe' | 'talk', offset: number) =>
    Array.from({ length: 4 }, (_, i): Seat => {
      const yaw = offset + i * Math.PI / 2
      return { x: center.x - Math.sin(yaw) * 1.13, z: center.z - Math.cos(yaw) * 1.13, yaw, pose }
    })
  const seats: Seat[] = []
  for (const side of [-1, 1]) {
    const yaw = -side * Math.PI / 2
    seats.push({ x: side * 5.4, z: start - 2.5, yaw, pose: 'nap' })
    seats.push(...ring(tables[side < 0 ? 0 : 1], 'cafe', 0))
    seats.push({ x: -3 + side * 0.9, z: bar.z + 1, yaw: Math.PI + side * 0.32, pose: 'bar' })
    seats.push({ x: 3.6 + side * 0.95, z: back + 1.8, yaw: yaw - side * 0.48, pose: 'smoke' })
    for (const dz of [-0.78, 0.78]) seats.push({ x: side * 5.36, z: start - 6.6 + dz, yaw, pose: 'sit' })
  }
  seats.push(...ring(tables[2], 'cafe', 0))
  for (let row = 0; seats.length < count; row++) {
    for (const side of [-1, 1]) seats.push(...ring({ x: side * 2.9, z: start - 10.5 - row * 3.6 }, 'talk', Math.PI / 4))
  }
  return { seats, tables, sofas, bar, back }
}

export const serverBoard = { name: '#server-board', x: 3.3, y: 1.66, width: 2.72, height: 1.36 }

export function serverBoardView(z: number, aspect: number, fov: number) {
  const distance = Math.max(1.5, (serverBoard.width / 2 + 0.16) / (aspect * Math.tan(fov * Math.PI / 360)))
  return { x: serverBoard.x, z: z + distance, yaw: 0, pitch: Math.atan2(serverBoard.y - 1.58, distance) }
}

export const serverRoom = '#servers'
export const serverKey = (id: string) => '#server:' + id

export function serverLight(row: Pick<Container, 'state' | 'health'>) {
  if (row.state !== 'running') return 'off'
  return row.health === 'unhealthy' ? 'warning' : 'on'
}

export function serverRacks(rows: readonly Pick<Container, 'id' | 'name' | 'group' | 'state' | 'health'>[]) {
  return ['Core', 'Infrastructure', 'Optional'].flatMap(group => {
    const members = rows.filter(row => row.group === group).sort((a, b) => a.name.localeCompare(b.name))
    return Array.from({ length: Math.ceil(members.length / 8) }, (_, i) => ({
      group,
      blades: members.slice(i * 8, i * 8 + 8).map((row, slot) => ({
        key: serverKey(row.id), name: row.name, light: serverLight(row), y: 2.55 - slot * 0.29,
      })),
    }))
  })
}

export function serverDoorView(bay: { z: number; depth: number }, aspect: number) {
  // Look diagonally through the doorway, keeping the wall and first rack in view.
  // Step back along the glass in portrait to fit the rack beside the panel.
  const offset = aspect < 0.8 ? 2.55 : 0.55
  const yaw = -Math.min(Math.atan2(2, bay.depth / 2 + offset - 0.15), aspect * 0.77)
  return { x: 2.1, z: bay.z + offset, yaw, pitch: 0.02 }
}

export function serverView(z: number, y: number) {
  return { x: 3, z, yaw: -Math.PI / 2, pitch: Math.atan2(y - 1.58, 1.8) }
}

export function walkLayout(agents: readonly OfficeAgent[], servers: ReturnType<typeof serverRacks> = [], overrides: LoungeOverrides = {}) {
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
  const serverStart = -teams.reduce((sum, _, i) => (i % 2 ? sum : sum + rowDepth(i)), 0)
  // Reserve the last hallway bay while the container inventory loads.
  const depth = Math.max(7.5, servers.length * 1.65 + 0.6)
  const serverBay = { z: serverStart - depth / 2, depth }
  const loungeStart = serverStart - depth
  // Size for a full roster without the two smoke spots so the room never resizes as agents go idle.
  const { seats, tables, sofas, bar, back } = loungeLayout(loungeStart, agents.length + 2)
  // Explicit idle choices get first pick, then automatic tiers, then overflow.
  const free = [...seats]
  const assigned = new Map<string, Seat>()
  function take(a: OfficeAgent, seat: Seat) {
    assigned.set(a.agent.agentName, seat)
    free.splice(free.indexOf(seat), 1)
  }
  for (const a of agents) {
    const pose = overrides[a.agent.agentName]
    if (a.mode !== 'lounge' || !pose) continue
    const seat = free.find(s => s.pose === pose)
    if (seat) take(a, seat)
  }
  for (const a of agents) {
    if (assigned.has(a.agent.agentName)) continue
    const tier = loungeTier(a.idleMinutes)
    const seat = free.find(s => s.pose === tier)
    if (seat) take(a, seat)
  }
  for (const a of agents) {
    const tier = loungeTier(a.idleMinutes)
    if (!tier || assigned.has(a.agent.agentName)) continue
    const nearby = tier === 'bar' ? 'cafe' : 'sit'
    take(a, free.find(s => s.pose === nearby)
      ?? (tier === 'nap' ? free.find(s => s.pose === 'smoke') : undefined)
      ?? free.find(s => s.pose === 'talk' || s.pose === 'cafe')
      ?? free.find(s => s.pose !== 'smoke')!)
  }
  agents.forEach((a, i) => {
    if (!assigned.has(a.agent.agentName)) take(a, free.includes(seats[i]) ? seats[i] : free[0])
  })
  const panel = { ...serverBoard, z: loungeStart + 0.15 }
  const loungeBoard = { name: board.name, x: -0.4, y: 2.45, z: back + 0.24, width: 3.44, height: 1.72 }
  for (const { name, x, y, z, width, height } of [board, usageBoard, loungeBoard, ...(servers.length ? [panel] : [])]) {
    targets.push({ name, bounds: new Box3().setFromCenterAndSize(new Vector3(x, y, z), new Vector3(width, height, 0.1)) })
    solids.push({ x, z, width, depth: 0.18 })
  }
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
        const lounge = assigned.get(name)!
        desks.push({ name, door: { x, z }, x: side * 5, z: deskZ, lounge })
        solids.push({ x: side * 5, z: deskZ, width: 0.92, depth: 1.96 },
          { x: side * 4.14, z: deskZ + 0.53, width: 0.6, depth: 0.58 })
        targets.push({
          name,
          bounds: new Box3().setFromCenterAndSize(new Vector3(side * 4.7, 1.15, deskZ), new Vector3(1.65, 2.3, 2)),
        })
        if (a.mode === 'lounge') {
          if (lounge.pose !== 'cafe') solids.push({ ...lounge, width: 0.64, depth: 0.64 })
          const nap = lounge.pose === 'nap'
          targets.push({
            name, lounge: true,
            bounds: new Box3().setFromCenterAndSize(new Vector3(lounge.x, 0.95, lounge.z), new Vector3(0.82, 1.9, nap ? 2.5 : 0.82)),
          })
        }
      }
    }
    start -= depth
  }
  const racks = servers.map((rack, i) => ({
    ...rack, x: 5.4, z: serverBay.z + (i - (servers.length - 1) / 2) * 1.65, width: 1.2, depth: 1.5,
  }))
  if (racks.length) {
    // A right-hand team in the final row already supplies the shared partition.
    if (!teams.length || teams.length % 2) glass.push({ x: 4, z: serverStart, width: 4.4, depth: 0.08 })
    glass.push({ x: 4, z: loungeStart, width: 4.4, depth: 0.08 })
    for (const side of [-1, 1]) {
      glass.push({ x: 1.8, z: serverBay.z + side * (depth + 2) / 4, width: 0.08, depth: (depth - 2) / 2 })
    }
    for (const rack of racks) {
      solids.push(rack)
      for (const blade of rack.blades) {
        targets.push({
          name: blade.key,
          bounds: new Box3().setFromCenterAndSize(new Vector3(4.8, blade.y, rack.z), new Vector3(0.02, 0.26, 1.32)),
        })
      }
    }
  }
  const obstacles = [...glass, ...solids, bar, ...sofas,
    ...tables.map(t => ({ ...t, width: 1.5, depth: 1.5 })),
    ...seats.filter(s => s.pose === 'cafe').map(seat => ({ ...seat, width: 0.64, depth: 0.64 })),
    { x: 3.6, z: back + 1.8, width: 0.5, depth: 0.5 }]
  function clear({ x, z }: Spot) {
    if (Math.abs(x) >= 5.95 || z <= back + 0.25 || z >= entrance - 0.25) return false
    for (const b of obstacles) {
      if (Math.abs(x - b.x) < b.width / 2 + 0.24 && Math.abs(z - b.z) < b.depth / 2 + 0.24) return false
    }
    return true
  }
  const clickTargets = targets.filter(t => t.lounge || t.name === board.name || t.name === usageBoard.name || t.name === serverBoard.name || t.name.startsWith('#server:'))
  return { loungeBoard, serverBoard: panel, serverBay, racks, bays, desks, glass, targets, clickTargets, back, loungeStart, bar, sofas, tables, seats, clear }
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
const hit = new Vector3()
export function targetAt(targets: readonly Target[], ray: Ray, range = 2.6, boardRange = range) {
  let name: string | null = null
  let nearest = Infinity
  for (const target of targets) {
    if (target.bounds.isEmpty() || !ray.intersectBox(target.bounds, hit)) continue
    const distance = ray.origin.distanceTo(hit)
    if (target.name === serverBoard.name && ray.direction.z >= 0) continue
    if (distance > nearest || distance > (target.name === serverBoard.name ? boardRange : range)) continue
    nearest = distance
    name = target.name
  }
  return name
}
