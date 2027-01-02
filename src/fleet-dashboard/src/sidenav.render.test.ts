import { after, before, test } from 'node:test'
import assert from 'node:assert/strict'
import { fileURLToPath } from 'node:url'
import React from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { createServer, type ViteDevServer } from 'vite'
import { OPEN_GROUPS_KEY } from './navigation.ts'

let server: ViteDevServer
let Sidenav: React.ComponentType<Record<string, unknown>>
const storage = new Map<string, string>()
const localStorageBefore = Object.getOwnPropertyDescriptor(globalThis, 'localStorage')

before(async () => {
  Object.defineProperty(globalThis, 'localStorage', {
    value: { getItem: (key: string) => storage.get(key) ?? null }, configurable: true,
  })
  server = await createServer({
    root: fileURLToPath(new URL('..', import.meta.url)), configFile: false, appType: 'custom',
    server: { middlewareMode: true, hmr: false, watch: null }, define: { __APP_VERSION__: '"test"' },
  })
  Sidenav = (await server.ssrLoadModule('/src/components/Sidenav.tsx')).default
})
after(async () => {
  await server.close()
  if (localStorageBefore) Object.defineProperty(globalThis, 'localStorage', localStorageBefore)
  else Reflect.deleteProperty(globalThis, 'localStorage')
})

/** Each folding group as drawn: whether it is open, and whether its header carries the dot. */
function groups(props: Record<string, unknown>, opened: string[] = []) {
  storage.set(OPEN_GROUPS_KEY, JSON.stringify(opened))
  const html = renderToStaticMarkup(React.createElement(Sidenav, {
    activeView: 'agents', usageEnabled: true, usersEnabled: true, counts: {},
    attentionWorkflowCount: 0, unreadAlertCount: 0, unreadChatCount: 0,
    reprovisionAllState: 'idle', reprovisionAllMsg: '', wsStatus: 'connected', lastUpdated: '', navOpen: false,
    ...props,
  }))
  assert.match(html, /<div class="sidenav-section-label">Fleet<\/div><div id="sidenav-pages-Fleet">/)
  return Object.fromEntries([...html.matchAll(/<button[^>]*aria-expanded="(\w+)" aria-controls="([^"]+)"[^>]*><span>(\w+)<\/span>(.*?)<\/button><div id="([^"]+)"( hidden="")?>/g)]
    .map(([, expanded, controls, label, rest, id, hidden]) => {
      assert.equal(controls, id)
      assert.equal(expanded === 'true', hidden === undefined, `${label}: aria-expanded agrees with what is shown`)
      return [label, `${expanded === 'true' ? 'open' : 'folded'}${rest.includes('needs attention') ? ' !' : ''}`]
    }))
}

test('Knowledge, Automation and Settings start folded', () => {
  assert.deepEqual(groups({}), { Knowledge: 'folded', Automation: 'folded', Settings: 'folded' })
})

test('the group of the page on screen is open', () => {
  assert.deepEqual(groups({ activeView: 'wf-definitions' }), { Knowledge: 'folded', Automation: 'open', Settings: 'folded' })
  assert.deepEqual(groups({ activeView: 'alerts' }), { Knowledge: 'folded', Automation: 'folded', Settings: 'open' })
})

test('a group opened earlier in this browser is open again', () => {
  assert.deepEqual(groups({}, ['Knowledge']), { Knowledge: 'open', Automation: 'folded', Settings: 'folded' })
})

test('unread alerts mark Settings while it is folded, and only then', () => {
  assert.deepEqual(groups({ unreadAlertCount: 2 }), { Knowledge: 'folded', Automation: 'folded', Settings: 'folded !' })
  assert.equal(groups({ unreadAlertCount: 2 }, ['Settings']).Settings, 'open')
  // What waits under Fleet is always in sight, so it marks no other group.
  assert.equal(groups({ attentionWorkflowCount: 1, unreadChatCount: 1 }).Settings, 'folded')
})
