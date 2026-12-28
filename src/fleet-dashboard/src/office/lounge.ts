import { BoxGeometry, CylinderGeometry, Group, Mesh, MeshBasicMaterial, MeshLambertMaterial, type Object3D } from 'three'
import { phoneVisible, type Journey } from './walkMotion'
import type { OfficeAgent } from './officeState'
import type { Floor, Seat } from './walkLayout'

// Local +Z faces the table or conversation partner. Rotate the entire seated pose together.
export function furnishLounge(scene: Object3D, floor: Floor, cube: BoxGeometry, animate: ((time: number) => void)[]) {
  const wood = '#d99860', cream = '#ffead0', navy = '#24354b'
  const drum = new CylinderGeometry(0.5, 0.5, 1, 16)
  function part(parent: Object3D, x: number, y: number, z: number, w: number, h: number, d: number, color: string, round = false) {
    const mesh = new Mesh(round ? drum : cube, new MeshLambertMaterial({ color }))
    mesh.position.set(x, y, z)
    mesh.scale.set(w, h, d)
    parent.add(mesh)
    return mesh
  }
  function group(parent: Object3D, x: number, y: number, z: number, yaw = 0) {
    const g = new Group()
    g.position.set(x, y, z)
    g.rotation.y = yaw
    parent.add(g)
    return g
  }
  function steam(parent: Object3D, x: number, y: number, z: number) {
    for (let i = 0; i < 3; i++) {
      const puff = new Mesh(cube, new MeshBasicMaterial({ color: '#f1ffff', transparent: true, depthWrite: false }))
      parent.add(puff)
      animate.push(t => {
        const age = (t * 0.38 + i / 3) % 1
        puff.position.set(x + 0.07 * Math.sin(age * 6), y + age * 0.56, z)
        puff.scale.setScalar(0.035 + age * 0.07)
        puff.material.opacity = 0.52 * (1 - age)
      })
    }
  }
  for (const sofa of floor.sofas) {
    const couch = group(scene, sofa.x, 0, sofa.z, -Math.sign(sofa.x) * Math.PI / 2)
    part(couch, 0, 0.23, 0, sofa.depth, 0.46, sofa.width, '#993f54')
    part(couch, 0, 0.8, -0.53, 3.6, 0.82, 0.28, '#c85460')
    for (const x of [-1, 0, 1]) part(couch, x, 0.51, 0.1, 0.97, 0.2, 1.06, '#f47f68')
    for (const x of [-1.65, 1.65]) part(couch, x, 0.64, 0, 0.3, 0.58, 1.36, '#cb5963')
    part(couch, -1.12, 0.74, 0.1, 0.64, 0.26, 0.76, '#ffd58b').rotation.z = -0.15
  }
  for (const { x, z } of floor.tables) {
    const table = group(scene, x, 0, z)
    part(table, 0, 0.4, 0, 0.18, 0.8, 0.18, navy)
    part(table, 0, 0.78, 0, 1.48, 0.1, 1.48, wood, true)
    part(table, 0, 0.85, 0, 0.78, 0.04, 0.78, cream, true)
    part(table, 0, 0.9, 0, 0.66, 0.06, 0.66, '#ffb743', true)
    for (let i = 0; i < 6; i++) part(table, Math.sin(i) * 0.21, 0.94, Math.cos(i) * 0.21, 0.1, 0.02, 0.1, '#be342b', true)
    part(table, 0.46, 0.96, 0.22, 0.15, 0.26, 0.15, '#df475f', true)
    part(table, 0.46, 1.09, 0.22, 0.15, 0.02, 0.15, cream, true)
  }
  for (const seat of floor.seats) {
    if (seat.pose !== 'cafe') continue
    const chair = group(scene, seat.x, 0, seat.z, seat.yaw)
    part(chair, 0, 0.23, 0, 0.18, 0.46, 0.18, navy)
    part(chair, 0, 0.47, 0, 0.72, 0.12, 0.65, '#339388')
    part(chair, 0, 0.78, -0.32, 0.72, 0.72, 0.1, '#277e78')
  }
  const nook = group(scene, 3.6, 0, floor.back + 1.8)
  part(nook, 0, 0.48, 0, 0.1, 0.96, 0.1, navy)
  part(nook, 0, 1, 0, 0.46, 0.12, 0.46, '#889ba6', true)
  part(nook, 0, 1.06, 0, 0.34, 0.02, 0.34, navy, true)
  for (let i = -1; i <= 1; i++) {
    part(nook, i * 1.43, 1.78, -1.65, 1.37, 2.8, 0.05, '#71bdd8')
    part(nook, i * 1.43, 1.28, -1.59, 1.43, 0.07, 0.1, navy)
  }
  function walk(j: Journey, agent: OfficeAgent) {
    const body = group(scene, j.x, 0, j.z)
    const skin = ['#ffc594', '#b57456', '#ea9c74'][agent.seed % 3]
    part(body, 0, 0.26, 0, 0.5, 0.62, 0.36, agent.color)
    const head = group(body, 0, 0.82, 0)
    part(head, 0, 0, 0, 0.43, 0.44, 0.42, skin)
    part(head, 0, 0.22, 0, 0.47, 0.14, 0.46, '#49314a')
    const limbs = [-1, 1].map(side => {
      part(head, side * 0.1, 0, 0.215, 0.055, 0.06, 0.02, navy)
      const leg = group(body, side * 0.14, 0, 0)
      part(leg, 0, -0.17, 0, 0.21, 0.34, 0.23, navy)
      const knee = group(leg, 0, -0.34, 0)
      part(knee, 0, -0.2, 0, 0.2, 0.4, 0.21, navy)
      const arm = group(body, side * 0.31, 0.5, 0)
      part(arm, 0, -0.24, 0, 0.14, 0.48, 0.18, agent.color)
      return { side, arm, leg, knee }
    })
    const phone = group(limbs[1].arm, 0, -0.52, 0)
    phone.rotation.x = 2.15
    phone.rotation.y = 0.45
    part(phone, 0, -0.08, 0, 0.14, 0.13, 0.12, skin)
    part(phone, 0, 0.04, 0, 0.19, 0.32, 0.045, '#101928')
    part(phone, 0, 0.04, -0.024, 0.192, 0.30, 0.022, '#0acaff').material.emissive.set('#33dcff')
    animate.push(() => {
      body.visible = j.next < j.path.length
      if (!body.visible) return
      phone.visible = phoneVisible(j)
      head.rotation.set(phone.visible ? 0.27 : 0, phone.visible ? 0.24 : 0, 0)
      const { rise, settle } = j
      const pose = rise ? j.from : j.mode === 'work' ? 'sit' : j.seat.pose
      const blend = rise + settle
      const sit = pose === 'sit' || pose === 'cafe' ? blend : 0
      const nap = pose === 'nap' ? blend : 0
      const swing = Math.sin(j.stride * 5) * (1 - blend)
      body.position.set(j.x, 0.74 + 0.16 * nap - 0.1 * sit + 0.05 * swing * swing, j.z)
      const turn = j.facing - j.yaw
      body.rotation.set(0, j.yaw + settle * Math.atan2(Math.sin(turn), Math.cos(turn)), nap * Math.PI / 2, 'YXZ')
      for (const { side, arm, leg, knee } of limbs) {
        arm.rotation.x = side === 1 && phone.visible ? -1.75 : side * swing * 0.55
        leg.rotation.x = -side * swing * 0.65 - sit * Math.PI / 2
        knee.rotation.x = sit * Math.PI / 2
      }
    })
  }
  function relax(seat: Seat, agent: OfficeAgent, typing = false) {
    const { x, z, yaw, pose } = seat
    const body = group(scene, x, 0, z, yaw)
    const skin = ['#ffc594', '#b57456', '#ea9c74'][agent.seed % 3]
    const phase = agent.seed % 31
    const nap = pose === 'nap'
    const sitting = pose === 'sit' || pose === 'cafe'
    const torso = group(body, 0, sitting ? (pose === 'sit' ? 0.7 : 0.62) : 0.74, 0)
    if (nap) {
      torso.rotation.z = Math.PI / 2
      torso.position.y = 0.9
      animate.push(t => { torso.position.y = 0.9 + Math.sin(t * 1.7 + phase) * 0.018 })
    } else torso.rotation.x = typing ? 0.14 : pose === 'sit' ? -0.23 : pose === 'bar' ? 0.24 : 0.04
    part(torso, 0, 0.26, 0, 0.5, 0.62, 0.36, agent.color)
    const head = group(torso, 0, 0.82, 0)
    part(head, 0, 0, 0, 0.43, 0.44, 0.42, skin)
    part(head, 0, 0.22, 0, 0.47, 0.14, 0.46, '#49314a')
    if (!nap && pose !== 'smoke') animate.push(t => { head.rotation.y = 0.23 * Math.sin(t * 0.7 + phase) })
    for (const side of [-1, 1]) {
      part(head, side * 0.1, 0, 0.215, 0.055, nap ? 0.015 : 0.06, 0.02, navy)
      if (sitting) {
        part(body, side * 0.14, torso.position.y, 0.22, 0.21, 0.19, 0.56, navy)
        part(body, side * 0.14, 0.3, 0.47, 0.2, 0.6, 0.2, navy)
      } else if (nap) part(torso, side * 0.14, -0.37, 0, 0.21, 0.74, 0.23, navy)
      else part(body, side * 0.14, 0.37, 0, 0.21, 0.74, 0.23, navy)
      if (typing) {
        const arm = group(torso, side * 0.26, 0.35, 0)
        part(arm, 0, 0, 0.28, 0.15, 0.14, 0.56, agent.color)
        part(arm, 0, 0, 0.59, 0.16, 0.12, 0.15, skin)
        animate.push(t => { arm.rotation.x = 0.1 + side * 0.06 * Math.sin(t * 18 + phase) })
      } else part(torso, side * 0.31, 0.33, 0, 0.14, 0.43, 0.18, agent.color)
    }
    if (pose === 'smoke') {
      part(head, 0, -0.12, 0.32, 0.04, 0.04, 0.24, cream)
      part(head, 0, -0.12, 0.45, 0.045, 0.045, 0.055, '#ff5626').material.emissive.set('#ff491a')
      steam(head, 0, -0.08, 0.45)
    } else if (pose === 'cafe' || pose === 'bar') {
      const arm = group(torso, 0.26, 0.25, 0.03)
      part(arm, 0, 0, 0.18, 0.14, 0.14, 0.39, skin)
      const mug = group(arm, -0.05, 0.12, 0.42)
      part(mug, 0, 0, 0, 0.16, 0.19, 0.16, cream)
      part(mug, 0, 0.1, 0, 0.13, 0.01, 0.13, '#53271f')
      if (pose === 'bar') steam(mug, 0, 0.13, 0)
      animate.push(t => {
        arm.rotation.x = -0.32 - 0.54 * Math.max(0, Math.sin(t * 0.9 + phase))
        mug.rotation.x = -arm.rotation.x * 0.8
      })
    }
    return body
  }
  return { relax, walk, drum }
}
