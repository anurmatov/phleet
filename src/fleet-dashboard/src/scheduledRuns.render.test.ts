// Run with `npm test` (node --test, Node ≥ 22.18 strips the types). Type-checked by `tsc -b`.
import { after, before, test } from 'node:test'
import assert from 'node:assert/strict'
import { fileURLToPath } from 'node:url'
import React, { type ReactElement } from 'react'
import { createServer, type ViteDevServer } from 'vite'
import type { WorkflowSummary } from './types.ts'

let server: ViteDevServer
before(async () => {
  server = await createServer({ root: fileURLToPath(new URL('..', import.meta.url)), configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null }, appType: 'custom' })
})
after(() => server.close())

// Renders one component with its own hook state, so a click can change it between renders. Child
// components are left unrendered: the assertions read the view's own elements.
function mount<P>(component: (props: P) => ReactElement) {
  const slots: unknown[] = []
  return (props: P): ReactElement => {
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
      useCallback: (fn: unknown) => { cursor++; return fn },
      useEffect: () => { cursor++ },
    }
    try { return component(props) } finally { internals.current = previous }
  }
}
type Element = ReactElement<{ children?: unknown; onClick?: () => void; className?: string; role?: string; 'aria-expanded'?: boolean }>
function hostElements(node: unknown): Element[] {
  if (Array.isArray(node)) return node.flatMap(hostElements)
  if (!React.isValidElement(node) || typeof node.type !== 'string') return []
  const element = node as Element
  return [element, ...hostElements(element.props.children)]
}
function text(node: unknown): string {
  if (Array.isArray(node)) return node.map(text).join('')
  if (typeof node === 'string' || typeof node === 'number') return String(node)
  return React.isValidElement(node) && typeof node.type === 'string' ? text((node as Element).props.children) : ''
}
const rowTypes = (tree: ReactElement) =>
  hostElements(tree).filter(e => e.props.className?.split(' ').includes('wf-type')).map(e => text(e.props.children))

const now = Date.now()
const at = (ms: number) => new Date(now + ms).toISOString()
const wf = (workflowType: string, over: Partial<WorkflowSummary> = {}): WorkflowSummary => ({
  workflowId: `${workflowType}-1`, runId: `run-${workflowType}`, workflowType, namespace: 'fleet', taskQueue: 'fleet',
  status: 'Running', startTime: at(-60_000), closeTime: null, issueNumber: null, prNumber: null, repo: null,
  docPrs: null, phase: null, gateRef: null, ...over,
})
const running = wf('RunningWorkflow')
const later = wf('LaterWorkflow', { executionTime: at(27 * 86_400_000 + 30_000) })
const soon = wf('SoonWorkflow', { executionTime: at(12 * 60_000 + 30_000) })

const workflowActions = {
  wfActionMsg: {}, signalStates: {}, signalMsg: {}, menuOpen: {}, signalConfirm: null, selectedWf: null,
  history: [], historyLoading: false, historyError: null, expandedEvents: new Set(),
  awaitsDecision: () => false, decisionSent: () => null, sendAgain: () => {}, getSignalDefs: () => [],
  wfActionState: () => 'idle', signalKey: (w: WorkflowSummary) => w.workflowId, wfKey: (w: WorkflowSummary) => w.workflowId,
  signalConfirmKey: () => '', wfStatusClass: () => '', openDetail: () => {}, toggleMenu: () => {},
}
const viewProps = (workflows: WorkflowSummary[]) => ({
  workflows, agentByWorkflow: {}, actions: workflowActions,
  lists: { filteredWorkflows: workflows, filteredCompletedWorkflows: [], completedCollapsed: true,
    completedLoading: false, nsFilter: 'all', namespaces: [], workflowsLoading: false },
})

test('the Workflows page keeps delayed runs out of Running, in a Scheduled section collapsed by default', async () => {
  const { default: View } = await server.ssrLoadModule('/src/components/WorkflowsView.tsx')
  const render = mount(View)
  const props = viewProps([later, running, soon])

  let tree = render(props)
  assert.deepEqual(rowTypes(tree), ['RunningWorkflow'])
  const title = hostElements(tree).find(e => e.type === 'h1')!
  assert.equal(text(title.props.children), 'Workflows1', 'the page count leaves scheduled runs out')

  const header = hostElements(tree).find(e => e.props.role === 'button' && text(e.props.children).startsWith('Scheduled'))!
  assert.ok(header)
  assert.equal(header.props['aria-expanded'], false)
  assert.equal(text(header.props.children), 'Scheduled2')

  header.props.onClick!()
  tree = render(props)
  assert.deepEqual(rowTypes(tree), ['RunningWorkflow', 'SoonWorkflow', 'LaterWorkflow'], 'soonest first, below Running')
  const ages = hostElements(tree).filter(e => e.props.className === 'wf-age').map(e => text(e.props.children))
  assert.deepEqual(ages.slice(1), ['in 12m', 'in 27d'])
})

test('with no scheduled runs there is no Scheduled section, and with only those Running says so', async () => {
  const { default: View } = await server.ssrLoadModule('/src/components/WorkflowsView.tsx')
  const none = mount(View)(viewProps([running]))
  assert.equal(hostElements(none).some(e => text(e.props.children).startsWith('Scheduled')), false)

  const onlyScheduled = mount(View)(viewProps([soon]))
  const empty = hostElements(onlyScheduled).find(e => e.props.className === 'wf-empty')!
  assert.equal(text(empty.props.children), 'No running workflows.')
})

// Agent cards are not rendered here, so their per-agent state can be any empty record.
const agentsProps = (workflows: WorkflowSummary[]) => ({
  sorted: [{ agentName: 'agent1', effectiveStatus: 'idle', currentTask: null }],
  actions: new Proxy({}, { get: () => ({}) }), workflowActions, workflows, configAgent: null, logViewer: null,
  workflowByAgent: {}, agentByWorkflow: {}, highlightedEntityId: null, chatAgents: new Set(),
  onViewLogs: () => {}, onEditConfig: () => {}, onClearHighlight: () => {}, onNewAgent: () => {}, onChat: () => {},
})

test('the Agents page leaves delayed runs out of Running workflows and counts them in the header', async () => {
  const { default: View } = await server.ssrLoadModule('/src/components/AgentsView.tsx')
  const pills = (tree: ReactElement) => hostElements(tree).filter(e => e.props.className === 'pill').map(e => text(e.props.children))

  const tree = mount(View)(agentsProps([later, running, soon]))
  assert.deepEqual(rowTypes(tree), ['RunningWorkflow'])
  assert.ok(pills(tree).includes('2 scheduled'))

  assert.equal(pills(mount(View)(agentsProps([running]))).some(p => p.endsWith('scheduled')), false)
})

test('workflow rows show an optional title without replacing the type', async () => {
  const { default: View } = await server.ssrLoadModule('/src/components/WorkflowsView.tsx')
  const { default: Agents } = await server.ssrLoadModule('/src/components/AgentsView.tsx')
  const titles = (tree: ReactElement) => hostElements(tree)
    .filter(e => e.props.className === 'wf-initiative').map(e => text(e.props.children))
  const titled = { ...running, title: 'Export orders' }
  const waiting = wf('WaitingWorkflow', { title: 'Check permissions' })
  const scheduled = { ...soon, title: 'Import catalogue' }
  const completed = wf('CompletedWorkflow', { title: 'Update pricing', status: 'Completed' })
  const base = viewProps([titled, waiting, scheduled])
  const props = {
    ...base,
    actions: { ...base.actions, awaitsDecision: (run: WorkflowSummary) => run === waiting },
    lists: { ...base.lists, filteredCompletedWorkflows: [completed], completedCollapsed: false },
  }
  const render = mount(View)
  const first = render(props)
  assert.ok(text(first).includes('RunningWorkflowExport orders'))
  assert.deepEqual(titles(first), ['Check permissions', 'Export orders', 'Update pricing'])
  hostElements(first).find(e => e.props.role === 'button' && text(e.props.children).startsWith('Scheduled'))!.props.onClick!()
  assert.ok(titles(render(props)).includes('Import catalogue'))
  assert.deepEqual(titles(mount(Agents)(agentsProps([titled]))), ['Export orders'])
  assert.deepEqual(titles(render(viewProps([running]))), [])
})

test('start modal payload sends a nonblank title separately from workflow input', async () => {
  const { startWorkflowBody } = await server.ssrLoadModule('/src/components/StartWorkflowModal.tsx')
  const type = { name: 'Example', namespace: 'fleet', taskQueue: 'fleet' }
  const input = { Title: 'Existing input field' }
  assert.deepEqual(startWorkflowBody(type, ' ', ' Export orders ', input),
    { workflowType: 'Example', namespace: 'fleet', taskQueue: 'fleet', title: 'Export orders', input })
  assert.equal('title' in startWorkflowBody(type, '', ' \t ', input), false)
})
