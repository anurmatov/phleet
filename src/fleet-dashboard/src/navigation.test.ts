import { test } from 'node:test'
import assert from 'node:assert/strict'
import {
  NAV_GROUPS, NAV_ITEMS, OPEN_GROUPS_KEY, TAB_VIEWS, isGroupOpen, navItem, navigationCoversEveryView, readOpenGroups, saveOpenGroups,
} from './navigation.ts'
import { ACTIVE_VIEWS } from './activeViews.ts'

test('every page is in the navigation exactly once', () => {
  assert.equal(navigationCoversEveryView(), true)
  assert.equal(NAV_ITEMS.length, ACTIVE_VIEWS.length)
})

test('no group is empty and no two pages share a label', () => {
  for (const group of NAV_GROUPS) assert.ok(group.items.length > 0, `${group.label} is empty`)
  const labels = NAV_ITEMS.map(item => item.label)
  assert.equal(new Set(labels).size, labels.length)
})

test('the phone tabs are pages that exist, with room left for More', () => {
  for (const view of TAB_VIEWS) assert.ok(ACTIVE_VIEWS.includes(view))
  assert.ok(TAB_VIEWS.length <= 4)
})

test('a page is found by its view', () => {
  assert.equal(navItem('memory').label, 'Memory')
  assert.equal(navItem('wf-definitions').icon, 'definitions')
})

const openLabels = (...args: [Parameters<typeof isGroupOpen>[1], readonly string[], Parameters<typeof isGroupOpen>[3]]) =>
  NAV_GROUPS.filter(group => isGroupOpen(group, ...args)).map(group => group.label)

test('only Fleet is open at first, and the group of the page on screen opens with it', () => {
  assert.deepEqual(openLabels('agents', [], null), ['Fleet'])
  assert.deepEqual(openLabels('wf-definitions', [], null), ['Fleet', 'Automation'])
  assert.deepEqual(openLabels('alerts', [], null), ['Fleet', 'Settings'])
  assert.deepEqual(openLabels('alerts', ['Knowledge'], null), ['Fleet', 'Knowledge', 'Settings'])
})

test('folding the group of the page on screen holds for that page only, and never folds Fleet', () => {
  assert.deepEqual(openLabels('alerts', [], 'alerts'), ['Fleet'])
  assert.deepEqual(openLabels('users', [], 'alerts'), ['Fleet', 'Settings'])
  assert.deepEqual(openLabels('agents', [], 'agents'), ['Fleet'])
})

test('opened groups are remembered, and unreadable or refused storage means none', t => {
  const before = Object.getOwnPropertyDescriptor(globalThis, 'localStorage')
  const use = (value: unknown) => Object.defineProperty(globalThis, 'localStorage', { value, configurable: true })
  t.after(() => { if (before) Object.defineProperty(globalThis, 'localStorage', before); else Reflect.deleteProperty(globalThis, 'localStorage') })

  const saved = new Map<string, string>()
  use({ getItem: (key: string) => saved.get(key) ?? null, setItem: (key: string, value: string) => { saved.set(key, value) } })
  assert.deepEqual(readOpenGroups(), [])
  saveOpenGroups(['Settings'])
  assert.deepEqual(readOpenGroups(), ['Settings'])
  for (const broken of ['{', 'null', '{"Settings":true}', '[1]']) {
    saved.set(OPEN_GROUPS_KEY, broken)
    assert.deepEqual(readOpenGroups(), [], broken)
  }

  const refuse = () => { throw new Error('storage is disabled') }
  use({ getItem: refuse, setItem: refuse })
  assert.deepEqual(readOpenGroups(), [])
  assert.doesNotThrow(() => saveOpenGroups(['Settings']))
})
