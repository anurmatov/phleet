import { Fragment, useEffect, useRef, useState, type PointerEvent } from 'react'
import { PerspectiveCamera, Raycaster, Vector2, WebGLRenderer } from 'three'
import type { OfficeAgent } from './officeState'
import { board, usageBoard, usageView, deskView, loungeTier, move, type serverRacks, serverBoard, serverBoardView, serverDoorView, serverRoom, serverView, targetAt, walkLayout, type Floor, type LoungeOverrides } from './walkLayout'
import { advance, syncJourneys, type Journey } from './walkMotion'
import { buildScene } from './walkScene'
import type { WorkflowSummary } from '../types'
import { readPose, restorePose, savePose, spawn } from './walkPose'
import type { ServerSummary } from './serverBoard'
import type { UsageBoardData } from './usageBoard'
import './walk.css'

interface Props {
  overrides: LoungeOverrides
  ready: boolean
  agents: readonly OfficeAgent[]
  servers: ReturnType<typeof serverRacks>
  roomOpen: boolean
  jumpToServers: boolean
  inspecting: boolean
  inspect: (name: string | null) => void
  running: readonly WorkflowSummary[]
  waiting: readonly WorkflowSummary[]
  inventory: ServerSummary
  usage: UsageBoardData
  onBoard: () => void
}

export default function WalkView({ ready, agents, overrides, servers, roomOpen, jumpToServers, inspecting, inspect, running, waiting, usage, inventory, onBoard }: Props) {
  const host = useRef<HTMLDivElement>(null)
  const [failed, setFailed] = useState(false)
  const [directory, setDirectory] = useState(false)
  const [initial] = useState(() => restorePose(walkLayout(agents), readPose()))
  const [night, setNight] = useState(initial.night)
  const [target, setTarget] = useState<string | null>(null)
  const engine = useRef<ReturnType<typeof start> | null>(null)

  useEffect(() => {
    const element = host.current
    if (!element || failed) return
    try {
      engine.current = start(element, initial, setTarget, inspect, () => setFailed(true))
    } catch {
      setFailed(true)
    }
    return () => {
      engine.current?.dispose()
      engine.current = null
    }
  }, [failed, initial, inspect])

  useEffect(() => {
    engine.current?.sync(ready, agents, overrides, servers, running, waiting, usage, inventory, onBoard)
  }, [ready, agents, overrides, servers, running, waiting, usage, inventory, onBoard])
  useEffect(() => {
    if (jumpToServers) {
      engine.current?.teleport(serverRoom)
      setDirectory(false)
      inspect(null)
    }
  }, [jumpToServers, inspect])
  useEffect(() => {
    const game = engine.current
    if (!game) return
    game.setNight(night)
    game.controls.roomOpen = roomOpen
    if (roomOpen) game.framePanel()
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
      if (key === 'e' && game.controls.target) game.select(game.controls.target)
    }
    window.addEventListener('keydown', keyboard, true)
    return () => window.removeEventListener('keydown', keyboard, true)
  }, [directory, inspecting, roomOpen, night, failed])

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

  function teleport(name: string) {
    engine.current?.teleport(name)
    setDirectory(false)
  }
  const blade = servers.flatMap(r => r.blades).find(b => b.key === target)
  const idle = agents.find(a => a.agent.agentName === target)?.idleLabel
  if (failed)
    return (
      <div className="walk-fallback" role="status">
        <p>WebGL is unavailable. Explore the fleet using these views instead.</p>
        <a href="#agents">Agents</a> · <a href="#activity">Activity</a> · <a href="#chat">Chat</a>
      </div>
    )

  return (
    <div className="walk-stage" aria-busy={!ready}>
      <div className="walk-host" ref={host} />
      {!inspecting && !directory && (
        <>
          <div className={'walk-dot' + (target ? ' aimed' : '')} />
          {target && (
            <button className="walk-inspect" onClick={() => engine.current?.select(target)}>
              <span>Press E · </span>{target === board.name ? 'Open Workflows' : target === usageBoard.name ? 'Usage & Quotas' : target === serverBoard.name ? 'Server health' : 'Inspect ' + (blade?.name ?? target)}{idle && ' · ' + idle}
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
          <button onClick={() => teleport(usageBoard.name)}>Usage &amp; Quotas</button>
          {agents.map(({ agent, gate }) => (
            <button
              key={agent.agentName}
              onClick={() => teleport(agent.agentName)}
            >
              {agent.agentName}
              {gate ? '  !' : ''}
            </button>
          ))}
          {servers.length > 0 && <button onClick={() => teleport(serverRoom)}>Server Room</button>}
          {servers.length > 0 && <button onClick={() => engine.current?.select(serverBoard.name)}>Server health</button>}
          {servers.map(({ group, blades }, i) => (
            <Fragment key={blades[0].key}>
              {servers[i - 1]?.group !== group && <strong>{group}</strong>}
              {blades.map(b => <button key={b.key} onClick={() => teleport(b.key)}>{b.name}</button>)}
            </Fragment>
          ))}
        </div>
      )}
    </div>
  )
}

function start(host: HTMLElement, initial: typeof spawn, aim: (name: string | null) => void, inspect: Props['inspect'], fail: () => void) {
  const canvas = document.createElement('canvas')
  const context = canvas.getContext('webgl2', { antialias: true })
  if (!context) throw new Error('WebGL unavailable')
  const renderer = new WebGLRenderer({ canvas, context })
  host.append(canvas)
  const camera = new PerspectiveCamera(72, 1, 0.04, 90)
  const ray = new Raycaster()
  const center = new Vector2()
  const cameraPos = { ...initial }
  const controls = { keys: new Set<string>(), stick: new Vector2(), paused: false, roomOpen: false, target: null as string | null }
  const reduced = matchMedia('(prefers-reduced-motion: reduce)')
  let journeys = new Map<string, Journey>()
  let layout = ''
  let floor: Floor
  let world: ReturnType<typeof buildScene> | undefined
  let live = new Map<string, OfficeAgent>()
  let roster = ''
  let openBoard: Props['onBoard']
  let usage: UsageBoardData
  let inventory: ServerSummary
  let runs: Props['running'], gates: Props['waiting']
  function select(name: string | null) {
    if (name === board.name) openBoard()
    else inspect(name)
  }
  let lastSave = 0
  let saved = { ...initial }
  function persist() {
    if (!world) return
    savePose(cameraPos)
    saved = { ...cameraPos }
  }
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
  window.addEventListener('beforeunload', persist, options)
  window.addEventListener('pagehide', persist, options)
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
      if (document.pointerLockElement === canvas) {
        if (controls.target) select(controls.target)
        return
      }
      if (drag) return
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
      const rect = canvas.getBoundingClientRect()
      ray.setFromCamera(
        new Vector2((2 * (e.clientX - rect.left)) / rect.width - 1, 1 - (2 * (e.clientY - rect.top)) / rect.height),
        camera,
      )
      const mouse = e.pointerType === 'mouse'
      const picked = targetAt(mouse ? floor.clickTargets : floor.targets, ray.ray, mouse ? 4 : Infinity, floor.serverBay.depth)
      if (mouse && !picked) {
        try {
          canvas.requestPointerLock?.()?.catch(() => {})
        } catch {
          /* drag remains available */
        }
      } else select(picked)
    },
    options,
  )
  function framePanel() {
    Object.assign(cameraPos, serverBoardView(floor.serverBoard.z, camera.aspect, camera.fov))
  }
  const resize = new ResizeObserver(() => {
    if (!host.clientWidth || !host.clientHeight) return
    camera.aspect = host.clientWidth / host.clientHeight
    camera.fov = camera.aspect < 0.8 ? 88 : 72
    camera.updateProjectionMatrix()
    if (floor && controls.roomOpen) framePanel()
    renderer.setPixelRatio(Math.min(2, window.devicePixelRatio))
    renderer.setSize(host.clientWidth, host.clientHeight, false)
  })
  resize.observe(host)
  let last = 0
  const movement = new Vector2()
  const keys = controls.keys
  const held = (key: string, arrow: string) => Number(keys.has(key) || keys.has(arrow))
  renderer.setAnimationLoop((now) => {
    if (!world || document.hidden) return
    const dt = Math.min(0.05, (now - last) / 1000)
    last = now
    const { stick } = controls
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
    if (now - lastSave >= 500) {
      lastSave = now
      if (saved.x !== cameraPos.x || saved.z !== cameraPos.z || saved.yaw !== cameraPos.yaw || saved.pitch !== cameraPos.pitch) persist()
    }
    camera.position.set(cameraPos.x, 1.58, cameraPos.z)
    camera.rotation.set(cameraPos.pitch, cameraPos.yaw, 0, 'YXZ')
    camera.updateMatrixWorld()
    ray.setFromCamera(center, camera)
    for (const j of world.walkers) {
      if (j.next < j.path.length) advance(j, dt, reduced.matches)
    }
    const target = targetAt(floor.targets, ray.ray, 2.6, floor.serverBay.depth)
    if (target !== controls.target) {
      controls.target = target
      aim(target)
    }
    world.update(reduced.matches ? 0 : now / 1000, cameraPos.night, live, runs, gates, usage, inventory, camera.position)
    renderer.render(world.scene, camera)
  })
  return {
    controls,
    release,
    framePanel,
    select,
    setNight(night: boolean) {
      if (cameraPos.night === night) return
      cameraPos.night = night
      persist()
    },
    sync(ready: boolean, agents: readonly OfficeAgent[], overrides: LoungeOverrides, servers: Props['servers'], running: Props['running'], waiting: Props['waiting'], data: UsageBoardData, summary: ServerSummary, onBoard: Props['onBoard']) {
      inventory = summary
      usage = data
      openBoard = onBoard
      runs = running
      gates = waiting
      live = new Map(agents.map((a) => [a.agent.agentName, a]))
      const geometry = JSON.stringify(agents.map(a => [a.agent.agentName, a.agent.role]))
      const next = JSON.stringify([ready, geometry, overrides, servers, agents.map(a => [a.agent.model, a.mode, loungeTier(a.idleMinutes), !!a.gate, a.handoff])])
      if (next === roster) return
      roster = next
      world?.dispose()
      const previousStart = floor?.loungeStart
      floor = walkLayout(agents, servers, overrides)
      if (controls.roomOpen) framePanel()
      if (!floor.clear(cameraPos)) Object.assign(cameraPos, spawn, { night: cameraPos.night })
      journeys = syncJourneys(floor, live, layout === geometry && previousStart === floor.loungeStart ? journeys : undefined)
      layout = ready ? geometry : ''
      world = buildScene(floor, live, journeys)
    },
    teleport(name: string) {
      if (name === usageBoard.name) Object.assign(cameraPos, usageView)
      if (name === serverRoom) Object.assign(cameraPos, serverDoorView(floor.serverBay, camera.aspect))
      for (const rack of floor.racks) {
        const blade = rack.blades.find(b => b.key === name)
        if (blade) Object.assign(cameraPos, serverView(rack.z, blade.y))
      }
      const desk = floor.desks.find((d) => d.name === name)
      if (desk) Object.assign(cameraPos, deskView(desk))
    },
    dispose() {
      persist()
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
