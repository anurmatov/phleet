import {
  BoxGeometry,
  CanvasTexture,
  Color,
  DirectionalLight,
  Fog,
  HemisphereLight,
  InstancedMesh,
  Matrix4,
  Mesh,
  MeshBasicMaterial,
  MeshLambertMaterial,
  PlaneGeometry,
  Scene,
  SRGBColorSpace,
  type Vector3,
} from 'three'
import { drawServerBoard, type ServerSummary } from './serverBoard'
import { drawUsage, type UsageBoardData } from './usageBoard'
import { board, usageBoard, entrance, type Floor } from './walkLayout'
import type { WorkflowSummary } from '../types'
import { formatElapsed } from '../chatTranscript'
import { deskPath, type Journey } from './walkMotion'
import { furnishLounge } from './lounge'
import { shortLabel, type OfficeAgent } from './officeState'

const trim = '#203248',
  teal = '#57f6cc',
  amber = '#ffc565',
  oak = '#da9961'

function fitText(ctx: CanvasRenderingContext2D, text: string, maxWidth: number) {
  if (ctx.measureText(text).width <= maxWidth) return text
  const chars = Array.from(text)
  while (chars.length > 1 && ctx.measureText(chars.join('') + '…').width > maxWidth) chars.pop()
  return chars.join('') + '…'
}

function paintNameplate(ctx: CanvasRenderingContext2D, name: string, detail: string, color: string, workflowTitle?: string) {
  const { width, height } = ctx.canvas
  ctx.fillStyle = '#0a1627'
  ctx.fillRect(0, 0, width, height)
  ctx.fillStyle = color
  ctx.fillRect(0, 0, 8, height)
  ctx.textAlign = 'center'
  ctx.textBaseline = 'middle'
  if (workflowTitle) {
    ctx.fillStyle = color
    ctx.font = 'bold ' + Math.round(height * 0.28) + 'px sans-serif'
    ctx.fillText(name, width / 2, height * 0.25, width - 32)
    if (detail) {
      ctx.fillStyle = '#dbe8fe'
      ctx.font = '500 ' + Math.round(height * 0.18) + 'px sans-serif'
      ctx.fillText(detail, width / 2, height * 0.55, width - 32)
    }
    ctx.fillStyle = teal
    ctx.shadowColor = teal
    ctx.shadowBlur = 8
    ctx.font = 'bold ' + Math.round(height * 0.19) + 'px sans-serif'
    ctx.fillText(fitText(ctx, workflowTitle, width - 32), width / 2, height * 0.82, width - 32)
    ctx.shadowColor = 'transparent'
    ctx.shadowBlur = 0
  } else {
    ctx.fillStyle = color
    ctx.font = 'bold ' + Math.round(height * (detail ? 0.42 : 0.56)) + 'px sans-serif'
    ctx.fillText(name, width / 2, height * (detail ? 0.34 : 0.52), width - 40)
    if (detail) {
      ctx.fillStyle = '#dbe8fe'
      ctx.font = '500 ' + Math.round(height * 0.24) + 'px sans-serif'
      ctx.fillText(detail, width / 2, height * 0.76, width - 32)
    }
  }
}

export function buildScene(floor: Floor, agents: ReadonlyMap<string, OfficeAgent>, journeys: Map<string, Journey>) {
  const scene = new Scene()
  scene.background = new Color('#253955')
  scene.fog = new Fog('#304260', 12, 52)
  const sky = new HemisphereLight('#e4f6ff', '#b29187', 2)
  const sun = new DirectionalLight('#fff1d8', 1.6)
  sun.position.set(4, 8, 5)
  scene.add(sky, sun)
  const cube = new BoxGeometry()
  const plane = new PlaneGeometry()
  const solid = new MeshLambertMaterial()
  const lit = new MeshBasicMaterial()
  const glass = new MeshBasicMaterial({ color: '#68cffa', transparent: true, opacity: 0.12, depthWrite: false })
  const ceiling = new MeshBasicMaterial()
  const textures: CanvasTexture[] = []
  type Material = MeshLambertMaterial | MeshBasicMaterial
  const batches = new Map<Material, { matrix: Matrix4; color: Color }[]>()
  const animate: ((time: number) => void)[] = []
  const displays: ((a: ReadonlyMap<string, OfficeAgent>, tick: number) => void)[] = []

  // Batch the fixed furniture, trim and architectural details by material.
  function box(x: number, y: number, z: number, w: number, h: number, d: number, color: string, material: Material = solid) {
    if (!batches.has(material)) batches.set(material, [])
    batches.get(material)!.push({ matrix: new Matrix4().makeScale(w, h, d).setPosition(x, y, z), color: new Color(color) })
  }
  function surface(x: number, y: number, z: number, yaw: number, w: number, h: number, pixels = 512) {
    const canvas = document.createElement('canvas')
    canvas.width = pixels
    canvas.height = Math.round((pixels * h) / w)
    const ctx = canvas.getContext('2d')!
    const texture = new CanvasTexture(canvas)
    texture.colorSpace = SRGBColorSpace
    texture.anisotropy = 4
    textures.push(texture)
    const mesh = new Mesh(plane, new MeshBasicMaterial({ map: texture }))
    mesh.position.set(x, y, z)
    mesh.rotation.y = yaw
    mesh.scale.set(w, h, 1)
    scene.add(mesh)
    return { ctx, texture, mesh }
  }
  function sign(text: string, x: number, y: number, z: number, yaw: number, w: number, h: number, color = teal, detail = '') {
    const { ctx, mesh } = surface(x, y, z, yaw, w, h)
    const { width, height } = ctx.canvas
    ctx.fillStyle = '#0a1627'
    ctx.fillRect(0, 0, width, height)
    ctx.fillStyle = color
    ctx.fillRect(0, 0, 8, height)
    ctx.textAlign = 'center'
    ctx.textBaseline = 'middle'
    ctx.font = 'bold ' + Math.round(height * (detail ? 0.42 : 0.56)) + 'px sans-serif'
    ctx.fillText(text, width / 2, height * (detail ? 0.34 : 0.52), width - 40)
    if (detail) {
      ctx.font = '500 ' + Math.round(height * 0.24) + 'px sans-serif'
      ctx.fillStyle = '#dbe8fe'
      ctx.fillText(detail, width / 2, height * 0.76, width - 32)
    }
    return mesh
  }
  function plant(x: number, z: number) {
    box(x, 0.23, z, 0.48, 0.46, 0.48, '#c47858')
    box(x, 0.47, z, 0.54, 0.09, 0.54, '#f8ba82')
    for (let i = -1; i <= 1; i++) {
      box(x + i * 0.18, 0.8, z + i * 0.13, 0.22, 1.1 - Math.abs(i) * 0.46, 0.24, ['#2f977d', '#76c777', '#489967'][i + 1])
    }
  }
  const length = entrance - floor.back,
    center = entrance - length / 2
  box(0, -0.08, center, 12.4, 0.16, length, '#485b71')
  box(0, 3.68, center, 12.4, 0.16, length, '#9cabbc')
  for (const side of [-1, 1]) {
    box(side * 6.3, 1.8, center, 0.2, 3.6, length, '#668099')
    box(side * 1.57, 0.009, center, 0.038, 0.012, length, teal, lit)
    box(side * 1.57, 3.56, center, 0.075, 0.08, length, trim)
    plant(side * 5.6, 0.68)
    plant(side * 5.65, floor.back + 0.65)
  }
  for (let z = entrance - 1.5; z > floor.back; z -= 2) {
    box(0, 0.003, z, 12.4, 0.005, 0.018, trim)
    for (const x of [-4, 0, 4]) {
      box(x, 3.57, z, 1.75, 0.06, 0.64, trim)
      box(x, 3.53, z, 1.62, 0.025, 0.53, '#ffffff', ceiling)
    }
  }
  for (const z of [entrance, floor.back]) box(0, 1.8, z, 12.4, 3.6, 0.16, '#314661')
  sign('phleet', 0, 2.05, entrance - 0.12, Math.PI, 2.5, 0.84)
  box(0, 1.54, entrance - 0.12, 2.5, 0.04, 0.04, teal, lit)
  // Lobby canopy faces the entrance.
  sign('phleet', 0, 2.92, 0, 0, 2.25, 0.6)
  box(0, 3.44, 0, 2.42, 0.05, 0.18, teal, lit)
  for (const x of [-1, 1]) box(x, 3.32, 0, 0.04, 0.2, 0.04, trim)
  for (const b of floor.glass) {
    box(b.x, 1.72, b.z, b.width, 3.44, b.depth, '#ffffff', glass)
    for (const y of [0.08, 1, 3.38]) box(b.x, y, b.z, b.width + 0.02, y === 1 ? 0.035 : 0.14, b.depth + 0.02, trim)
    for (const edge of [-1, 1]) {
      box(b.x + (edge * (b.width - 0.08)) / 2, 1.72, b.z + (edge * (b.depth - 0.08)) / 2, 0.1, 3.44, 0.1, trim)
    }
  }
  for (const bay of floor.bays) {
    const side = Math.sign(bay.x)
    const color = side < 0 ? teal : '#9ecaff'
    box(side * 4, 0.01, bay.z, 4.32, 0.02, bay.depth - 0.08, side < 0 ? '#407077' : '#525984')
    box(bay.x, 3, bay.z, 0.1, 0.8, 1.8, trim)
    box(bay.x, 2.6, bay.z, 0.13, 0.04, 1.8, color, lit)
    sign(bay.title, bay.x - side * 0.07, 2.98, bay.z, (-side * Math.PI) / 2, 1.78, 0.36, color)
    sign(bay.title, side * 3.95, 2.88, bay.z + bay.depth / 2 + 0.065, 0, 3.55, 0.54, color)
    for (let z = bay.z - bay.depth / 2 + 0.3; z < bay.z + bay.depth / 2; z += 0.45) {
      box(side * 6.13, 1.8, z, 0.12, 3.6, 0.13, '#3e5169')
    }
  }

  let healthPanel: ReturnType<typeof surface> | undefined
  let lastInventory: ServerSummary | undefined
  if (floor.racks.length) {
    const cyan = '#61eaff'
    const panel = floor.serverBoard
    box(panel.x, panel.y, panel.z - 0.05, panel.width + 0.12, panel.height + 0.12, 0.09, trim)
    box(panel.x, panel.y + panel.height / 2 + 0.025, panel.z, panel.width, 0.018, 0.01, cyan, lit)
    healthPanel = surface(panel.x, panel.y, panel.z, 0, panel.width, panel.height, 1536)
    const yaw = -Math.PI / 2
    const { z: mid, depth } = floor.serverBay
    box(4, 0.01, mid, 4.3, 0.02, depth - 0.2, '#193e60')
    box(1.8, 3, mid, 0.12, 0.84, 2, trim)
    sign('SERVER ROOM', 1.73, 3, mid, yaw, 1.96, 0.42, cyan)
    sign('SERVER ROOM', 3.7, 2.95, mid + depth / 2 + 0.08, 0, 3.1, 0.48, cyan)
    for (const y of [0.03, 3.48]) box(4.45, y, mid, 0.07, 0.02, depth - 0.2, cyan, lit)
    for (const rack of floor.racks) {
      const { x, z, width, depth } = rack
      box(x, 1.56, z, width, 3.12, depth, '#0b1726')
      sign(rack.group, 4.79, 2.92, z, yaw, 1.32, 0.26, cyan)
      for (const side of [-1, 1]) box(4.79, 1.55, z + side * 0.71, 0.06, 3.1, 0.04, cyan, lit)
      for (const { name, light, y } of rack.blades) {
        const { ctx } = surface(4.79, y, z, yaw, 1.32, 0.26)
        const h = ctx.canvas.height
        ctx.fillStyle = light === 'off' ? '#10151c' : '#1b334a'
        ctx.fillRect(0, 0, 512, h)
        ctx.fillStyle = light === 'off' ? '#95a0ae' : '#e0f8ff'
        ctx.font = 'bold 36px monospace'
        ctx.textBaseline = 'middle'
        ctx.fillText(shortLabel(name, 24), 24, h / 2, 384)
        const led = new Mesh(plane, new MeshBasicMaterial({ color: light === 'off' ? '#526072' : '#36ffa1' }))
        led.position.set(4.785, y, z + 0.52)
        led.rotation.y = yaw
        led.scale.set(0.16, 0.065, 1)
        scene.add(led)
        if (light === 'warning') animate.push(t => led.material.color.setRGB(1, 0.16 + 0.15 * Math.sin(t * 5), 0.01))
      }
    }
  }

  const rear = floor.loungeBoard
  for (const { x, y, z, width, height } of [board, usageBoard, rear]) {
    box(x, y, z - 0.08, width + 0.16, height + 0.16, 0.12, trim)
    box(x, y + height / 2 + 0.04, z, width, 0.04, 0.06, teal, lit)
  }
  const usagePanel = surface(usageBoard.x, usageBoard.y, usageBoard.z, 0, usageBoard.width, usageBoard.height, 1536)
  const panel = surface(board.x, board.y, board.z, 0, board.width, board.height, 1536)
  const mirror = new Mesh(plane, new MeshBasicMaterial({ map: panel.texture }))
  mirror.position.set(rear.x, rear.y, rear.z)
  mirror.scale.set(rear.width, rear.height, 1)
  scene.add(mirror)
  function updateBoard(running: readonly WorkflowSummary[], waiting: readonly WorkflowSummary[]) {
    const rows = [...waiting, ...running]
    const page = Math.floor(Date.now() / 8000) % Math.max(1, Math.ceil(rows.length / 7))
    const shown = rows.slice(page * 7, page * 7 + 7)
    const ctx = panel.ctx
    ctx.fillStyle = '#081526'
    ctx.fillRect(0, 0, 1536, 768)
    ctx.fillStyle = teal
    ctx.font = 'bold 60px sans-serif'
    ctx.fillText(`WORKFLOWS · ${running.length} running · ${waiting.length} waiting`, 48, 90)
    ctx.font = 'bold 31px sans-serif'
    ctx.fillStyle = '#96b3d6'
    if (!rows.length) ctx.fillText('All quiet — no active workflows', 48, 205)
    else {
      ctx.fillText('WORKFLOW', 48, 160)
      ctx.fillText('PHASE', 760, 160)
      ctx.fillText('TARGET', 1120, 160)
      ctx.fillText('ELAPSED', 1330, 160)
    }
    shown.forEach((wf, i) => {
      const y = 224 + i * 80
      const pending = page * 7 + i < waiting.length
      ctx.fillStyle = '#112944'
      ctx.fillRect(30, y - 42, 1476, 72)
      ctx.fillStyle = '#f2f7ff'
      ctx.font = 'bold 38px sans-serif'
      ctx.fillText(shortLabel(wf.title || wf.workflowId, 40), 48, y + 6, 670)
      ctx.fillStyle = pending ? amber : teal
      ctx.beginPath()
      ctx.roundRect(742, y - 33, 345, 55, 24)
      ctx.fill()
      ctx.fillStyle = '#081526'
      ctx.font = 'bold 32px sans-serif'
      ctx.fillText(shortLabel(wf.phase || (pending ? 'Waiting' : wf.status), 24), 764, y + 6, 300)
      ctx.fillStyle = '#cedfff'
      ctx.fillText(shortLabel(wf.taskQueue || wf.namespace, 14), 1120, y + 6, 185)
      ctx.fillText(formatElapsed(Date.now() - Date.parse(wf.startTime)), 1330, y + 6, 155)
    })
    panel.texture.needsUpdate = true
  }

  const walkers: Journey[] = []
  const { relax, walk, drum } = furnishLounge(scene, floor, cube, animate)
  const tags: Mesh[] = []
  const { bar } = floor
  box(0, 0.013, floor.loungeStart, 12.4, 0.02, 0.07, amber, lit)
  sign('COFFEE LOUNGE', 0, 3, floor.loungeStart, 0, 3.45, 0.52, amber)
  box(0, 3.37, floor.loungeStart, 0.05, 0.45, 0.05, trim)
  box(bar.x, 0.5, bar.z, bar.width, 1, bar.depth, '#96584a')
  box(bar.x, 1.04, bar.z, bar.width + 0.12, 0.1, bar.depth + 0.1, oak)
  box(bar.x, 0.86, bar.z + 0.51, bar.width, 0.045, 0.03, amber, lit)
  box(-3, 1.44, bar.z, 1.1, 0.7, 0.64, trim)
  box(-3, 1.56, bar.z + 0.31, 0.98, 0.16, 0.11, '#d0dae8')
  for (const x of [-4, -3.2, -2.8, -1.8]) box(x, 1.2, bar.z + 0.39, 0.16, 0.22, 0.16, '#ffead0')
  for (const desk of floor.desks) {
    const { x, z, name, lounge } = desk
    const j = journeys.get(name)!
    if (j.next < j.path.length) {
      walkers.push(j)
      walk(j, agents.get(name)!)
    }
    const a = agents.get(name)!
    const side = Math.sign(x),
      yaw = (-side * Math.PI) / 2
    const color = a.gate ? amber : a.color
    box(x - side * 0.44, 0.023, z, 1.9, 0.006, 2.12, '#243d52')
    box(x, 0.78, z, 0.92, 0.09, 1.96, oak)
    for (const dz of [-0.85, 0.85]) box(x, 0.37, z + dz, 0.69, 0.74, 0.07, trim)
    box(x, 1.15, z, 0.08, 0.68, 0.1, trim)
    box(x, 1.36, z, 0.11, 0.76, 1.29, '#10182d')
    box(x - side * 0.32, 0.85, z, 0.23, 0.045, 0.64, trim)
    for (let k = -4; k <= 4; k++) box(x - side * 0.32, 0.88, z + k * 0.065, 0.16, 0.012, 0.044, '#8599ae')
    const chair = x - side * 0.86
    box(chair, 0.46, z + 0.53, 0.56, 0.12, 0.58, trim)
    box(chair, 0.23, z + 0.53, 0.1, 0.46, 0.1, trim)
    box(chair - side * 0.26, 0.77, z + 0.53, 0.1, 0.69, 0.55, trim)
    if (a.mode !== 'away') {
      const work = a.mode === 'work'
      const body = work
        ? relax({ x: chair, z: z + 0.53, yaw: -yaw, pose: 'sit' }, a, true)
        : relax(lounge, a)
      animate.push(() => { body.visible = j.next === j.path.length })
    }
    if (a.handoff) {
      const source = floor.desks.find(d => d.name === a.handoff)
      if (source) {
        const route = [...deskPath(source).reverse(), ...deskPath(desk)]
        let length = 0
        const distances = route.map((p, i) => {
          if (i) length += Math.hypot(p.x - route[i - 1].x, p.z - route[i - 1].z)
          return length
        })
        const packet = new Mesh(cube, new MeshBasicMaterial({ color: '#edffff' }))
        const halo = new Mesh(cube, new MeshBasicMaterial({ color: teal, transparent: true, opacity: 0.4 }))
        packet.scale.setScalar(0.18)
        halo.scale.setScalar(1.9)
        packet.add(halo)
        scene.add(packet)
        animate.push(t => {
          const distance = (t * 4) % length
          let i = 1
          while (distances[i] <= distance) i++
          const f = (distance - distances[i - 1]) / (distances[i] - distances[i - 1])
          const a = route[i - 1], b = route[i]
          packet.position.set(a.x + f * (b.x - a.x), 2.28, a.z + f * (b.z - a.z))
          packet.rotation.set(t, t * 2, t)
        })
      }
    }
    if (a.mode === 'lounge') {
      if (lounge.pose === 'nap') {
        // The sleeper's head is on the negative local X end of the sofa.
        const headZ = lounge.z + Math.sin(lounge.yaw) * 0.82
        for (let i = 0; i < 3; i++) {
          const { ctx, mesh } = surface(lounge.x, 0, headZ, 0, 0.24, 0.24, 64)
          ctx.font = 'bold 54px sans-serif'
          ctx.fillStyle = '#c3eaff'
          ctx.fillText(i ? 'z' : 'Z', 12, 51)
          mesh.material.transparent = true
          mesh.material.depthWrite = false
          tags.push(mesh)
          animate.push(time => {
            const age = (time * 0.23 + i / 3) % 1
            mesh.position.y = 1.19 + age * 0.85
            mesh.position.z = headZ + 0.12 * Math.sin(age * 6)
            mesh.material.opacity = j.next < j.path.length ? 0 : 1 - age
          })
        }
      }
    }
    if (a.mode === 'lounge' || j.next < j.path.length) {
      const tag = sign(name, j.x, 2.06, j.z, 0, 1.12, 0.25, color)
      tags.push(tag)
      animate.push(() => {
        const moving = j.next < j.path.length
        tag.material.visible = moving || a.mode === 'lounge'
        tag.position.set(j.x, !moving && lounge.pose === 'nap' ? 1.5 : 2.06, j.z)
      })
    }
    const nameplate = surface(x, 2.12, z, yaw, 1.76, 0.46)
    const detail = [a.agent.role, a.agent.model].filter(Boolean).join(' / ')
    let paintedTitle: string | undefined | null = null
    displays.push((live) => {
      const current = live.get(name)!
      const title = current.workflowTitle
      if (title === paintedTitle) return
      paintedTitle = title
      paintNameplate(nameplate.ctx, name, detail, color, title)
      nameplate.texture.needsUpdate = true
    })
    if (a.gate) {
      const badge = sign('!', x, 2.65, z, yaw, 0.38, 0.4, amber)
      animate.push((t) => {
        badge.position.y = 2.65 + Math.sin(t * 4) * 0.08
      })
    }
    const { ctx, texture } = surface(x - side * 0.061, 1.36, z, yaw, 1.22, 0.69, 384)
    displays.push((live, tick) => {
      const current = live.get(name)!
      const active = current.gate || (current.mode === 'work' && j.next === j.path.length)
      const accent = current.gate ? amber : teal
      ctx.fillStyle = active ? '#082536' : '#121f34'
      ctx.fillRect(0, 0, 384, 220)
      ctx.fillStyle = active ? accent : '#728dac'
      ctx.font = 'bold 20px monospace'
      const heading = current.mode === 'work' ? '> ' + current.task : 'phleet / ' + current.mode
      ctx.fillText(current.gate ? '● APPROVAL' : heading, 14, 30, 354)
      ctx.font = '16px monospace'
      if (active || current.mode === 'work' || current.trail.length) {
        ctx.fillStyle = '#81cdec'
        const session = '$ ' + name + ' / ' + (current.agent.model || 'session')
        ctx.fillText(current.gate && current.mode === 'work' ? heading : current.workflowTitle ?? session, 14, 62, 350)
        current.trail.forEach((line, i) => ctx.fillText('› ' + line, 14, 90 + i * 26, 350))
        ctx.fillStyle = accent
        ctx.fillRect(14, 198, 356, 2)
        if (active) ctx.fillRect(14 + (tick % 30) * 11, 194, 24, 9)
      } else ctx.fillRect(180 + 140 * Math.sin(tick / 8), 120 + 56 * Math.cos(tick / 6), 14, 14)
      texture.needsUpdate = true
    })
  }
  for (const [mat, items] of batches) {
    const batch = new InstancedMesh(cube, mat, items.length)
    items.forEach(({ matrix, color }, i) => {
      batch.setMatrixAt(i, matrix)
      batch.setColorAt(i, color)
    })
    scene.add(batch)
  }
  let boardSecond = -1
  let lastTick = -1
  let lastLive = agents
  return {
    scene, walkers,
    update(time: number, night: boolean, live: ReadonlyMap<string, OfficeAgent>,
      running: readonly WorkflowSummary[], waiting: readonly WorkflowSummary[], usage: UsageBoardData, inventory: ServerSummary, eye: Vector3) {
      for (const fn of animate) fn(time)
      for (const tag of tags) {
        tag.visible = tag.position.distanceToSquared(eye) < 16
        if (tag.visible) tag.lookAt(eye)
      }
      sky.intensity = night ? 0.48 : 2.1
      sun.intensity = night ? 0.35 : 1.55
      ceiling.color.set(night ? '#7286bd' : '#fffce6')
      const tick = Math.floor(time * 3)
      const second = Math.floor(Date.now() / 1000)
      if (healthPanel && lastInventory !== inventory) {
        drawServerBoard(healthPanel.ctx, inventory)
        healthPanel.texture.needsUpdate = true
        lastInventory = inventory
      }
      if (boardSecond !== second) {
        boardSecond = second
        updateBoard(running, waiting)
        drawUsage(usagePanel.ctx, usage, Date.now())
        usagePanel.texture.needsUpdate = true
      }
      if (tick !== lastTick || lastLive !== live) {
        lastLive = live
        for (const fn of displays) fn(live, tick)
        lastTick = tick
      }
    },
    dispose() {
      for (const texture of textures) texture.dispose()
      scene.traverse((object) => {
        if (object instanceof InstancedMesh) object.dispose()
        else if (object instanceof Mesh) object.material.dispose()
      })
      for (const material of batches.keys()) material.dispose()
      drum.dispose()
      cube.dispose()
      plane.dispose()
    },
  }
}
