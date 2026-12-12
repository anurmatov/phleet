import { test } from 'node:test'
import assert from 'node:assert/strict'
import { fileURLToPath } from 'node:url'
import React, { type ReactElement } from 'react'
import { createServer } from 'vite'
import type { RichTelegramStatus } from './telegramSetup'

// Exercise the production ConnectTelegramModal / TelegramSettingsForm hooks and handlers
// directly in Node without needing a browser binary.
class Hooks {
  slots: unknown[] = []
  effects: (() => void)[] = []
  cursor = 0
  render<T>(component: (props: T) => ReactElement, props: T): ReactElement {
    const internals = (React as unknown as { __SECRET_INTERNALS_DO_NOT_USE_OR_YOU_WILL_BE_FIRED: { ReactCurrentDispatcher: { current: unknown } } })
      .__SECRET_INTERNALS_DO_NOT_USE_OR_YOU_WILL_BE_FIRED.ReactCurrentDispatcher
    const previous = internals.current
    this.cursor = 0
    internals.current = {
      useState: (initial: unknown) => {
        const i = this.cursor++
        if (!(i in this.slots)) this.slots[i] = typeof initial === 'function' ? initial() : initial
        return [this.slots[i], (next: unknown) => { this.slots[i] = typeof next === 'function' ? next(this.slots[i]) : next }]
      },
      useRef: (value: unknown) => {
        const i = this.cursor++
        if (!(i in this.slots)) this.slots[i] = { current: value }
        return this.slots[i]
      },
      useCallback: (fn: unknown) => { this.cursor++; return fn },
      useEffect: (effect: () => (() => void) | undefined, deps: unknown[]) => {
        const i = this.cursor++
        const old = this.slots[i] as { deps: unknown[]; cleanup?: () => void } | undefined
        if (!old || deps.some((dep, index) => dep !== old.deps[index])) {
          old?.cleanup?.()
          const state = { deps, cleanup: undefined as (() => void) | undefined }
          this.slots[i] = state
          this.effects.push(() => { state.cleanup = effect() })
        }
      },
    }
    try { return component(props) } finally { internals.current = previous }
  }
  flush() { for (const effect of this.effects.splice(0)) effect() }
}

type Element = ReactElement<{
  children?: unknown
  type?: string
  checked?: boolean
  disabled?: boolean
  onClick?: () => void | Promise<void>
  onChange?: (e: { target: { checked: boolean; value: string } }) => void
}>

function elements(node: unknown): Element[] {
  if (Array.isArray(node)) return node.flatMap(elements)
  if (!React.isValidElement(node)) return []
  const element = node as Element
  return [element, ...elements(element.props.children)]
}

function text(node: unknown): string {
  if (Array.isArray(node)) return node.map(text).join('')
  return React.isValidElement(node) ? text((node as Element).props.children) : typeof node === 'string' ? node : ''
}

const tick = () => new Promise<void>(resolve => setImmediate(resolve))

const CURRENT: RichTelegramStatus = {
  configured: true,
  groupChatEnabled: true,
  maskedCtoBotToken: '•••abcd',
  maskedNotifierBotToken: '•••efgh',
  groupChatId: '-1234',
  userId: '1002',
  lastValidatedUtc: null,
  ctoAgent: 'agent1',
}

type ModalComponent = (props: {
  current?: RichTelegramStatus | null
  onClose: () => void
  onConnected: (toast: string) => void
}) => ReactElement

let server: Awaited<ReturnType<typeof createServer>> | undefined
let ConnectTelegramModal: ModalComponent

async function loadModal() {
  if (!server) {
    server = await createServer({
      root: fileURLToPath(new URL('..', import.meta.url)),
      logLevel: 'silent',
      server: { middlewareMode: true, hmr: false },
    })
    const mod = await server.ssrLoadModule('/src/components/SetupBanner.tsx') as { ConnectTelegramModal: ModalComponent }
    ConnectTelegramModal = mod.ConnectTelegramModal
  }
  return ConnectTelegramModal
}

async function mountForm(
  fetchImpl: typeof fetch,
  current: RichTelegramStatus = CURRENT,
) {
  const Modal = await loadModal()
  const originalFetch = globalThis.fetch
  globalThis.fetch = fetchImpl
  const modalHooks = new Hooks()
  const formHooks = new Hooks()
  let closed = false
  let toast = ''
  const render = () => {
    const outer = modalHooks.render(Modal, {
      current,
      onClose: () => { closed = true },
      onConnected: t => { toast = t },
    })
    const FormComponent = outer.type as (props: unknown) => ReactElement
    return formHooks.render(FormComponent, outer.props)
  }
  let tree = render()
  modalHooks.flush()
  formHooks.flush()
  await tick()
  await tick()
  tree = render()
  return {
    get tree() { return tree },
    get closed() { return closed },
    get toast() { return toast },
    rerender: () => { tree = render(); formHooks.flush(); return tree },
    restore: () => { globalThis.fetch = originalFetch },
  }
}

const findCheckbox = (tree: ReactElement) =>
  elements(tree).find(e => e.type === 'input' && e.props.type === 'checkbox')
const findButton = (tree: ReactElement, label: string) =>
  elements(tree).find(e => e.type === 'button' && text(e.props.children) === label)

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
}

test('ConnectTelegramModal: checkbox is checked by default when offerWiring is true and Save wires + reprovisions Co-CTO', async () => {
  const calls: { method: string; url: string; body: unknown }[] = []
  const mounted = await mountForm(async (input, init) => {
    const url = String(input)
    const method = init?.method ?? 'GET'
    const body = init?.body ? JSON.parse(String(init.body)) : null
    calls.push({ method, url, body })
    if (url === '/api/agents') return jsonResponse([{ agentName: 'agent1', role: 'co-cto' }])
    if (url === '/api/agents/agent1/config' && method === 'GET') {
      return jsonResponse({ envRefs: ['GH_TOKEN'], telegramUsers: [1001], telegramGroups: [] })
    }
    if (url === '/api/setup/telegram/validate') return jsonResponse({ valid: true })
    if (url === '/api/setup/telegram/save') return jsonResponse({ saved: true })
    return jsonResponse({})
  })
  try {
    const checkbox = findCheckbox(mounted.tree)
    assert.ok(checkbox, 'wiring checkbox must be rendered when offerWiring is true')
    assert.equal(checkbox.props.checked, true, 'wiring checkbox must be preselected by default')

    await findButton(mounted.tree, 'Test connection')!.props.onClick!()
    mounted.rerender()
    const saveBtn = findButton(mounted.tree, 'Save changes')!
    assert.equal(saveBtn.props.disabled, false)
    await saveBtn.props.onClick!()
    mounted.rerender()

    assert.equal(mounted.closed, true)
    assert.deepEqual(
      calls.filter(c => c.method !== 'GET').map(c => `${c.method} ${c.url}`),
      [
        'POST /api/setup/telegram/validate',
        'POST /api/setup/telegram/save',
        'PUT /api/agents/agent1/config',
        'POST /api/agents/agent1/reprovision',
      ],
    )
    const patchCall = calls.find(c => c.method === 'PUT' && c.url === '/api/agents/agent1/config')
    assert.deepEqual(patchCall?.body, {
      envRefs: ['GH_TOKEN', 'TELEGRAM_CTO_BOT_TOKEN'],
      telegramUsers: [1001, 1002],
      telegramGroups: [-1234],
    })
  } finally {
    mounted.restore()
  }
})

test('ConnectTelegramModal: unchecking the checkbox saves Telegram settings without wiring or reprovisioning Co-CTO', async () => {
  const calls: { method: string; url: string }[] = []
  const mounted = await mountForm(async (input, init) => {
    const url = String(input)
    const method = init?.method ?? 'GET'
    calls.push({ method, url })
    if (url === '/api/agents') return jsonResponse([{ agentName: 'agent1', role: 'co-cto' }])
    if (url === '/api/agents/agent1/config' && method === 'GET') {
      return jsonResponse({ envRefs: ['GH_TOKEN'], telegramUsers: [1001], telegramGroups: [] })
    }
    if (url === '/api/setup/telegram/validate') return jsonResponse({ valid: true })
    if (url === '/api/setup/telegram/save') return jsonResponse({ saved: true })
    return jsonResponse({})
  })
  try {
    const checkbox = findCheckbox(mounted.tree)!
    assert.equal(checkbox.props.checked, true)
    checkbox.props.onChange!({ target: { checked: false, value: '' } })
    mounted.rerender()
    assert.equal(findCheckbox(mounted.tree)!.props.checked, false)

    await findButton(mounted.tree, 'Test connection')!.props.onClick!()
    mounted.rerender()
    await findButton(mounted.tree, 'Save changes')!.props.onClick!()
    mounted.rerender()

    assert.equal(mounted.closed, true)
    assert.deepEqual(
      calls.filter(c => c.method !== 'GET').map(c => `${c.method} ${c.url}`),
      ['POST /api/setup/telegram/validate', 'POST /api/setup/telegram/save'],
    )
  } finally {
    mounted.restore()
  }
})

test('ConnectTelegramModal: saving while checkingAgent is true or offerWiring is false does not reprovision Co-CTO', async () => {
  // (a) While checkingAgent is true: Save stays disabled, checkbox hidden, and handleSave does not reprovision.
  let resolveAgents!: (resp: Response) => void
  const pendingCalls: { method: string; url: string }[] = []
  const pendingMount = await mountForm((input, init) => {
    const url = String(input)
    const method = init?.method ?? 'GET'
    pendingCalls.push({ method, url })
    if (url === '/api/agents') return new Promise<Response>(r => { resolveAgents = r })
    if (url === '/api/setup/telegram/validate') return Promise.resolve(jsonResponse({ valid: true }))
    if (url === '/api/setup/telegram/save') return Promise.resolve(jsonResponse({ saved: true }))
    return Promise.resolve(jsonResponse({}))
  })
  try {
    assert.equal(findCheckbox(pendingMount.tree), undefined)
    await findButton(pendingMount.tree, 'Test connection')!.props.onClick!()
    pendingMount.rerender()
    const saveBtn = findButton(pendingMount.tree, 'Save changes')!
    assert.equal(saveBtn.props.disabled, true, 'Save must remain disabled while checkingAgent is true')
    await saveBtn.props.onClick!()
    pendingMount.rerender()
    assert.deepEqual(
      pendingCalls.filter(c => c.method !== 'GET').map(c => `${c.method} ${c.url}`),
      ['POST /api/setup/telegram/validate', 'POST /api/setup/telegram/save'],
    )
    resolveAgents(jsonResponse([]))
    await tick()
  } finally {
    pendingMount.restore()
  }

  // (b) When offerWiring is false (Co-CTO already wired): checkbox hidden and Save does not reprovision.
  const wiredCalls: { method: string; url: string }[] = []
  const wiredMount = await mountForm(async (input, init) => {
    const url = String(input)
    const method = init?.method ?? 'GET'
    wiredCalls.push({ method, url })
    if (url === '/api/agents') return jsonResponse([{ agentName: 'agent1', role: 'co-cto' }])
    if (url === '/api/agents/agent1/config' && method === 'GET') {
      return jsonResponse({
        envRefs: ['GH_TOKEN', 'TELEGRAM_CTO_BOT_TOKEN'],
        telegramUsers: [1001, 1002],
        telegramGroups: [-1234],
      })
    }
    if (url === '/api/setup/telegram/validate') return jsonResponse({ valid: true })
    if (url === '/api/setup/telegram/save') return jsonResponse({ saved: true })
    return jsonResponse({})
  })
  try {
    assert.equal(findCheckbox(wiredMount.tree), undefined, 'checkbox must be hidden when offerWiring is false')
    await findButton(wiredMount.tree, 'Test connection')!.props.onClick!()
    wiredMount.rerender()
    const saveBtn = findButton(wiredMount.tree, 'Save changes')!
    assert.equal(saveBtn.props.disabled, false)
    await saveBtn.props.onClick!()
    wiredMount.rerender()
    assert.equal(wiredMount.closed, true)
    assert.deepEqual(
      wiredCalls.filter(c => c.method !== 'GET').map(c => `${c.method} ${c.url}`),
      ['POST /api/setup/telegram/validate', 'POST /api/setup/telegram/save'],
    )
  } finally {
    wiredMount.restore()
    await server?.close()
    server = undefined
  }
})
