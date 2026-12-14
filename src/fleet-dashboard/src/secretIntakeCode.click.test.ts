// #758: signed out, the intake page asks for a Telegram code only when the owner clicks, never on mount.
import { test } from 'node:test'
import assert from 'node:assert/strict'
import { fileURLToPath } from 'node:url'
import React, { type ReactElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { createServer } from 'vite'

// Renders one component with its own hook state and collected effects, without a DOM.
function mount<P>(component: (props: P) => ReactElement) {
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
      useEffect: (effect: () => void, deps: unknown[]) => {
        const i = cursor++
        if (!(i in slots)) { slots[i] = deps; effects.push(effect) }
      },
    }
    try { return component(props) } finally { internals.current = previous }
  }
  return { render, flush: () => { for (const effect of effects.splice(0)) effect() } }
}
type Element = ReactElement<{ children?: unknown; onClick?: () => void; className?: string }>
// Host elements and fragments are walked; child components are left unrendered.
const walked = (node: unknown): node is Element =>
  React.isValidElement(node) && (typeof node.type === 'string' || node.type === React.Fragment)
function elements(node: unknown): Element[] {
  if (Array.isArray(node)) return node.flatMap(elements)
  if (!walked(node)) return []
  return [node, ...elements(node.props.children)]
}
function text(node: unknown): string {
  if (Array.isArray(node)) return node.map(text).join('')
  if (typeof node === 'string' || typeof node === 'number') return String(node)
  return walked(node) ? text(node.props.children) : ''
}
const tick = () => new Promise<void>(resolve => setImmediate(resolve))

test('signed out, nothing is requested until Send code to Telegram is clicked', async () => {
  const server = await createServer({ root: fileURLToPath(new URL('..', import.meta.url)), configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null }, appType: 'custom' })
  const originalFetch = globalThis.fetch
  const calls: { url: string; body: string }[] = []
  globalThis.fetch = (async (url: string, init?: RequestInit) => {
    calls.push({ url, body: String(init?.body) })
    return new Response(null, { status: 204 })
  }) as typeof fetch
  try {
    const { default: Page } = await server.ssrLoadModule('/src/components/SecretIntakePage.tsx')
    const token = 'A'.repeat(43)
    const page = mount(Page)
    let tree = page.render({ token, byCode: true })
    page.flush()
    await tick()
    assert.equal(calls.length, 0, 'mounting sends nothing')
    assert.doesNotMatch(renderToStaticMarkup(tree), /Sent only to/)
    // A code already sent for this link can be entered without sending another.
    assert.match(renderToStaticMarkup(tree), /<input id="intake-code"/)

    const send = elements(tree).find(e => e.type === 'button' && text(e.props.children) === 'Send code to Telegram')!
    assert.ok(send)
    send.props.onClick!()
    await tick()
    assert.deepEqual(calls.map(c => c.url), ['/api/secret-intake/request-code'])
    assert.deepEqual(JSON.parse(calls[0].body), { token })

    tree = page.render({ token, byCode: true })
    assert.match(renderToStaticMarkup(tree), /Code sent.*<input id="intake-code"/s)

    // Signed in, the same page reads the proposal on mount, as before.
    calls.length = 0
    const signedIn = mount(Page)
    signedIn.render({ token })
    signedIn.flush()
    await tick()
    assert.deepEqual(calls.map(c => c.url), ['/api/secret-intake/preview'])
  } finally { globalThis.fetch = originalFetch; await server.close() }
})
