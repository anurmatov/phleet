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

test('UsersView discards delayed iOS invite response for user A after switching to user B', async () => {
  const server = await createServer({
    root: fileURLToPath(new URL('..', import.meta.url)),
    configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null },
    appType: 'custom',
  })

  const origWindow = globalThis.window
  const origDocument = globalThis.document
  const origFetch = globalThis.fetch

  Object.defineProperty(globalThis, 'window', {
    value: { location: { origin: 'https://fleet.example' }, setTimeout, clearTimeout, addEventListener: () => {}, removeEventListener: () => {} },
    configurable: true,
  })
  Object.defineProperty(globalThis, 'document', {
    value: { visibilityState: 'visible', addEventListener: () => {}, removeEventListener: () => {} },
    configurable: true,
  })

  let resolveUserAEnroll!: (resp: Response) => void
  const userAEnrollPromise = new Promise<Response>(r => { resolveUserAEnroll = r })

  globalThis.fetch = (async (input: string | URL | Request) => {
    const url = String(input)
    if (url === '/api/auth/users') {
      return new Response(JSON.stringify({
        users: [
          { userId: 'u_a', displayName: 'Member A', role: 'member', createdAt: '2026-01-01T00:00:00Z', revokedAt: null, allowedAgents: ['agent1'], activeDeviceCount: 0 },
          { userId: 'u_b', displayName: 'Member B', role: 'member', createdAt: '2026-01-02T00:00:00Z', revokedAt: null, allowedAgents: ['agent1'], activeDeviceCount: 0 },
        ],
      }), { status: 200 })
    }
    if (url === '/api/chat/agents') {
      return new Response(JSON.stringify({ available: true, agents: [{ agentName: 'agent1', displayName: 'Agent 1' }] }), { status: 200 })
    }
    if (url === '/api/auth/users/u_a/enrollments') return userAEnrollPromise
    return new Response(null, { status: 404 })
  }) as typeof fetch

  function mountView<P>(component: (props: P) => ReactElement) {
    const slots: unknown[] = []
    const effects: (() => void | (() => void))[] = []
    const cleanups: (() => void)[] = []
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
        useMemo: (fn: () => unknown) => { cursor++; return fn() },
        useEffect: (effect: () => void | (() => void), deps: unknown[]) => {
          const i = cursor++
          const prev = slots[i] as unknown[] | undefined
          const changed = !prev || !deps || deps.length !== prev.length || deps.some((d, idx) => !Object.is(d, prev[idx]))
          if (changed) { slots[i] = deps; effects.push(effect) }
        },
      }
      try { return component(props) } finally { internals.current = previous }
    }
    return {
      render,
      flush: () => {
        for (const effect of effects.splice(0)) {
          const cleanup = effect()
          if (typeof cleanup === 'function') cleanups.push(cleanup)
        }
      },
      unmount: () => { for (const cleanup of cleanups.splice(0)) cleanup() },
    }
  }

  const tick = () => new Promise<void>(resolve => setTimeout(resolve, 10))
  type El = ReactElement<{ children?: unknown; onClick?: () => void; label?: string }>
  const walked = (n: unknown): n is El => React.isValidElement(n) && (typeof n.type === 'string' || n.type === React.Fragment)
  const elements = (n: unknown): El[] => Array.isArray(n) ? n.flatMap(elements) : walked(n) ? [n, ...elements(n.props.children)] : []
  const textOf = (n: unknown): string => Array.isArray(n) ? n.map(textOf).join('') : typeof n === 'string' || typeof n === 'number' ? String(n) : walked(n) ? textOf(n.props.children) : ''

  try {
    const { default: UsersView } = await server.ssrLoadModule('/src/components/UsersView.tsx')
    const view = mountView(UsersView)
    view.render({})
    view.flush()
    await tick()

    // Open iOS setup for Member A and click "Show iOS QR code" (in-flight).
    let tree = view.render({})
    const iosButtons = elements(tree).filter(e => e.type === 'button' && textOf(e) === 'iOS setup')
    assert.equal(iosButtons.length, 2)
    iosButtons[0].props.onClick?.()

    tree = view.render({})
    const showBtn = elements(tree).find(e => e.type === 'button' && /Show iOS QR code/.test(textOf(e)))
    assert.ok(showBtn)
    showBtn.props.onClick?.()

    // Switch to Member B's iOS setup BEFORE Member A's enrollment response arrives.
    tree = view.render({})
    const iosButtonsNow = elements(tree).filter(e => e.type === 'button' && textOf(e) === 'iOS setup')
    iosButtonsNow[1].props.onClick?.()
    tree = view.render({})
    assert.match(textOf(tree), /iOS app setup for Member B/)

    // Now Member A's delayed response resolves.
    resolveUserAEnroll(new Response(JSON.stringify({ enrollmentCode: 'enrA.secretA1234567890' }), { status: 200 }))
    await tick()

    tree = view.render({})
    // Member B's panel must NOT display Member A's QR code or copy button.
    assert.match(textOf(tree), /iOS app setup for Member B/)
    assert.doesNotMatch(textOf(tree), /Copy setup code/)
    view.unmount()
  } finally {
    globalThis.fetch = origFetch
    Object.defineProperty(globalThis, 'window', { value: origWindow, configurable: true })
    Object.defineProperty(globalThis, 'document', { value: origDocument, configurable: true })
    await server.close()
  }
})

test('SignInGate discards stale owner session response when switch arrives mid-request, confirms logout on 503/network error, hides admin form on expired invite, and handles hashchange invite', async () => {
  const server = await createServer({
    root: fileURLToPath(new URL('..', import.meta.url)),
    configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null },
    appType: 'custom',
  })

  const origWindow = globalThis.window
  const origDocument = globalThis.document
  const origNavigator = globalThis.navigator
  const origFetch = globalThis.fetch

  function makeEnv(initialHash: string) {
    const storage = new MemoryStorage()
    const listeners = new Map<string, Set<(e: unknown) => void>>()
    const docListeners = new Map<string, Set<(e: unknown) => void>>()
    const locationObj = { pathname: '/', search: '', hash: initialHash, origin: 'https://fleet.example' }
    const winMock = {
      location: locationObj,
      history: { replaceState: (_s: unknown, _t: string, _url: string) => { locationObj.hash = '' } },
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
      dispatchEvent: (e: { type: string }) => { for (const fn of docListeners.get(e.type) ?? []) fn(e); return true },
    }
    Object.defineProperty(globalThis, 'window', { value: winMock, configurable: true })
    Object.defineProperty(globalThis, 'document', { value: docMock, configurable: true })
    Object.defineProperty(globalThis, 'navigator', { value: { userAgent: 'Chrome/130 Mac OS X' }, configurable: true })
    return { winMock, docMock, locationObj }
  }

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
  type El = ReactElement<{ children?: unknown; onClick?: () => void; type?: string }>
  const walked = (n: unknown): n is El => React.isValidElement(n) && (typeof n.type === 'string' || n.type === React.Fragment)
  const elements = (n: unknown): El[] => Array.isArray(n) ? n.flatMap(elements) : walked(n) ? [n, ...elements(n.props.children)] : []
  const textOf = (n: unknown): string => Array.isArray(n) ? n.map(textOf).join('') : typeof n === 'string' || typeof n === 'number' ? String(n) : walked(n) ? textOf(n.props.children) : ''

  try {
    const { default: SignInGate } = await server.ssrLoadModule('/src/components/SignInGate.tsx')

    // Case A (#10): Expired/used invite renders fresh-invite message WITHOUT admin-token form or password input.
    {
      const expiredCode = 'ExpiredInviteCode0123456789_-abcdef'
      makeEnv(`#signin=${expiredCode}`)
      globalThis.fetch = (async (input: string | URL | Request, init?: RequestInit) => {
        const url = String(input)
        const method = (init?.method ?? 'GET').toUpperCase()
        if (url === '/api/auth/session') return new Response(JSON.stringify({ error: 'Unauthorized', authRequired: true }), { status: 401 })
        if (url === '/api/auth/browser-session' && method === 'POST') return new Response(JSON.stringify({ error: 'Unauthorized' }), { status: 401 })
        return new Response(null, { status: 404 })
      }) as typeof fetch

      const gate = mountGate(SignInGate)
      gate.render({ children: React.createElement('div', null, 'child') })
      gate.flush()
      await tick()
      const tree = gate.render({ children: React.createElement('div', null, 'child') })
      const renderedText = textOf(tree)
      assert.match(renderedText, /expired or was already used/i)
      assert.match(renderedText, /fresh invite link or QR code/i)
      assert.doesNotMatch(renderedText, /ORCHESTRATOR_AUTH_TOKEN/)
      assert.equal(elements(tree).filter(e => e.type === 'input').length, 0)
    }

    // Case B (#5, #6, #11): Stale owner recheck discarded when switch arrives mid-request;
    // failed logout (503 & network) keeps session and does not redeem invite;
    // same-document hashchange strips fragment and shows switch prompt once.
    {
      const { winMock, locationObj } = makeEnv('')
      const ownerBody = { authRequired: true, signedIn: true, kind: 'browser', userId: 'owner', displayName: 'Owner', role: 'owner', allowedAgents: null, deviceId: 'd1' }
      const memberBody = { authRequired: true, signedIn: true, kind: 'browser', userId: 'u_m1', displayName: 'Member One', role: 'member', allowedAgents: ['agent1'], deviceId: 'd2' }
      let sessionCall = 0
      let resolveDelayedOwner!: (resp: Response) => void
      const delayedOwnerPromise = new Promise<Response>(r => { resolveDelayedOwner = r })
      let deleteBehavior: '503' | 'network' = '503'
      let postRedeems = 0

      globalThis.fetch = (async (input: string | URL | Request, init?: RequestInit) => {
        const url = String(input)
        const method = (init?.method ?? 'GET').toUpperCase()
        if (url === '/api/auth/session') {
          sessionCall++
          if (sessionCall === 1) return new Response(JSON.stringify(ownerBody), { status: 200 })
          if (sessionCall === 2) return delayedOwnerPromise
          return new Response(JSON.stringify(memberBody), { status: 200 })
        }
        if (url === '/api/auth/browser-session' && method === 'DELETE') {
          if (deleteBehavior === 'network') throw new Error('offline')
          return new Response(JSON.stringify({ error: 'sign_in_unavailable' }), { status: 503 })
        }
        if (url === '/api/auth/browser-session' && method === 'POST') {
          postRedeems++
          return new Response(JSON.stringify({ signedIn: true }), { status: 200 })
        }
        return new Response(null, { status: 404 })
      }) as typeof fetch

      const gate = mountGate(SignInGate)
      gate.render({ children: React.createElement('div', null, 'child') })
      gate.flush()
      await tick()
      let tree = gate.render({ children: React.createElement('div', null, 'child') })
      gate.flush()

      // Start recheck #1 (delayed owner response), then before it resolves a storage switch fires!
      winMock.dispatchEvent({ type: 'storage', key: SESSION_VERSION_KEY } as unknown as { type: string })
      await tick()
      winMock.dispatchEvent({ type: 'storage', key: SESSION_VERSION_KEY } as unknown as { type: string })
      // Resolve stale owner response: must be discarded and rerun must pick up memberBody!
      resolveDelayedOwner(new Response(JSON.stringify(ownerBody), { status: 200 }))
      await tick()

      tree = gate.render({ children: React.createElement('div', null, 'child') })
      gate.flush()
      const memberCtx = tree.props as { value: { session: { userId?: string; role?: string }; signOut: () => Promise<boolean> } }
      assert.equal(memberCtx.value.session.userId, 'u_m1')
      assert.equal(memberCtx.value.session.role, 'member')

      // Logout 503 and network failure both keep the signed-in session (return false, never signed-out).
      deleteBehavior = '503'
      assert.equal(await memberCtx.value.signOut(), false)
      tree = gate.render({ children: React.createElement('div', null, 'child') })
      assert.equal((tree.props as { value: { session: { userId?: string } } }).value.session.userId, 'u_m1')

      deleteBehavior = 'network'
      assert.equal(await memberCtx.value.signOut(), false)
      tree = gate.render({ children: React.createElement('div', null, 'child') })
      assert.equal((tree.props as { value: { session: { userId?: string } } }).value.session.userId, 'u_m1')

      // Same-document hashchange to #signin=<code> strips fragment and shows switch prompt once.
      const newInvite = 'HashChangeInviteCode0123456789_-abcd'
      locationObj.hash = `#signin=${newInvite}`
      winMock.dispatchEvent({ type: 'hashchange' })
      assert.equal(locationObj.hash, '')
      tree = gate.render({ children: React.createElement('div', null, 'child') })
      gate.flush()
      const continueBtn = elements(tree).find(e => e.type === 'button' && /Sign out and continue with invite/.test(textOf(e)))
      assert.ok(continueBtn)

      // Clicking "Sign out and continue with invite" while DELETE fails must NOT redeem invite.
      deleteBehavior = '503'
      continueBtn.props.onClick?.()
      await tick()
      tree = gate.render({ children: React.createElement('div', null, 'child') })
      assert.equal(postRedeems, 0)
      assert.match(textOf(tree), /Could not sign out/i)
    }

    // Case C: Visibility change during initial invite GET and during redemption POST queues
    // rechecks without cancelling or dropping the invite, showing the switch prompt once and
    // landing in the member shell.
    {
      const inviteCode = 'VisibilityRaceInviteCode0123456789_-abcd'
      const { docMock } = makeEnv(`#signin=${inviteCode}`)
      const ownerBody = { authRequired: true, signedIn: true, kind: 'browser', userId: 'owner', displayName: 'Owner', role: 'owner', allowedAgents: null, deviceId: 'd1' }
      const memberBody = { authRequired: true, signedIn: true, kind: 'browser', userId: 'u_m1', displayName: 'Member One', role: 'member', allowedAgents: ['agent1'], deviceId: 'd2' }
      let activeBody: Record<string, unknown> = ownerBody
      let resolveInitialGet!: (resp: Response) => void
      const initialGetPromise = new Promise<Response>(r => { resolveInitialGet = r })
      let resolveRedeemPost!: (resp: Response) => void
      const redeemPostPromise = new Promise<Response>(r => { resolveRedeemPost = r })
      let sessionGets = 0
      let redeemPosts = 0

      globalThis.fetch = (async (input: string | URL | Request, init?: RequestInit) => {
        const url = String(input)
        const method = (init?.method ?? 'GET').toUpperCase()
        if (url === '/api/auth/session') {
          sessionGets++
          if (sessionGets === 1) return initialGetPromise
          return new Response(JSON.stringify(activeBody), { status: 200 })
        }
        if (url === '/api/auth/browser-session' && method === 'DELETE') {
          return new Response(null, { status: 204 })
        }
        if (url === '/api/auth/browser-session' && method === 'POST') {
          redeemPosts++
          return redeemPostPromise
        }
        return new Response(null, { status: 404 })
      }) as typeof fetch

      const gate = mountGate(SignInGate)
      gate.render({ children: React.createElement('div', null, 'child') })
      gate.flush()

      // 1. Visibilitychange fires while initial GET /api/auth/session for the invite is still in flight.
      assert.equal(sessionGets, 1)
      docMock.dispatchEvent({ type: 'visibilitychange' })
      await tick()
      // Queued, not fired concurrently while invite resolution is busy.
      assert.equal(sessionGets, 1)

      // Initial GET resolves with owner -> switch prompt appears AND queued recheck reconciles without dropping prompt.
      resolveInitialGet(new Response(JSON.stringify(ownerBody), { status: 200 }))
      await tick()
      let tree = gate.render({ children: React.createElement('div', null, 'child') })
      gate.flush()
      assert.ok(sessionGets >= 2, 'queued recheck ran after invite resolution settled')
      const continueBtn = elements(tree).find(e => e.type === 'button' && /Sign out and continue with invite/.test(textOf(e)))
      assert.ok(continueBtn, 'switch prompt must remain visible once after visibilitychange during initial GET')

      // 2. Click continue: DELETE succeeds, POST /api/auth/browser-session is in flight.
      continueBtn.props.onClick?.()
      await tick()
      assert.equal(redeemPosts, 1)

      // Visibilitychange fires mid-redemption POST (before POST settles!).
      const getsBeforePostVis = sessionGets
      docMock.dispatchEvent({ type: 'visibilitychange' })
      await tick()
      assert.equal(sessionGets, getsBeforePostVis, 'recheck must stay queued while redemption POST is in flight')

      // Redemption POST settles -> browser lands in the member shell and queued recheck reconciles cleanly.
      activeBody = memberBody
      resolveRedeemPost(new Response(JSON.stringify({ signedIn: true, kind: 'browser', userId: 'u_m1', role: 'member', deviceId: 'd2' }), { status: 200 }))
      await tick()
      tree = gate.render({ children: React.createElement('div', null, 'child') })
      gate.flush()
      const ctx = tree.props as { value: { session: { status: string; userId?: string; role?: string } }; children: ReactElement }
      assert.equal(ctx.value.session.status, 'signed-in')
      assert.equal(ctx.value.session.userId, 'u_m1')
      assert.equal(ctx.value.session.role, 'member')
      assert.equal(ctx.children.key, 'signed-in:u_m1:member')
      assert.equal(redeemPosts, 1)
    }
  } finally {
    globalThis.fetch = origFetch
    Object.defineProperty(globalThis, 'window', { value: origWindow, configurable: true })
    Object.defineProperty(globalThis, 'document', { value: origDocument, configurable: true })
    Object.defineProperty(globalThis, 'navigator', { value: origNavigator, configurable: true })
    await server.close()
  }
})
