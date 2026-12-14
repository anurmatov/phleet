// #755: Test asks the local model server on a click, and Save asks before it saves a changed URL or model.
import { test } from 'node:test'
import assert from 'node:assert/strict'
import { fileURLToPath } from 'node:url'
import React, { type ReactElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { createServer, type ViteDevServer } from 'vite'
import type { AgentConfig } from './types.ts'

// Renders a component or hook with its own state and no DOM; effects never run.
function mount<P, R>(component: (props: P) => R) {
  const slots: unknown[] = []
  return (props: P): R => {
    const internals = (React as unknown as { __SECRET_INTERNALS_DO_NOT_USE_OR_YOU_WILL_BE_FIRED: { ReactCurrentDispatcher: { current: unknown } } })
      .__SECRET_INTERNALS_DO_NOT_USE_OR_YOU_WILL_BE_FIRED.ReactCurrentDispatcher
    const previous = internals.current
    let cursor = 0
    internals.current = {
      useState: (initial: unknown) => {
        const i = cursor++
        if (!(i in slots)) slots[i] = typeof initial === 'function' ? initial() : initial
        return [slots[i], (next: unknown) => { slots[i] = typeof next === 'function' ? next(slots[i]) : next }]
      },
      useEffect: () => { cursor++ },
      useRef: (value: unknown) => {
        const i = cursor++
        if (!(i in slots)) slots[i] = { current: value }
        return slots[i]
      },
    }
    try { return component(props) } finally { internals.current = previous }
  }
}
type Element = ReactElement<{ children?: unknown; onClick?: () => void }>
const walked = (node: unknown): node is Element =>
  React.isValidElement(node) && (typeof node.type === 'string' || node.type === React.Fragment)
function elements(node: unknown): Element[] {
  if (Array.isArray(node)) return node.flatMap(elements)
  return walked(node) ? [node, ...elements(node.props.children)] : []
}
const text = (node: unknown): string =>
  Array.isArray(node) ? node.map(text).join('') : typeof node === 'string' ? node : walked(node) ? text(node.props.children) : ''
const settle = () => new Promise<void>(resolve => setTimeout(resolve, 10))

type Call = { method: string; url: string; body: unknown }
function fakeServer(answers: Record<string, () => Response | Promise<Response>>) {
  const calls: Call[] = []
  globalThis.fetch = (async (url: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET'
    calls.push({ method, url, body: init?.body ? JSON.parse(String(init.body)) : null })
    const answer = answers[`${method} ${url}`]
    return answer ? answer() : new Response('{}', { status: 200, headers: { 'Content-Type': 'application/json' } })
  }) as typeof fetch
  return calls
}
const json = (body: unknown, status = 200) => () => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
const CHECK = 'POST /api/local-models/check'

let server: ViteDevServer
async function load(path: string) {
  server ??= await createServer({ root: fileURLToPath(new URL('..', import.meta.url)), configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null }, appType: 'custom' })
  return server.ssrLoadModule(path)
}
test.after(() => server?.close())
const originalFetch = globalThis.fetch
test.afterEach(() => { globalThis.fetch = originalFetch })

test('Test server asks on a click, and its answer shows only for the URL and model it was about', async () => {
  const calls = fakeServer({ [CHECK]: json({ status: 'model_missing', message: "The server does not have 'qwen3.8:27b'.", models: ['qwen3.8:14b'] }) })
  const { default: LocalModelFields } = await load('/src/components/LocalModelFields.tsx')
  const render = mount(LocalModelFields)
  const edits = { provider: 'codex', model: 'ollama/qwen3.8:27b', effort: '', localMode: true, localServer: 'ollama',
    localBaseUrl: 'http://192.0.2.10:11434', contextWindow: '', envRefs: '' }
  let tree = render({ edits, onEditsChange: () => {} }) as ReactElement
  assert.equal(calls.length, 0, 'nothing is asked on render')

  elements(tree).find(e => e.type === 'button' && text(e.props.children) === 'Test server')!.props.onClick!()
  await settle()
  assert.deepEqual(calls.map(c => `${c.method} ${c.url}`), [CHECK])
  assert.deepEqual(calls[0].body, { provider: 'codex', model: 'ollama/qwen3.8:27b', localBaseUrl: 'http://192.0.2.10:11434' })

  tree = render({ edits, onEditsChange: () => {} }) as ReactElement
  assert.match(renderToStaticMarkup(tree), /config-feedback-error" role="status">The server does not have &#x27;qwen3.8:27b&#x27;. It has: qwen3.8:14b./)
  tree = render({ edits: { ...edits, localBaseUrl: 'http://192.0.2.11:11434' }, onEditsChange: () => {} }) as ReactElement
  assert.doesNotMatch(renderToStaticMarkup(tree), /does not have/)
})

test('Save stops at a failed check, Save anyway saves without it, and an unchanged server is not asked again', async () => {
  const config = {
    model: 'ollama/qwen3.8:27b', provider: 'codex', localBaseUrl: 'http://192.0.2.10:11434', anthropicBaseUrl: 'http://192.0.2.10:11434',
    memoryLimitMb: 1024, isEnabled: true, image: '', permissionMode: 'acceptEdits', maxTurns: 50, workDir: '/workspace',
    proactiveIntervalMinutes: 0, groupListenMode: 'mention', groupDebounceSeconds: 15, warmupTimeoutSeconds: null,
    shortName: 'agent1', showStats: false, prefixMessages: false, formattingMode: 'html', telegramSendOnly: false,
    autoMemoryEnabled: false, tools: [], projects: [], mcpEndpoints: [], networks: ['fleet-net'], envRefs: [],
    telegramUsers: [], telegramGroups: [], instructions: [], contextWindow: 131072,
  } as unknown as AgentConfig
  let check = json({ status: 'unreachable', message: 'The server could not be reached.' })
  const calls = fakeServer({
    'GET /api/agents/agent1/config': json(config),
    'GET /api/agents/agent1/project-access': json({ projects: [] }),
    [CHECK]: () => check(),
  })
  const { useAgentConfig } = await load('/src/hooks/useAgentConfig.ts')
  const timers = { after: () => {}, cancel: () => {} }
  const hook = mount(() => useAgentConfig(timers, () => {}))
  let state = hook({})
  state.open('agent1'); await settle(); state = hook({})
  const puts = () => calls.filter(c => c.method === 'PUT')
  const checks = () => calls.filter(c => `${c.method} ${c.url}` === CHECK)

  // An unchanged local server is saved without asking it.
  state.save(false); await settle(); state = hook({})
  assert.equal(checks().length, 0)
  assert.equal(puts().length, 1)

  state.change({ localBaseUrl: 'http://192.0.2.20:11434' }); state = hook({})
  state.save(true); await settle(); state = hook({})
  assert.equal(checks().length, 1)
  assert.equal(puts().length, 1, 'nothing is saved while the check has not passed')
  assert.equal(state.saveState, 'unverified')
  assert.equal(state.saveMsg, 'The server could not be reached.')

  state.saveAnyway(); await settle(); state = hook({})
  assert.equal(checks().length, 1, 'Save anyway does not ask again')
  assert.equal(puts().length, 2)
  assert.equal((puts()[1].body as { localBaseUrl: string }).localBaseUrl, 'http://192.0.2.20:11434')
  assert.ok(calls.some(c => c.method === 'POST' && c.url === '/api/agents/agent1/reprovision'), 'Save anyway keeps the reprovision asked for')

  // What was saved is now the stored server: the next save does not ask about it.
  state.save(false); await settle(); state = hook({})
  assert.equal(checks().length, 1)

  // A check that passes, or that cannot run at all, never stops a save.
  for (const answer of [json({ status: 'ok', message: "The server has 'qwen3.8:27b'." }), json({ error: 'gone' }, 404)]) {
    check = answer
    const before = puts().length
    state.change({ localBaseUrl: `http://192.0.2.${30 + before}:11434` }); state = hook({})
    state.save(false); await settle(); state = hook({})
    assert.equal(puts().length, before + 1)
    assert.notEqual(state.saveState, 'unverified')
  }
})

test('a late check answer never saves, reprovisions or warns for another agent, or for edited settings', async () => {
  const configFor = (name: string) => ({
    model: 'ollama/qwen3.8:27b', provider: 'codex', localBaseUrl: 'http://192.0.2.10:11434', anthropicBaseUrl: 'http://192.0.2.10:11434',
    memoryLimitMb: 1024, isEnabled: true, image: '', permissionMode: 'acceptEdits', maxTurns: 50, workDir: '/workspace',
    proactiveIntervalMinutes: 0, groupListenMode: 'mention', groupDebounceSeconds: 15, warmupTimeoutSeconds: null,
    shortName: name, showStats: false, prefixMessages: false, formattingMode: 'html', telegramSendOnly: false,
    autoMemoryEnabled: false, tools: [], projects: [], mcpEndpoints: [], networks: ['fleet-net'], envRefs: [],
    telegramUsers: [], telegramGroups: [], instructions: [], contextWindow: 131072,
  }) as unknown as AgentConfig
  // Each check answers only when the test lets it, and fails.
  const pending: (() => void)[] = []
  const calls = fakeServer({
    'GET /api/agents/agent1/config': json(configFor('agent1')),
    'GET /api/agents/agent2/config': json(configFor('agent2')),
    [CHECK]: () => new Promise<Response>(resolve => pending.push(() =>
      resolve(json({ status: 'unreachable', message: 'The server could not be reached.' })()))),
  })
  const { useAgentConfig } = await load('/src/hooks/useAgentConfig.ts')
  const hook = mount(() => useAgentConfig({ after: () => {}, cancel: () => {} }, () => {}))
  const writes = () => calls.filter(c => c.method !== 'GET' && `${c.method} ${c.url}` !== CHECK)
  let state = hook({})
  state.open('agent1'); await settle(); state = hook({})

  // Agent 1 asks to save and reprovision; its check is still out when the dialog moves to agent 2.
  state.change({ localBaseUrl: 'http://192.0.2.20:11434' }); state = hook({})
  state.save(true); await settle(); state = hook({})
  state.open('agent2'); await settle(); state = hook({})
  pending.shift()!(); await settle(); state = hook({})
  assert.equal(state.agent, 'agent2')
  assert.notEqual(state.saveState, 'unverified')
  state.saveAnyway(); await settle(); state = hook({})
  assert.deepEqual(writes(), [], 'nothing was saved or reprovisioned for either agent')

  // A check that is out when the settings change says nothing about the new ones.
  state.change({ localBaseUrl: 'http://192.0.2.21:11434' }); state = hook({})
  state.save(false); await settle(); state = hook({})
  state.change({ model: 'ollama/qwen3.8:14b' }); state = hook({})
  pending.shift()!(); await settle(); state = hook({})
  assert.equal(state.saveState, 'idle')
  state.saveAnyway(); await settle()
  assert.deepEqual(writes(), [])

  // A warning that stands is withdrawn by an edit, and its Save anyway with it.
  state = hook({})
  state.save(false); await settle(); pending.shift()!(); await settle(); state = hook({})
  assert.equal(state.saveState, 'unverified')
  state.change({ provider: 'claude', model: 'qwen3.8:14b' }); state = hook({})
  assert.equal(state.saveState, 'idle')
  state.saveAnyway(); await settle()
  assert.deepEqual(writes(), [])

  // And the same agent's own Save anyway still saves exactly once, for that agent.
  state = hook({})
  state.save(false); await settle(); pending.shift()!(); await settle(); state = hook({})
  state.saveAnyway(); await settle()
  assert.deepEqual(writes().map(c => `${c.method} ${c.url}`), ['PUT /api/agents/agent2/config'])
})
