import { test } from 'node:test'
import assert from 'node:assert/strict'
import { fileURLToPath } from 'node:url'
import React, { type ReactElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { createServer } from 'vite'
import {
  LEGACY_DICTATED_PREFIX, LEGACY_DRAFT_PREFIX, LEGACY_LAST_AGENT_KEY, LEGACY_SEEN_KEY,
  migrateLegacyOwnerChatStorage, readScopedDictated, readScopedDraft, readScopedLastAgent,
  scopedDictatedKey, scopedDraftKey, scopedLastAgentKey, scopedSeenKey,
  writeScopedDictated, writeScopedDraft, writeScopedLastAgent,
} from './chatStorage.ts'
import { ChatActivityStore, seenKeyFor } from './chatActivity.ts'
import { buildWebInviteUrl, SESSION_VERSION_KEY } from './session.ts'
import { qrMatrix } from './qrMatrix.ts'
import { emptyPhoneSetupForm, phoneSetupCode } from './phoneSetup.ts'

class MemoryStorage {
  private map = new Map<string, string>()
  get length(): number { return this.map.size }
  key(index: number): string | null { return Array.from(this.map.keys())[index] ?? null }
  getItem(k: string): string | null { return this.map.get(k) ?? null }
  setItem(k: string, v: string): void { this.map.set(k, v) }
  removeItem(k: string): void { this.map.delete(k) }
}

test('owner legacy chat drafts migrate once to owner-scoped keys and delete legacy keys; member never sees them', () => {
  const store = new MemoryStorage()
  store.setItem(LEGACY_LAST_AGENT_KEY, 'agent1')
  store.setItem(LEGACY_SEEN_KEY, JSON.stringify({ agent1: 12 }))
  store.setItem(LEGACY_DRAFT_PREFIX + 'agent1', 'Owner private draft')
  store.setItem(LEGACY_DICTATED_PREFIX + 'agent1', '1')

  // Before migration, member reads nothing from legacy keys.
  assert.equal(readScopedDraft(store, 'u_m1', 'agent1'), '')
  assert.equal(readScopedLastAgent(store, 'u_m1'), '')
  assert.equal(readScopedDictated(store, 'u_m1', 'agent1'), false)

  // Owner migrates legacy keys once and deletes old unscoped keys immediately.
  migrateLegacyOwnerChatStorage(store)
  assert.equal(store.getItem(LEGACY_LAST_AGENT_KEY), null)
  assert.equal(store.getItem(LEGACY_SEEN_KEY), null)
  assert.equal(store.getItem(LEGACY_DRAFT_PREFIX + 'agent1'), null)
  assert.equal(store.getItem(LEGACY_DICTATED_PREFIX + 'agent1'), null)

  assert.equal(readScopedLastAgent(store, 'owner'), 'agent1')
  assert.equal(readScopedDraft(store, 'owner', 'agent1'), 'Owner private draft')
  assert.equal(readScopedDictated(store, 'owner', 'agent1'), true)
  assert.equal(store.getItem(scopedSeenKey('owner')), JSON.stringify({ agent1: 12 }))

  // Member writes its own draft on the same browser; owner and member remain isolated.
  writeScopedDraft(store, 'u_m1', 'agent1', 'Member draft')
  writeScopedLastAgent(store, 'u_m1', 'agent2')
  writeScopedDictated(store, 'u_m1', 'agent1', false)

  assert.equal(readScopedDraft(store, 'owner', 'agent1'), 'Owner private draft')
  assert.equal(readScopedDraft(store, 'u_m1', 'agent1'), 'Member draft')
  assert.equal(readScopedLastAgent(store, 'owner'), 'agent1')
  assert.equal(readScopedLastAgent(store, 'u_m1'), 'agent2')
  assert.equal(scopedDraftKey('owner', 'agent1'), 'fleet.chat.owner.draft.agent1')
  assert.equal(scopedDictatedKey('u_m1', 'agent1'), 'fleet.chat.u_m1.dictated.agent1')
  assert.equal(scopedLastAgentKey('u_m1'), 'fleet.chat.u_m1.lastAgent')
})

test('ChatActivityStore scopes seen positions per principal', () => {
  const store = new MemoryStorage()
  const noopFetch = async () => new Response('{}', { status: 200 })

  const ownerActivity = new ChatActivityStore({ fetch: noopFetch, storage: store, principalId: 'owner' })
  ownerActivity.markSeen('agent1', 25)
  assert.equal(store.getItem(seenKeyFor('owner')), JSON.stringify({ agent1: 25 }))
  assert.equal(store.getItem(seenKeyFor('u_m1')), null)

  const memberActivity = new ChatActivityStore({ fetch: noopFetch, storage: store, principalId: 'u_m1' })
  assert.deepEqual(memberActivity.snapshot().seen, {})
  memberActivity.markSeen('agent1', 3)
  assert.equal(store.getItem(seenKeyFor('u_m1')), JSON.stringify({ agent1: 3 }))
  assert.equal(store.getItem(seenKeyFor('owner')), JSON.stringify({ agent1: 25 }))
})

test('Web #signin invite URL and iOS setup payload both encode cleanly with qrMatrix', () => {
  const webUrl = buildWebInviteUrl('https://fleet.example', 'AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_-abcdE')
  const webMatrix = qrMatrix(webUrl)
  assert.ok(webMatrix.length >= 21 && webMatrix.length === webMatrix[0].length)

  const iosForm = emptyPhoneSetupForm('https://fleet.example')
  const ios = phoneSetupCode(iosForm, 'enr_id.enr_secret_1234567890')
  assert.ok('code' in ios)
  const iosMatrix = qrMatrix(ios.code)
  assert.ok(iosMatrix.length >= 21 && iosMatrix.length === iosMatrix[0].length)
})

test('Sidenav exposes Users only when usersEnabled is true (owner in auth mode) and hides it in open mode', async () => {
  const server = await createServer({
    root: fileURLToPath(new URL('..', import.meta.url)),
    configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null },
    appType: 'custom',
    define: { __APP_VERSION__: '"test"' },
  })
  try {
    const { default: Sidenav } = await server.ssrLoadModule('/src/components/Sidenav.tsx')
    const baseProps = {
      activeView: 'agents',
      usageEnabled: false,
      onNavigate: () => {},
      counts: {},
      attentionWorkflowCount: 0,
      unreadAlertCount: 0,
      unreadChatCount: 0,
      reprovisionAllState: 'idle',
      reprovisionAllMsg: '',
      onReprovisionAll: () => {},
      onReprovisionAllConfirm: () => {},
      onReprovisionAllCancel: () => {},
      onNewAgent: () => {},
      wsStatus: 'connected',
      lastUpdated: '',
      navOpen: false,
      onNavClose: () => {},
    }

    const withUsers = renderToStaticMarkup(React.createElement(Sidenav, { ...baseProps, usersEnabled: true }))
    assert.match(withUsers, />Users</)

    const openMode = renderToStaticMarkup(React.createElement(Sidenav, { ...baseProps, usersEnabled: false }))
    assert.doesNotMatch(openMode, />Users</)
  } finally {
    await server.close()
  }
})

test('SignInGate prompts to sign out and continue when #signin= link opens in a signed-in browser, and applies cross-tab account switches', async () => {
  const server = await createServer({
    root: fileURLToPath(new URL('..', import.meta.url)),
    configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null },
    appType: 'custom',
  })

  // Minimal hook harness with useState/useEffect/useRef/useCallback + window/document mocks.
  const storage = new MemoryStorage()
  const listeners = new Map<string, Set<(e: unknown) => void>>()
  const docListeners = new Map<string, Set<(e: unknown) => void>>()
  const inviteCode = 'AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_-abcdE'
  const origWindow = globalThis.window
  const origDocument = globalThis.document
  const origNavigator = globalThis.navigator
  const origFetch = globalThis.fetch

  const locationObj = { pathname: '/', search: '', hash: `#signin=${inviteCode}`, origin: 'https://fleet.example' }
  const historyCalls: string[] = []
  const winMock = {
    location: locationObj,
    history: { replaceState: (_s: unknown, _t: string, url: string) => { historyCalls.push(url); locationObj.hash = '' } },
    localStorage: storage,
    addEventListener: (type: string, fn: (e: unknown) => void) => {
      let set = listeners.get(type); if (!set) { set = new Set(); listeners.set(type, set) }
      set.add(fn)
    },
    removeEventListener: (type: string, fn: (e: unknown) => void) => { listeners.get(type)?.delete(fn) },
    dispatchEvent: (e: { type: string }) => { for (const fn of listeners.get(e.type) ?? []) fn(e); return true },
  }
  const docMock = {
    visibilityState: 'visible',
    addEventListener: (type: string, fn: (e: unknown) => void) => {
      let set = docListeners.get(type); if (!set) { set = new Set(); docListeners.set(type, set) }
      set.add(fn)
    },
    removeEventListener: (type: string, fn: (e: unknown) => void) => { docListeners.get(type)?.delete(fn) },
  }

  Object.defineProperty(globalThis, 'window', { value: winMock, configurable: true })
  Object.defineProperty(globalThis, 'document', { value: docMock, configurable: true })
  Object.defineProperty(globalThis, 'navigator', { value: { userAgent: 'Chrome/130 Mac OS X' }, configurable: true })

  let activeSessionBody: Record<string, unknown> = {
    authRequired: true, signedIn: true, kind: 'browser', userId: 'owner', displayName: 'Owner', role: 'owner', allowedAgents: null, deviceId: 'd1',
  }
  const fetchCalls: { url: string; method: string }[] = []
  globalThis.fetch = (async (input: string | URL | Request, init?: RequestInit) => {
    const url = String(input)
    const method = (init?.method ?? 'GET').toUpperCase()
    fetchCalls.push({ url, method })
    if (url === '/api/auth/session') {
      return new Response(JSON.stringify(activeSessionBody), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }
    if (url === '/api/auth/browser-session' && method === 'DELETE') {
      return new Response(null, { status: 204 })
    }
    if (url === '/api/auth/browser-session' && method === 'POST') {
      activeSessionBody = {
        authRequired: true, signedIn: true, kind: 'browser', userId: 'u_m1', displayName: 'Member One', role: 'member', allowedAgents: ['agent1'], deviceId: 'd2',
      }
      return new Response(JSON.stringify({ signedIn: true, kind: 'browser', userId: 'u_m1', role: 'member', deviceId: 'd2' }), { status: 200 })
    }
    return new Response(null, { status: 404 })
  }) as typeof fetch

  function mountGate<P>(component: (props: P) => ReactElement) {
    const slots: unknown[] = []
    const effects: (() => void)[] = []
    const render = (props: P): ReactElement => {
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
        useRef: (initial: unknown) => {
          const i = cursor++
          if (!(i in slots)) slots[i] = { current: initial }
          return slots[i]
        },
        useCallback: (fn: unknown) => { cursor++; return fn },
        useEffect: (effect: () => void, deps: unknown[]) => {
          const i = cursor++
          const prev = slots[i] as unknown[] | undefined
          const changed = !prev || !deps || deps.length !== prev.length || deps.some((d, idx) => !Object.is(d, prev[idx]))
          if (changed) { slots[i] = deps; effects.push(effect) }
        },
      }
      try { return component(props) } finally { internals.current = previous }
    }
    return { render, flush: () => { for (const effect of effects.splice(0)) effect() } }
  }

  const tick = () => new Promise<void>(resolve => setTimeout(resolve, 10))
  type El = ReactElement<{ children?: unknown; onClick?: () => void }>
  const walked = (n: unknown): n is El => React.isValidElement(n) && (typeof n.type === 'string' || n.type === React.Fragment)
  const elements = (n: unknown): El[] => Array.isArray(n) ? n.flatMap(elements) : walked(n) ? [n, ...elements(n.props.children)] : []
  const textOf = (n: unknown): string => Array.isArray(n) ? n.map(textOf).join('') : typeof n === 'string' || typeof n === 'number' ? String(n) : walked(n) ? textOf(n.props.children) : ''

  try {
    const { default: SignInGate } = await server.ssrLoadModule('/src/components/SignInGate.tsx')
    const gate = mountGate(SignInGate)
    gate.render({ children: React.createElement('div', null, 'child') })
    gate.flush()
    await tick()

    // Fragment was stripped from URL and prompt asks to sign out and continue (never silently dropped).
    assert.equal(locationObj.hash, '')
    assert.ok(historyCalls.length > 0)
    let tree = gate.render({ children: React.createElement('div', null, 'child') })
    gate.flush()
    const promptButtons = elements(tree).filter(e => e.type === 'button')
    const continueBtn = promptButtons.find(b => /Sign out and continue with invite/.test(textOf(b)))
    const keepBtn = promptButtons.find(b => /Keep current session/.test(textOf(b)))
    assert.ok(continueBtn, 'expected Sign out and continue with invite button')
    assert.ok(keepBtn, 'expected Keep current session button')

    // Click "Sign out and continue with invite": signs out owner and redeems member invite.
    continueBtn.props.onClick?.()
    await tick()
    tree = gate.render({ children: React.createElement('div', null, 'child') })
    gate.flush()
    assert.ok(fetchCalls.some(c => c.url === '/api/auth/browser-session' && c.method === 'DELETE'))
    assert.ok(fetchCalls.some(c => c.url === '/api/auth/browser-session' && c.method === 'POST'))
    // Provider key switched to member account.
    const providerProps = tree.props as { value: { session: { status: string; userId?: string; role?: string } }; children: ReactElement }
    assert.equal(providerProps.value.session.status, 'signed-in')
    assert.equal(providerProps.value.session.userId, 'u_m1')
    assert.equal(providerProps.value.session.role, 'member')
    assert.equal(providerProps.children.key, 'signed-in:u_m1:member')

    // Simulate another tab switching back to owner and bumping SESSION_VERSION_KEY.
    activeSessionBody = {
      authRequired: true, signedIn: true, kind: 'browser', userId: 'owner', displayName: 'Owner', role: 'owner', allowedAgents: null, deviceId: 'd3',
    }
    winMock.dispatchEvent({ type: 'storage', key: SESSION_VERSION_KEY } as unknown as { type: string })
    await tick()
    tree = gate.render({ children: React.createElement('div', null, 'child') })
    const updatedProps = tree.props as { value: { session: { status: string; userId?: string; role?: string } }; children: ReactElement }
    assert.equal(updatedProps.value.session.userId, 'owner')
    assert.equal(updatedProps.value.session.role, 'owner')
    assert.equal(updatedProps.children.key, 'signed-in:owner:owner')
  } finally {
    globalThis.fetch = origFetch
    Object.defineProperty(globalThis, 'window', { value: origWindow, configurable: true })
    Object.defineProperty(globalThis, 'document', { value: origDocument, configurable: true })
    Object.defineProperty(globalThis, 'navigator', { value: origNavigator, configurable: true })
    await server.close()
  }
})
