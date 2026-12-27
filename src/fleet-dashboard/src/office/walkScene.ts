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
} from 'three'
import { entrance, type Floor } from './walkLayout'
import type { OfficeAgent } from './officeState'

const trim = '#203248',
  teal = '#57f6cc',
  amber = '#ffc565',
  oak = '#da9961'

export function buildScene(floor: Floor, agents: ReadonlyMap<string, OfficeAgent>) {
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
    plant(side * 2.55, 0.65)
    box(side * 2.55, 0.01, 0.65, 0.78, 0.02, 0.78, trim)
    plant(side * 5.65, floor.back + 0.65)
  }
  for (let z = 6; z > floor.back; z -= 2) {
    box(0, 0.003, z, 12.4, 0.005, 0.018, trim)
    for (const x of [-4, 0, 4]) {
      box(x, 3.57, z, 1.75, 0.06, 0.64, trim)
      box(x, 3.53, z, 1.62, 0.025, 0.53, '#ffffff', ceiling)
    }
  }
  for (const z of [entrance, floor.back]) box(0, 1.8, z, 12.4, 3.6, 0.16, '#314661')
  for (const z of [entrance - 0.12, floor.back + 0.12]) {
    sign('phleet', 0, 2.05, z, z > 0 ? Math.PI : 0, 2.5, 0.84)
    box(0, 1.54, z, 2.5, 0.04, 0.04, teal, lit)
  }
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

  const { bar, sofa } = floor
  box(0, 0.013, floor.loungeStart, 12.4, 0.02, 0.07, amber, lit)
  sign('COFFEE LOUNGE', 0, 3, floor.loungeStart, 0, 3.45, 0.52, amber)
  box(0, 3.37, floor.loungeStart, 0.05, 0.45, 0.05, trim)
  box(bar.x, 0.5, bar.z, bar.width, 1, bar.depth, '#96584a')
  box(bar.x, 1.04, bar.z, bar.width + 0.12, 0.1, bar.depth + 0.1, oak)
  box(bar.x, 0.86, bar.z + 0.51, bar.width, 0.045, 0.03, amber, lit)
  box(-3, 1.44, bar.z, 1.1, 0.7, 0.64, trim)
  box(-3, 1.56, bar.z + 0.31, 0.98, 0.16, 0.11, '#d0dae8')
  for (const x of [-4, -3.2, -2.8, -1.8]) box(x, 1.2, bar.z + 0.39, 0.16, 0.22, 0.16, '#ffead0')
  box(sofa.x, 0.26, sofa.z, sofa.width, 0.52, sofa.depth, '#b3584e')
  box(sofa.x, 0.77, sofa.z - 0.45, sofa.width, 0.83, 0.3, '#d86f54')
  for (const x of [1.8, 3, 4.2]) box(x, 0.53, sofa.z + 0.1, 1.15, 0.18, 0.95, '#ff946a')

  function person(x: number, z: number, a: OfficeAgent, facing = 0) {
    const y = facing ? 0.17 : 0
    const skin = ['#ffc594', '#b57456', '#ea9c74'][a.seed % 3]
    box(x, 0.96 - y, z, 0.51, 0.61, 0.32, a.color)
    box(x, 1.5 - y, z, 0.42, 0.44, 0.41, skin)
    box(x, 1.72 - y, z, 0.47, 0.16, 0.45, ['#452b34', '#46285f', '#edaa65'][a.seed % 3])
    for (const s of [-1, 1]) {
      box(x + s * 0.12, 0.36 - y / 2, z, 0.18, 0.72 - y, 0.23, trim)
      if (facing) box(x + facing * 0.21, 1.53 - y, z + s * 0.09, 0.02, 0.055, 0.045, trim)
      else box(x + s * 0.09, 1.53 - y, z + 0.21, 0.045, 0.055, 0.02, trim)
      box(x + s * 0.29, 1 - y, z, 0.13, 0.35, 0.17, a.color)
    }
    if (!facing) {
      box(x + 0.24, 1, z + 0.21, 0.19, 0.13, 0.28, skin)
      box(x + 0.24, 1.12, z + 0.34, 0.15, 0.17, 0.15, '#fff2dc')
      box(x + 0.24, 1.21, z + 0.34, 0.12, 0.01, 0.12, '#62372d')
    }
  }
  for (const { x, z, name, lounge } of floor.desks) {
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
    if (a.mode === 'work' || a.gate) {
      box(x - side * 0.07, 0.83, z, 0.025, 0.02, 1.22, a.gate ? amber : teal, lit)
    }
    if (a.mode === 'work') {
      person(chair, z + 0.53, a, side)
      const hands = new Mesh(cube, new MeshLambertMaterial({ color: '#f8bb82' }))
      hands.scale.set(0.32, 0.1, 0.18)
      hands.position.set(x - side * 0.48, 0.94, z + 0.28)
      scene.add(hands)
      animate.push((t) => {
        hands.position.y = 0.94 + 0.045 * Math.sin(t * 18 + a.seed)
      })
    } else if (a.mode === 'lounge') person(lounge.x, lounge.z, a)
    sign(name, x, 2.12, z, yaw, 1.76, 0.42, color, [a.agent.role, a.agent.model].filter(Boolean).join(' / '))
    if (a.gate) {
      const badge = sign('!', x, 2.65, z, yaw, 0.38, 0.4, amber)
      animate.push((t) => {
        badge.position.y = 2.65 + Math.sin(t * 4) * 0.08
      })
    }
    const { ctx, texture } = surface(x - side * 0.061, 1.36, z, yaw, 1.22, 0.69, 384)
    const history: string[] = []
    displays.push((live, tick) => {
      const current = live.get(name)!
      const active = current.gate || current.mode === 'work'
      const accent = current.gate ? amber : teal
      ctx.fillStyle = active ? '#082536' : '#121f34'
      ctx.fillRect(0, 0, 384, 220)
      ctx.fillStyle = active ? accent : '#728dac'
      ctx.font = 'bold 20px monospace'
      ctx.fillText(current.gate ? '● APPROVAL' : active ? '> ' + current.task : 'phleet / ' + current.mode, 14, 30, 354)
      ctx.font = '16px monospace'
      if (active) {
        // Only the redacted activity labels belong here. Raw logs stay in the selected drawer.
        const status = current.gate ? 'Waiting for approval' : current.task
        if (history[history.length - 1] !== status) {
          history.push(status)
          if (history.length > 5) history.shift()
        }
        ctx.fillStyle = '#81cdec'
        ctx.fillText('$ ' + name + ' / ' + (current.agent.model || 'session'), 14, 62, 350)
        history.forEach((line, i) => ctx.fillText('› ' + line, 14, 90 + i * 20, 350))
        ctx.fillStyle = accent
        ctx.fillRect(14, 198, 356, 2)
        ctx.fillRect(14 + (tick % 30) * 11, 194, 24, 9)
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
  let lastTick = -1
  let lastLive = agents
  return {
    scene,
    update(time: number, night: boolean, live: ReadonlyMap<string, OfficeAgent>) {
      sky.intensity = night ? 0.48 : 2.1
      sun.intensity = night ? 0.35 : 1.55
      ceiling.color.set(night ? '#7286bd' : '#fffce6')
      for (const fn of animate) fn(time)
      const tick = Math.floor(time * 3)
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
      cube.dispose()
      plane.dispose()
    },
  }
}
