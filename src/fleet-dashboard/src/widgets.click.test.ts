// #771: the Widgets page and the pinned strip, driven through their real handlers with fetch stubbed.
import { test } from 'node:test'
import assert from 'node:assert/strict'
import { fileURLToPath } from 'node:url'
import React, { type ReactElement } from 'react'
import { createServer, type ViteDevServer } from 'vite'
import type { WidgetCard } from './widgets.ts'

// Renders a component with its own state, collecting effects to run on flush; children are not rendered.
function mount<P>(component: (props: P) => ReactElement | null) {
  const slots: unknown[] = []
  const effects: (() => void)[] = []
  const render = (props: P) => {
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
      useEffect: (effect: () => void, deps?: unknown[]) => {
        const i = cursor++
        const old = slots[i] as unknown[] | undefined
        if (!old || !deps || deps.some((d, k) => d !== old[k])) { slots[i] = deps; effects.push(effect) }
      },
      // The refresh polling hook (#787); its timer only runs after a 202, which these tests do not wait for.
      useRef: (value: unknown) => {
        const i = cursor++
        if (!(i in slots)) slots[i] = { current: value }
        return slots[i]
      },
      useCallback: (fn: unknown) => {
        const i = cursor++
        if (!(i in slots)) slots[i] = fn
        return slots[i]
      },
    }
    try { return component(props) } finally { internals.current = previous }
  }
  return { render, flush: () => { for (const e of effects.splice(0)) e() } }
}
type Props = { children?: unknown; onClick?: () => void; onChange?: (e: unknown) => void; onRefresh?: () => void;
  card?: WidgetCard; className?: string; 'aria-label'?: string; value?: unknown }
type El = ReactElement<Props>
// Every element, components included (not rendered), and what is passed to them as children.
function elements(node: unknown): El[] {
  if (Array.isArray(node)) return node.flatMap(elements)
  if (!React.isValidElement(node)) return []
  const el = node as El
  return [el, ...elements(el.props.children)]
}
const text = (node: unknown): string =>
  Array.isArray(node) ? node.map(text).join('') : typeof node === 'string' || typeof node === 'number' ? String(node)
    : React.isValidElement(node) ? text((node as El).props.children) : ''
const button = (tree: unknown, label: string) =>
  elements(tree).find(e => e.type === 'button' && (text(e.props.children) === label || e.props['aria-label'] === label))
const settle = () => new Promise<void>(r => setTimeout(r, 10))

const card = (id: string, over: Partial<WidgetCard> = {}): WidgetCard => ({
  id, title: id, accent: 'blue', layout: 'metric', readOnly: false, createdByAgent: 'agent1',
  updatedAt: '2026-12-15T10:00:00Z', payload: { value: '1' }, pinnedOnDashboard: false, dashboardOrder: 0, ...over,
})

type Call = { method: string; url: string; body: unknown }
function stubFetch(answer: (call: Call) => Response) {
  const calls: Call[] = []
  globalThis.fetch = (async (url: string, init?: RequestInit) => {
    const call = { method: init?.method ?? 'GET', url, body: init?.body ? JSON.parse(String(init.body)) : null }
    calls.push(call)
    return answer(call)
  }) as typeof fetch
  return calls
}
const json = (body: unknown, status = 200, headers: Record<string, string> = {}) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json', ...headers } })

let server: ViteDevServer
const load = async (path: string) => {
  server ??= await createServer({ root: fileURLToPath(new URL('..', import.meta.url)), configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null }, appType: 'custom' })
  return server.ssrLoadModule(path)
}
test.after(() => server?.close())
const originalFetch = globalThis.fetch
test.afterEach(() => { globalThis.fetch = originalFetch })

test('the Widgets page pins, moves, refreshes and deletes only after confirmation', async () => {
  const stored = card('build', { refreshPrompt: 'Count builds' })
  const calls = stubFetch(call => {
    if (call.method === 'GET') return json({ widgets: [card('provider-quotas', { readOnly: true, createdByAgent: 'system' }), stored] })
    if (call.url.endsWith('/refresh')) return json({ error: 'widget_refresh_cooldown' }, 429, { 'Retry-After': '40' })
    if (call.method === 'DELETE') return new Response(null, { status: 204 })
    return json(stored)
  })
  const { default: WidgetsView } = await load('/src/components/WidgetsView.tsx')
  const page = mount(WidgetsView)
  page.render({ agentNames: ['agent1'] }); page.flush(); await settle()
  let tree = page.render({ agentNames: ['agent1'] })
  assert.deepEqual(elements(tree).filter(e => e.props.card).map(e => e.props.card!.id), ['provider-quotas', 'build'])
  assert.equal(elements(tree).filter(e => e.type === 'button' && text(e.props.children) === 'Pin to dashboard').length, 1,
    'the built-in card has no pin')

  button(tree, 'Pin to dashboard')!.props.onClick!(); await settle()
  button(tree, 'Move build down')!.props.onClick!(); await settle()
  const writes = () => calls.filter(c => c.method !== 'GET')
  assert.deepEqual(writes().map(c => [c.method, c.url, c.body]), [
    ['PATCH', '/api/widgets/build', { pinnedOnDashboard: true }],
    ['PATCH', '/api/widgets/build', { dashboardOrder: 1 }],
  ])

  page.render({ agentNames: ['agent1'] }); page.flush(); await settle() // the re-reads the writes asked for
  const gets = calls.filter(c => c.method === 'GET').length
  button(page.render({ agentNames: ['agent1'] }), 'Reload widgets')!.props.onClick!()
  page.render({ agentNames: ['agent1'] }); page.flush(); await settle()
  assert.equal(calls.filter(c => c.method === 'GET').length, gets + 1, 'Reload re-reads the list')
  assert.equal(calls.filter(c => c.url.endsWith('/refresh')).length, 0, 'and starts no refresh')

  tree = page.render({ agentNames: ['agent1'] })
  elements(tree).find(e => e.props.card?.id === 'build' && e.props.onRefresh)!.props.onRefresh!(); await settle()
  tree = page.render({ agentNames: ['agent1'] })
  assert.equal(elements(tree).find(e => e.props.card?.id === 'build')!.props['note' as 'value'],
    'Refreshed a moment ago. Try again in 40s.')

  button(tree, 'Delete')!.props.onClick!()
  tree = page.render({ agentNames: ['agent1'] })
  assert.equal(writes().filter(c => c.method === 'DELETE').length, 0, 'the first click only asks')
  button(tree, 'Delete for good')!.props.onClick!(); await settle()
  assert.deepEqual(writes().at(-1)!.url, '/api/widgets/build')
  assert.equal(writes().at(-1)!.method, 'DELETE')
})

test('New widget checks the form and saves it with its refresh settings', async () => {
  const calls = stubFetch(call => (call.method === 'GET' ? json({ widgets: [] }) : json(card('prs'))))
  const { default: WidgetsView } = await load('/src/components/WidgetsView.tsx')
  const page = mount(WidgetsView)
  page.render({ agentNames: ['agent1', 'agent2'] }); page.flush(); await settle()
  let tree = page.render({ agentNames: ['agent1', 'agent2'] })
  button(tree, 'New widget')!.props.onClick!()
  tree = page.render({ agentNames: ['agent1', 'agent2'] })

  const field = (tree: unknown, label: string) => {
    const wrap = elements(tree).find(e => e.type === 'label' && text(e.props.children).startsWith(label))!
    return elements(wrap.props.children).find(e => e.type === 'input' || e.type === 'textarea' || e.type === 'select')!
  }
  field(tree, 'ID').props.onChange!({ target: { value: 'prs' } })
  field(page.render({ agentNames: ['agent1', 'agent2'] }), 'Title').props.onChange!({ target: { value: 'Open PRs' } })
  field(page.render({ agentNames: ['agent1', 'agent2'] }), 'Payload (JSON)').props.onChange!({ target: { value: '{' } })
  tree = page.render({ agentNames: ['agent1', 'agent2'] })
  button(tree, 'Save')!.props.onClick!(); await settle()
  tree = page.render({ agentNames: ['agent1', 'agent2'] })
  assert.match(text(elements(tree).find(e => e.props.className?.includes('config-feedback-error'))!.props.children), /not valid JSON/)
  assert.equal(calls.filter(c => c.method === 'PUT').length, 0)

  field(tree, 'Payload (JSON)').props.onChange!({ target: { value: '{"value":"7"}' } })
  field(page.render({ agentNames: ['agent1', 'agent2'] }), 'Refreshed by').props.onChange!({ target: { value: 'agent2' } })
  field(page.render({ agentNames: ['agent1', 'agent2'] }), 'Refresh instruction').props.onChange!({ target: { value: 'Count open PRs' } })
  tree = page.render({ agentNames: ['agent1', 'agent2'] })
  button(tree, 'Save')!.props.onClick!(); await settle()
  const put = calls.find(c => c.method === 'PUT')!
  assert.equal(put.url, '/api/widgets/prs')
  assert.deepEqual(put.body, {
    title: 'Open PRs', subtitle: null, accent: 'blue', icon: null, layout: 'metric', payload: { value: '7' },
    pinnedOnDashboard: false, dashboardOrder: 0, refreshPrompt: 'Count open PRs', refreshAgent: 'agent2',
  })
})

test('the pinned strip shows nothing until a card is pinned, then the pinned ones in order', async () => {
  const { default: PinnedWidgets } = await load('/src/components/PinnedWidgets.tsx')
  let widgets = [card('a'), card('provider-quotas', { readOnly: true, pinnedOnDashboard: true })]
  stubFetch(() => json({ widgets }))
  const none = mount(PinnedWidgets)
  none.render({}); none.flush(); await settle()
  assert.equal(none.render({}), null)

  widgets = [card('b', { pinnedOnDashboard: true, dashboardOrder: 2 }), card('a', { pinnedOnDashboard: true, dashboardOrder: 1 }), card('c')]
  const some = mount(PinnedWidgets)
  some.render({}); some.flush(); await settle()
  const tree = some.render({})
  assert.deepEqual(elements(tree).filter(e => e.props.card).map(e => e.props.card!.id), ['a', 'b'])
  assert.ok(elements(tree).some(e => e.type === 'a' && (e.props as { href?: string }).href === '#widgets'))

  // Reload re-reads the list and starts nothing.
  widgets = [card('a', { pinnedOnDashboard: true, payload: { value: '9' } })]
  button(tree, 'Reload widgets')!.props.onClick!()
  some.render({}); some.flush(); await settle()
  const reloaded = some.render({})
  assert.deepEqual(elements(reloaded).filter(e => e.props.card).map(e => e.props.card!.payload.value), ['9'])
})

test('an answer that is not a widget list leaves the strip away instead of breaking the page', async () => {
  const { default: PinnedWidgets } = await load('/src/components/PinnedWidgets.tsx')
  for (const answer of [[], {}, { widgets: null }, 'nope']) {
    stubFetch(() => json(answer))
    const strip = mount(PinnedWidgets)
    strip.render({}); strip.flush(); await settle()
    assert.equal(strip.render({}), null, JSON.stringify(answer))
  }
})
