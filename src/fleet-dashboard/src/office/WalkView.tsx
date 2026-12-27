import { useEffect, useRef, useState, type PointerEvent } from 'react'
import { PerspectiveCamera, Raycaster, Vector2, WebGLRenderer } from 'three'
import type { OfficeAgent } from './officeState'
import { entrance, deskView, move, targetAt, walkLayout, type Floor } from './walkLayout'
import { buildScene } from './walkScene'
import './walk.css'

interface Props {
  agents: readonly OfficeAgent[]
  inspecting: boolean
  inspect: (name: string | null) => void
  exit: () => void
}

export default function WalkView({ agents, inspecting, inspect, exit }: Props) {
  const host = useRef<HTMLDivElement>(null)
  const [failed, setFailed] = useState(false)
  const [directory, setDirectory] = useState(false)
  const [night, setNight] = useState(false)
  const [target, setTarget] = useState<string | null>(null)
  const engine = useRef<ReturnType<typeof start> | null>(null)

  useEffect(() => {
    const element = host.current
    if (!element || failed) return
    try {
      engine.current = start(element, setTarget, inspect, () => setFailed(true))
    } catch {
      setFailed(true)
    }
    return () => {
      engine.current?.dispose()
      engine.current = null
    }
  }, [failed, inspect])

  useEffect(() => {
    engine.current?.sync(agents)
  }, [agents])
  useEffect(() => {
    const game = engine.current
    if (!game) return
    game.controls.night = night
    game.controls.paused = directory || inspecting
    if (game.controls.paused) game.release()
    if (inspecting) setDirectory(false)
    const keyboard = (event: KeyboardEvent) => {
      if (event.ctrlKey || event.metaKey || event.altKey || inspecting) return
      if (event.key === 'Escape' && (directory || document.pointerLockElement)) {
        event.stopImmediatePropagation()
        setDirectory(false)
        game.release()
        return
      }
      if (event.target instanceof HTMLElement && event.target.matches('input,textarea,select,[contenteditable]')) return
      if (event.key === 'Tab' && !event.shiftKey) {
        event.preventDefault()
        if (!event.repeat) setDirectory((open) => !open)
      }
      if (directory) return
      const key = event.key.toLowerCase()
      if (key.startsWith('arrow')) event.preventDefault()
      game.controls.keys.add(key)
      if (event.repeat) return
      if (key === 'g') setNight((on) => !on)
      if (key === 'e' && game.controls.target) inspect(game.controls.target)
    }
    window.addEventListener('keydown', keyboard, true)
    return () => window.removeEventListener('keydown', keyboard, true)
  }, [directory, inspecting, night, inspect, failed])

  function stick(event: PointerEvent<HTMLDivElement>) {
    const el = event.currentTarget
    const controls = engine.current?.controls
    if (!controls) return
    if (event.type === 'pointerdown') el.setPointerCapture(event.pointerId)
    if (event.type === 'lostpointercapture') controls.stick.set(0, 0)
    else {
      if (!el.hasPointerCapture(event.pointerId)) return
      const rect = el.getBoundingClientRect()
      controls.stick
        .set(event.clientX - rect.left - rect.width / 2, event.clientY - rect.top - rect.height / 2)
        .divideScalar(34)
        .clampLength(0, 1)
    }
    el.style.setProperty('--dx', controls.stick.x * 34 + 'px')
    el.style.setProperty('--dy', controls.stick.y * 34 + 'px')
  }

  if (failed)
    return (
      <div className="walk-fallback" role="status">
        <p>WebGL is unavailable. You can still inspect every desk in the isometric office.</p>
        <button onClick={exit}>Back to 2.5D Iso</button>
      </div>
    )

  return (
    <div className="walk-stage">
      <div className="walk-host" ref={host} />
      {!inspecting && !directory && (
        <>
          <div className={'walk-dot' + (target ? ' aimed' : '')} />
          {target && (
            <button className="walk-inspect" onClick={() => inspect(target)}>
              <span>Press E · </span>Inspect {target}
            </button>
          )}
          <div className="walk-hints">WASD Walk · Shift Run · E Interact · G Lights · Tab Directory</div>
          <div className="walk-touch">
            <div className="walk-stick" onPointerDown={stick} onPointerMove={stick} onLostPointerCapture={stick} />
            <button onClick={() => setNight((v) => !v)} aria-pressed={night}>
              Lights
            </button>
            <button onClick={() => setDirectory(true)}>Directory</button>
          </div>
        </>
      )}
      {directory && (
        <div className="walk-directory" role="region" aria-label="Desk directory">
          <button onClick={() => setDirectory(false)}>Close directory</button>
          {agents.map(({ agent, gate }) => (
            <button
              key={agent.agentName}
              onClick={() => {
                engine.current?.teleport(agent.agentName)
                setDirectory(false)
              }}
            >
              {agent.agentName}
              {gate ? '  !' : ''}
            </button>
          ))}
        </div>
      )}
    </div>
  )
}

function start(host: HTMLElement, aim: (name: string | null) => void, inspect: Props['inspect'], fail: () => void) {
  const canvas = document.createElement('canvas')
  const context = canvas.getContext('webgl2', { antialias: true })
  if (!context) throw new Error('WebGL unavailable')
  const renderer = new WebGLRenderer({ canvas, context })
  host.append(canvas)
  const camera = new PerspectiveCamera(72, 1, 0.04, 90)
  const ray = new Raycaster()
  const center = new Vector2()
  const cameraPos = { x: 0, z: entrance - 0.65, yaw: 0, pitch: -0.04 }
  const controls = { keys: new Set<string>(), stick: new Vector2(), paused: false, night: false, target: null as string | null }
  const reduced = matchMedia('(prefers-reduced-motion: reduce)')
  let floor: Floor
  let world: ReturnType<typeof buildScene> | undefined
  let live = new Map<string, OfficeAgent>()
  let roster = ''
  let drag: { id: number; x: number; y: number; moved: boolean } | null = null
  function release() {
    controls.keys.clear()
    controls.stick.set(0, 0)
    drag = null
    if (document.pointerLockElement === canvas) document.exitPointerLock()
  }
  function look(dx: number, dy: number) {
    cameraPos.yaw -= dx * 0.0035
    cameraPos.pitch = Math.max(-1.35, Math.min(1.35, cameraPos.pitch - dy * 0.0035))
  }
  const events = new AbortController()
  const options = { signal: events.signal }
  canvas.addEventListener('webglcontextlost', fail, options)
  // Chromium can report the cursor recentering as motion before pointerlockchange.
  let locked = false
  document.addEventListener(
    'pointerlockchange',
    () => {
      locked = document.pointerLockElement === canvas
      if (controls.paused && locked) document.exitPointerLock()
      controls.keys.clear()
    },
    options,
  )
  window.addEventListener('blur', release, options)
  window.addEventListener('keyup', (e) => controls.keys.delete(e.key.toLowerCase()), options)
  document.addEventListener(
    'mousemove',
    (e) => {
      if (!controls.paused && locked) look(e.movementX, e.movementY)
    },
    options,
  )
  canvas.addEventListener(
    'pointerdown',
    (e) => {
      if (controls.paused) {
        inspect(null)
        return
      }
      if (document.pointerLockElement || drag) return
      canvas.setPointerCapture(e.pointerId)
      drag = { id: e.pointerId, x: e.clientX, y: e.clientY, moved: false }
    },
    options,
  )
  canvas.addEventListener(
    'pointermove',
    (e) => {
      if (!drag || drag.id !== e.pointerId) return
      const dx = e.clientX - drag.x,
        dy = e.clientY - drag.y
      if (!drag.moved && Math.hypot(dx, dy) < 5) return
      look(dx, dy)
      drag = { id: e.pointerId, x: e.clientX, y: e.clientY, moved: true }
    },
    options,
  )
  canvas.addEventListener(
    'lostpointercapture',
    (e) => {
      if (drag?.id === e.pointerId) drag = null
    },
    options,
  )
  canvas.addEventListener(
    'pointerup',
    (e) => {
      if (!drag || drag.id !== e.pointerId || drag.moved) return
      drag = null
      if (e.pointerType === 'mouse') {
        try {
          canvas.requestPointerLock?.()?.catch(() => {})
        } catch {
          /* drag remains available */
        }
      } else {
        const rect = canvas.getBoundingClientRect()
        ray.setFromCamera(
          new Vector2((2 * (e.clientX - rect.left)) / rect.width - 1, 1 - (2 * (e.clientY - rect.top)) / rect.height),
          camera,
        )
        inspect(targetAt(floor.targets, ray.ray, Infinity))
      }
    },
    options,
  )
  const resize = new ResizeObserver(() => {
    if (!host.clientWidth || !host.clientHeight) return
    camera.aspect = host.clientWidth / host.clientHeight
    camera.fov = camera.aspect < 0.8 ? 88 : 72
    camera.updateProjectionMatrix()
    renderer.setPixelRatio(Math.min(2, window.devicePixelRatio))
    renderer.setSize(host.clientWidth, host.clientHeight, false)
  })
  resize.observe(host)
  let last = 0
  const movement = new Vector2()
  renderer.setAnimationLoop((now) => {
    if (!world || document.hidden) return
    const dt = Math.min(0.05, (now - last) / 1000)
    last = now
    const { keys, stick } = controls
    const held = (key: string, arrow: string) => Number(keys.has(key) || keys.has(arrow))
    if (!controls.paused) {
      movement
        .set(held('d', 'arrowright') - held('a', 'arrowleft'), held('s', 'arrowdown') - held('w', 'arrowup'))
        .add(stick)
        .clampLength(0, 1)
        .multiplyScalar(dt * (keys.has('shift') ? 5 : 2.7))
      const c = Math.cos(cameraPos.yaw),
        s = Math.sin(cameraPos.yaw)
      move(floor, cameraPos, c * movement.x + s * movement.y, c * movement.y - s * movement.x)
    }
    camera.position.set(cameraPos.x, 1.58, cameraPos.z)
    camera.rotation.set(cameraPos.pitch, cameraPos.yaw, 0, 'YXZ')
    camera.updateMatrixWorld()
    ray.setFromCamera(center, camera)
    const target = targetAt(floor.targets, ray.ray)
    if (target !== controls.target) {
      controls.target = target
      aim(target)
    }
    world.update(reduced.matches ? 0 : now / 1000, controls.night, live)
    renderer.render(world.scene, camera)
  })
  return {
    controls,
    release,
    sync(agents: readonly OfficeAgent[]) {
      live = new Map(agents.map((a) => [a.agent.agentName, a]))
      const next = JSON.stringify(agents.map((a) => [a.agent.agentName, a.agent.role, a.agent.model, a.mode, !!a.gate]))
      if (next === roster) return
      roster = next
      world?.dispose()
      floor = walkLayout(agents)
      if (!floor.clear(cameraPos)) Object.assign(cameraPos, { x: 0, z: entrance - 0.65 })
      world = buildScene(floor, live)
    },
    teleport(name: string) {
      const desk = floor.desks.find((d) => d.name === name)
      if (desk) Object.assign(cameraPos, deskView(desk))
    },
    dispose() {
      renderer.setAnimationLoop(null)
      release()
      events.abort()
      resize.disconnect()
      world?.dispose()
      renderer.dispose()
      renderer.forceContextLoss()
      canvas.remove()
    },
  }
}
