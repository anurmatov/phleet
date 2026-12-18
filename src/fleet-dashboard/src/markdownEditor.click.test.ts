// #810: the Edit / Preview toggle over the dashboard's markdown editors, driven through its real
// buttons. The tree it returns is then rendered for real, so the preview is the markdown AgentMarkdown
// produces, not a stand-in.
import { test } from 'node:test'
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import React, { type ReactElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { createServer, type ViteDevServer } from 'vite'

// One mounted component with its own useState; children are left to the real renderer.
function mount<P>(component: (props: P) => ReactElement | null) {
  const slots: unknown[] = []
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
    }
    try { return component(props) as ReactElement } finally { internals.current = previous }
  }
  return { render }
}
type El = ReactElement<{ children?: unknown; onClick?: () => void; 'aria-pressed'?: boolean; value?: string;
  className?: string; rows?: number; placeholder?: string; spellCheck?: boolean; onChange?: unknown }>
function elements(node: unknown): El[] {
  if (Array.isArray(node)) return node.flatMap(elements)
  if (!React.isValidElement(node)) return []
  const el = node as El
  return [el, ...elements(el.props.children)]
}
const toggle = (tree: unknown, label: string) =>
  elements(tree).find(e => e.type === 'button' && e.props.children === label)!
const textarea = (tree: unknown) => elements(tree).find(e => e.type === 'textarea')

let server: ViteDevServer
const load = async () => {
  server ??= await createServer({ root: fileURLToPath(new URL('..', import.meta.url)), configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null }, appType: 'custom' })
  return (await server.ssrLoadModule('/src/components/MarkdownEditor.tsx')).default
}
test.after(() => server?.close())

type Props = { value: string; onChange: (e: unknown) => void; rows?: number; className?: string; placeholder?: string; spellCheck?: boolean }

test('Edit is the caller\'s own textarea, every prop kept; the toggle says which mode is on', async () => {
  const editor = mount<Props>(await load())
  const changes: unknown[] = []
  const onChange = (e: unknown) => { changes.push(e) }
  const tree = editor.render({ value: '# Notes', onChange, rows: 8, className: 'instr-editor', placeholder: 'Instruction content…', spellCheck: false })

  const area = textarea(tree)!
  assert.equal(area.props.value, '# Notes')
  assert.deepEqual([area.props.className, area.props.rows, area.props.placeholder, area.props.spellCheck],
    ['instr-editor', 8, 'Instruction content…', false])
  assert.equal(area.props.onChange, onChange)
  assert.equal(toggle(tree, 'Edit').props['aria-pressed'], true)
  assert.equal(toggle(tree, 'Preview').props['aria-pressed'], false)
  const html = renderToStaticMarkup(tree)
  assert.match(html, /<button type="button"[^>]*aria-pressed="true"[^>]*>Edit<\/button>/)
})

test('Preview renders the draft as markdown, and switching back keeps the draft as it was', async () => {
  const editor = mount<Props>(await load())
  let changes = 0
  const props: Props = { value: '# Plan\n\n- ship it\n\n`code`', onChange: () => { changes++ }, rows: 20, className: 'instr-editor' }
  let tree = editor.render(props)

  toggle(tree, 'Preview').props.onClick!()
  tree = editor.render(props)
  assert.equal(textarea(tree), undefined)
  assert.equal(toggle(tree, 'Preview').props['aria-pressed'], true)
  const html = renderToStaticMarkup(tree)
  assert.match(html, /<h1[^>]*>Plan<\/h1>/)
  assert.match(html, /<li>ship it<\/li>/)
  assert.match(html, /class="md-editor-preview memory-cv-content memory-cv-content--md"/)

  toggle(tree, 'Edit').props.onClick!()
  tree = editor.render(props)
  assert.equal(textarea(tree)!.props.value, props.value)
  assert.equal(changes, 0, 'switching modes never edits the draft')
})

test('An empty draft previews as a hint, not a blank box', async () => {
  const editor = mount<Props>(await load())
  const props: Props = { value: '  \n', onChange: () => {} }
  let tree = editor.render(props)
  toggle(tree, 'Preview').props.onClick!()
  tree = editor.render(props)
  assert.match(renderToStaticMarkup(tree), /<p class="md-editor-empty">Nothing to preview\.<\/p>/)
})

test('every markdown editor in the dashboard has the toggle', () => {
  for (const [view, count] of [
    ['InstructionsView', 2], ['ProjectContextsView', 2], ['OutputStylesView', 2], ['MemoryContentView', 1],
  ] as const) {
    const source = readFileSync(new URL(`./components/${view}.tsx`, import.meta.url), 'utf8')
    assert.equal(source.match(/<MarkdownEditor\b/g)?.length ?? 0, count, view)
    assert.doesNotMatch(source, /<textarea\b/, `${view} still has a bare textarea`)
  }
})
