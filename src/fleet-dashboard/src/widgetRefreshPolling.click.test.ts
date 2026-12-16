// #787: after an accepted (202) refresh the page reads the cards again until the agent has written the
// card, for at most 90 s, with one timer and none after unmount. Timers are Node's mock timers.
import { mock, test } from 'node:test'
import assert from 'node:assert/strict'
import { fileURLToPath } from 'node:url'
import React, { type ReactElement } from 'react'
import { createServer, type ViteDevServer } from 'vite'
import type { WidgetCard } from './widgets.ts'

const changed = (a: unknown[] | undefined, b: unknown[] | undefined) => !a || !b || a.length !== b.length || a.some((x, i) => x !== b[i])

// One mounted component: its hook state, its effects (with cleanup), and unmount.
function mount<P>(component: (props: P) => ReactElement | null) {
  const slots: unknown[] = []
  let queued: (() => void)[] = []
  const cleanups = new Map<number, () => void>()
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
      useRef: (value: unknown) => {
        const i = cursor++
        if (!(i in slots)) slots[i] = { current: value }
        return slots[i]
      },
      useCallback: (fn: unknown, deps: unknown[]) => {
        const i = cursor++
        const old = slots[i] as { fn: unknown; deps: unknown[] } | undefined
        if (!old || changed(old.deps, deps)) slots[i] = { fn, deps }
        return (slots[i] as { fn: unknown }).fn
      },
      useEffect: (effect: () => (() => void) | void, deps?: unknown[]) => {
        const i = cursor++
        const old = slots[i] as unknown[] | undefined
        if (!(i in slots) || changed(old, deps)) {
          slots[i] = deps
          queued.push(() => {
            cleanups.get(i)?.()
            const cleanup = effect()
            if (typeof cleanup === 'function') cleanups.set(i, cleanup); else cleanups.delete(i)
          })
        }
      },
    }
    try { return component(props) } finally { internals.current = previous }
  }
  return {
    render,
    flush: () => { const q = queued; queued = []; for (const f of q) f() },
    unmount: () => { for (const c of cleanups.values()) c(); cleanups.clear() },
  }
}
type El = ReactElement<{ children?: unknown; onClick?: () => void; onRefresh?: () => void; card?: WidgetCard;
  refreshing?: boolean; note?: string | null; 'aria-label'?: string }>
function elements(node: unknown): El[] {
  if (Array.isArray(node)) return node.flatMap(elements)
  if (!React.isValidElement(node)) return []
  const el = node as El
  return [el, ...elements(el.props.children)]
}
// Lets promise chains (fetch, JSON) finish; mock timers do not touch setImmediate.
const drain = async () => { for (let i = 0; i < 8; i++) await new Promise<void>(r => setImmediate(r)) }
/** Renders, runs the effects, lets reads finish, and again, as React would on each state change. */
async function cycle<P>(page: ReturnType<typeof mount<P>>, props: P) {
  let tree: unknown = null
  for (let i = 0; i < 4; i++) { tree = page.render(props); page.flush(); await drain() }
  return tree
}
const tile = (tree: unknown, id: string) => elements(tree).find(e => e.props.card?.id === id)!

const card = (id: string, over: Partial<WidgetCard> = {}): WidgetCard => ({
  id, title: id, accent: 'blue', layout: 'metric', readOnly: false, createdByAgent: 'agent1',
  updatedAt: '2026-12-15T10:00:00Z', payload: { value: '1' }, pinnedOnDashboard: true, dashboardOrder: 0,
  refreshPrompt: 'Count builds', ...over,
})
const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

/**
 * The orchestrator: the cards it holds now, what a refresh answers, and every request. With
 * <code>holdNext</code> the next read takes the cards as they are then but answers only on <code>release</code>,
 * even when aborted (<code>aborted</code> records that), as an answer already on its way would.
 */
function widgetServer(refresh: (url: string) => Response = () => json({ status: 'refreshing', workflowId: 'w', targetAgent: 'agent1' }, 202)) {
  const state = { cards: [card('build')], failNext: false, holdNext: false, aborted: false, gets: 0, release: () => {} }
  globalThis.fetch = (async (url: string, init?: RequestInit) => {
    if ((init?.method ?? 'GET') === 'GET') {
      state.gets++
      if (state.failNext) { state.failNext = false; return json({ error: 'unavailable' }, 503) }
      if (state.holdNext) {
        state.holdNext = false
        init?.signal?.addEventListener('abort', () => { state.aborted = true })
        const answer = json({ widgets: state.cards })
        return new Promise<Response>(resolve => { state.release = () => resolve(answer) })
      }
      return json({ widgets: state.cards })
    }
    if (url.endsWith('/refresh')) return refresh(url)
    return json({})
  }) as typeof fetch
  return state
}

let server: ViteDevServer
const load = async (path: string) => {
  server ??= await createServer({ root: fileURLToPath(new URL('..', import.meta.url)), configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null }, appType: 'custom' })
  return server.ssrLoadModule(path)
}
const originalFetch = globalThis.fetch
test.after(() => server?.close())
test.afterEach(() => { mock.timers.reset(); globalThis.fetch = originalFetch })

test('a 202 keeps the card refreshing, reads every 3 s, updates it in place and stops once updatedAt moves', async () => {
  const { default: PinnedWidgets } = await load('/src/components/PinnedWidgets.tsx')
  const orchestrator = widgetServer()
  mock.timers.enable({ apis: ['setTimeout', 'Date'], now: 0 })
  const strip = mount(PinnedWidgets)
  let tree = await cycle(strip, {})
  assert.equal(orchestrator.gets, 1)

  tile(tree, 'build').props.onRefresh!()
  tree = await cycle(strip, {})
  assert.equal(tile(tree, 'build').props.refreshing, true)
  assert.equal(tile(tree, 'build').props.note, 'Asked agent1 to refresh it.')

  mock.timers.tick(3000)
  tree = await cycle(strip, {})
  assert.equal(orchestrator.gets, 2)
  assert.equal(tile(tree, 'build').props.refreshing, true, 'not written yet')

  orchestrator.cards = [card('build', { updatedAt: '2026-12-15T10:02:00Z', payload: { value: '7' } })]
  mock.timers.tick(3000)
  tree = await cycle(strip, {})
  assert.equal(orchestrator.gets, 3)
  assert.equal(tile(tree, 'build').props.card!.payload.value, '7')
  assert.equal(tile(tree, 'build').props.refreshing, false)
  assert.equal(tile(tree, 'build').props.note, '')

  mock.timers.tick(30_000)
  await cycle(strip, {})
  assert.equal(orchestrator.gets, 3, 'no read once nothing is awaited')
  strip.unmount()
})

test('a 200 from the built-in card updates at once, with no reads after it', async () => {
  const { default: WidgetsView } = await load('/src/components/WidgetsView.tsx')
  const live = card('provider-quotas', { readOnly: true, refreshPrompt: null, pinnedOnDashboard: false, payload: { value: 'live' } })
  const orchestrator = widgetServer(() => json(live))
  orchestrator.cards = [card('provider-quotas', { readOnly: true, refreshPrompt: null, pinnedOnDashboard: false })]
  mock.timers.enable({ apis: ['setTimeout', 'Date'], now: 0 })
  const page = mount(WidgetsView)
  let tree = await cycle(page, { agentNames: [] })
  tile(tree, 'provider-quotas').props.onRefresh!()
  tree = await cycle(page, { agentNames: [] })
  assert.equal(tile(tree, 'provider-quotas').props.card!.payload.value, 'live')
  assert.equal(tile(tree, 'provider-quotas').props.refreshing, false)

  mock.timers.tick(30_000)
  await cycle(page, { agentNames: [] })
  assert.equal(orchestrator.gets, 1)
  page.unmount()
})

test('after 90 s the wait ends with a note, and no read follows; a failed read in between is retried', async () => {
  const { default: PinnedWidgets } = await load('/src/components/PinnedWidgets.tsx')
  const orchestrator = widgetServer()
  mock.timers.enable({ apis: ['setTimeout', 'Date'], now: 0 })
  const strip = mount(PinnedWidgets)
  let tree = await cycle(strip, {})
  tile(tree, 'build').props.onRefresh!()
  await cycle(strip, {})

  orchestrator.failNext = true
  mock.timers.tick(3000)
  tree = await cycle(strip, {})
  assert.equal(tile(tree, 'build').props.refreshing, true, 'a failed read is not the end')
  for (let elapsed = 6000; elapsed <= 90_000; elapsed += 3000) {
    mock.timers.tick(3000)
    tree = await cycle(strip, {})
  }
  assert.equal(tile(tree, 'build').props.refreshing, false)
  assert.equal(tile(tree, 'build').props.note, 'Still refreshing in the background. Reload later to see the new values.')
  const gets = orchestrator.gets
  assert.equal(gets, 1 + 29, 'reads at 3 s to 87 s; the deadline settles it at 90 s')

  mock.timers.tick(30_000)
  await cycle(strip, {})
  assert.equal(orchestrator.gets, gets)
  strip.unmount()
})

test('unmounting cancels the wait: no read after it', async () => {
  const { default: PinnedWidgets } = await load('/src/components/PinnedWidgets.tsx')
  const orchestrator = widgetServer()
  mock.timers.enable({ apis: ['setTimeout', 'Date'], now: 0 })
  const strip = mount(PinnedWidgets)
  const tree = await cycle(strip, {})
  tile(tree, 'build').props.onRefresh!()
  await cycle(strip, {})
  strip.unmount()

  mock.timers.tick(30_000)
  await drain()
  assert.equal(orchestrator.gets, 1)
})

test('Reload settles a card the agent has already written, and then nothing is read for it', async () => {
  const { default: WidgetsView } = await load('/src/components/WidgetsView.tsx')
  const orchestrator = widgetServer()
  mock.timers.enable({ apis: ['setTimeout', 'Date'], now: 0 })
  const page = mount(WidgetsView)
  let tree = await cycle(page, { agentNames: [] })
  tile(tree, 'build').props.onRefresh!()
  tree = await cycle(page, { agentNames: [] })

  orchestrator.cards = [card('build', { updatedAt: '2026-12-15T10:01:00Z', payload: { value: '5' } })]
  elements(tree).find(e => e.type === 'button' && e.props['aria-label'] === 'Reload widgets')!.props.onClick!()
  tree = await cycle(page, { agentNames: [] })
  assert.equal(tile(tree, 'build').props.card!.payload.value, '5')
  assert.equal(tile(tree, 'build').props.refreshing, false)
  const gets = orchestrator.gets

  mock.timers.tick(30_000)
  await cycle(page, { agentNames: [] })
  assert.equal(orchestrator.gets, gets)
  page.unmount()
})

test('a read that hangs does not hold the card past 90 s, and its late answer does not bring the wait back', async () => {
  const { default: PinnedWidgets } = await load('/src/components/PinnedWidgets.tsx')
  const orchestrator = widgetServer()
  mock.timers.enable({ apis: ['setTimeout', 'Date'], now: 0 })
  const strip = mount(PinnedWidgets)
  let tree = await cycle(strip, {})
  tile(tree, 'build').props.onRefresh!()
  await cycle(strip, {})

  orchestrator.holdNext = true
  mock.timers.tick(3000)
  await cycle(strip, {})
  assert.equal(orchestrator.gets, 2, 'the read is out and hangs')
  mock.timers.tick(84_000)
  tree = await cycle(strip, {})
  assert.equal(tile(tree, 'build').props.refreshing, true, 'at 87 s it is still awaited')
  assert.equal(orchestrator.gets, 2, 'no second read while one hangs')

  mock.timers.tick(3000)
  tree = await cycle(strip, {})
  assert.equal(tile(tree, 'build').props.refreshing, false, 'at 90 s Refresh works again')
  assert.equal(tile(tree, 'build').props.note, 'Still refreshing in the background. Reload later to see the new values.')

  orchestrator.release()
  tree = await cycle(strip, {})
  assert.equal(tile(tree, 'build').props.refreshing, false)
  assert.equal(tile(tree, 'build').props.note, 'Still refreshing in the background. Reload later to see the new values.')
  mock.timers.tick(30_000)
  await cycle(strip, {})
  assert.equal(orchestrator.gets, 2)
  strip.unmount()
})

test('a slow Reload answering after a newer poll does not bring back the old values', async () => {
  const { default: WidgetsView } = await load('/src/components/WidgetsView.tsx')
  const orchestrator = widgetServer()
  mock.timers.enable({ apis: ['setTimeout', 'Date'], now: 0 })
  const page = mount(WidgetsView)
  let tree = await cycle(page, { agentNames: [] })
  tile(tree, 'build').props.onRefresh!()
  tree = await cycle(page, { agentNames: [] })

  orchestrator.holdNext = true // Reload reads the old card, and its answer is slow
  elements(tree).find(e => e.type === 'button' && e.props['aria-label'] === 'Reload widgets')!.props.onClick!()
  await cycle(page, { agentNames: [] })
  orchestrator.cards = [card('build', { updatedAt: '2026-12-15T10:01:00Z', payload: { value: '9' } })]
  mock.timers.tick(3000)
  tree = await cycle(page, { agentNames: [] })
  assert.equal(orchestrator.gets, 3)
  assert.equal(tile(tree, 'build').props.card!.payload.value, '9')

  orchestrator.release()
  tree = await cycle(page, { agentNames: [] })
  assert.equal(tile(tree, 'build').props.card!.payload.value, '9', 'the older answer is dropped')
  assert.equal(tile(tree, 'build').props.refreshing, false)
  page.unmount()
})

test('after a read that hung is aborted at 90 s, the next accepted refresh reads again and updates the card', async () => {
  const { default: PinnedWidgets } = await load('/src/components/PinnedWidgets.tsx')
  const orchestrator = widgetServer()
  mock.timers.enable({ apis: ['setTimeout', 'Date'], now: 0 })
  const strip = mount(PinnedWidgets)
  let tree = await cycle(strip, {})
  tile(tree, 'build').props.onRefresh!()
  await cycle(strip, {})
  orchestrator.holdNext = true
  mock.timers.tick(3000)
  await cycle(strip, {})
  mock.timers.tick(87_000)
  tree = await cycle(strip, {})
  assert.equal(tile(tree, 'build').props.refreshing, false)
  assert.equal(orchestrator.aborted, true, 'the wait ended, so its read was aborted')

  tile(tree, 'build').props.onRefresh!()
  await cycle(strip, {})
  orchestrator.cards = [card('build', { updatedAt: '2026-12-15T10:05:00Z', payload: { value: '8' } })]
  mock.timers.tick(3000)
  tree = await cycle(strip, {})
  assert.equal(orchestrator.gets, 3, 'the hung read does not block this one')
  assert.equal(tile(tree, 'build').props.card!.payload.value, '8')
  assert.equal(tile(tree, 'build').props.refreshing, false)
  strip.unmount()
})

test('the late answer of an aborted read does not overwrite a card updated since by a 200', async () => {
  const { default: WidgetsView } = await load('/src/components/WidgetsView.tsx')
  const quotas = (value: string) => card('provider-quotas', { readOnly: true, refreshPrompt: null, pinnedOnDashboard: false, payload: { value } })
  const orchestrator = widgetServer(url => (url.includes('provider-quotas')
    ? json(quotas('fresh'))
    : json({ status: 'refreshing', workflowId: 'w', targetAgent: 'agent1' }, 202)))
  orchestrator.cards = [card('build'), quotas('old')]
  mock.timers.enable({ apis: ['setTimeout', 'Date'], now: 0 })
  const page = mount(WidgetsView)
  let tree = await cycle(page, { agentNames: [] })
  tile(tree, 'build').props.onRefresh!()
  await cycle(page, { agentNames: [] })
  orchestrator.holdNext = true // this read holds the old quotas
  mock.timers.tick(3000)
  await cycle(page, { agentNames: [] })
  mock.timers.tick(87_000)
  tree = await cycle(page, { agentNames: [] })
  assert.equal(orchestrator.aborted, true)

  tile(tree, 'provider-quotas').props.onRefresh!()
  tree = await cycle(page, { agentNames: [] })
  assert.equal(tile(tree, 'provider-quotas').props.card!.payload.value, 'fresh')
  orchestrator.release()
  tree = await cycle(page, { agentNames: [] })
  assert.equal(tile(tree, 'provider-quotas').props.card!.payload.value, 'fresh', 'the aborted read is not shown')
  assert.equal(tile(tree, 'build').props.refreshing, false)
  page.unmount()
})
