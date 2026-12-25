// Run with `npm test` (node --test, Node ≥ 22.18 strips the types). Type-checked by `tsc -b`.
import { after, before, test } from 'node:test'
import assert from 'node:assert/strict'
import { fileURLToPath } from 'node:url'
import React, { createElement, type ReactElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { createServer, type ViteDevServer } from 'vite'
import type { ScheduleSummary, WorkflowSummary } from './types.ts'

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
      useMemo: (fn: () => unknown) => { cursor++; return fn() },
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
// The child-component elements named `name`, as the view created them (they are not rendered).
type Child = ReactElement<Record<string, unknown> & { children?: unknown }>
function children(node: unknown, name: string): Child[] {
  if (Array.isArray(node)) return node.flatMap(n => children(n, name))
  if (!React.isValidElement(node)) return []
  const element = node as Child
  const own = typeof element.type === 'function' && element.type.name === name ? [element] : []
  return [...own, ...children(element.props.children, name)]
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

test('the Workflows page leaves delayed runs out entirely: no Scheduled section, not in Running or its count (#853)', async () => {
  const { default: View } = await server.ssrLoadModule('/src/components/WorkflowsView.tsx')
  const tree = mount(View)(viewProps([later, running, soon]))

  assert.deepEqual(rowTypes(tree), ['RunningWorkflow'])
  const title = hostElements(tree).find(e => e.type === 'h1')!
  assert.equal(text(title.props.children), 'Workflows1', 'the page count leaves scheduled runs out')
  assert.equal(hostElements(tree).some(e => text(e.props.children).startsWith('Scheduled')), false)
  assert.equal(hostElements(tree).some(e => e.props.className === 'wf-age' && text(e.props.children).startsWith('in ')), false)
})

test('with only delayed runs, Running says there are none and where those runs are', async () => {
  const { default: View } = await server.ssrLoadModule('/src/components/WorkflowsView.tsx')
  const onlyScheduled = mount(View)(viewProps([soon]))
  const empty = hostElements(onlyScheduled).find(e => e.props.className === 'wf-empty')!
  assert.equal(text(empty.props.children), 'No running workflows. Runs waiting to start are under Schedules.')
})

// ── the Schedules page (#853) ────────────────────────────────────────────────

const recurring: ScheduleSummary = {
  scheduleId: 'nightly-review', namespace: 'fleet', workflowType: 'ReviewWorkflow', cronExpression: '0 3 * * *',
  cronExpressions: ['0 3 * * *'], intervals: [], timeZone: 'UTC', paused: false, memo: null,
}
const schedulesHtml = async (workflows: WorkflowSummary[], schedules: ScheduleSummary[] = [recurring]) => {
  const { default: Schedules } = await server.ssrLoadModule('/src/components/SchedulesView.tsx')
  return renderToStaticMarkup(createElement(Schedules, {
    schedules, workflows, actions: workflowActions, loading: false, workflowTypes: [], namespaces: [], onRefresh: () => {},
  }))
}
const sectionTitles = (html: string) => [...html.matchAll(/<span class="section-title">([^<]+)<\/span>/g)].map(m => m[1])
const oneTimeTypes = (html: string) => [...html.matchAll(/<div class="wf-type wf-type-clickable"[^>]*>([A-Za-z]+)/g)].map(m => m[1])

test('the Schedules page lists delayed runs as One-time, soonest first, above Recurring', async () => {
  const titled = { ...soon, title: 'Import catalogue' }
  const html = await schedulesHtml([later, running, titled])

  assert.deepEqual(sectionTitles(html), ['One-time', 'Recurring'])
  assert.deepEqual(oneTimeTypes(html), ['SoonWorkflow', 'LaterWorkflow'], 'a running workflow is not a schedule')
  assert.match(html, /<span class="section-title">One-time<\/span><span class="section-count">2<\/span>/)
  assert.match(html, /<h1 class="view-page-title">Schedules<span class="section-count">3<\/span><\/h1>/)
  assert.ok(html.includes('nightly-review'))
  assert.ok(html.includes('<span class="wf-initiative" title="Import catalogue">Import catalogue</span>'))
  // A countdown and the exact time it fires, for each.
  assert.deepEqual([...html.matchAll(/<span class="wf-age">([^<]+)<\/span>/g)].map(m => m[1]), ['in 12m', 'in 27d'])
  for (const run of [soon, later])
    assert.ok(html.includes(`<span class="sched-fire">${new Date(run.executionTime!).toLocaleString()}</span>`))
  // Each can be cancelled or killed before it starts.
  assert.equal(html.match(/title="Cancel before it starts"/g)?.length, 2)
  assert.equal(html.match(/aria-label="Kill"/g)?.length, 2)
})

test('a delayed run whose time has come is no longer a schedule: it is under Workflows, Running', async () => {
  const fired = wf('FiredWorkflow', { startTime: at(-120_000), executionTime: at(-1_000) })
  const html = await schedulesHtml([fired])
  assert.deepEqual(sectionTitles(html), ['Recurring'], 'no One-time section with nothing waiting')
  assert.equal(html.includes('FiredWorkflow'), false)

  const { default: View } = await server.ssrLoadModule('/src/components/WorkflowsView.tsx')
  assert.deepEqual(rowTypes(mount(View)(viewProps([fired]))), ['FiredWorkflow'])
})

test('the namespace filter covers one-time runs too, and with only those Recurring says it has none', async () => {
  const elsewhere = wf('ElsewhereWorkflow', { namespace: 'other', executionTime: at(3_600_000) })
  const html = await schedulesHtml([elsewhere])
  assert.deepEqual([...html.matchAll(/<button class="seg-btn ns-btn[^"]*">([^<]+)<\/button>/g)].map(m => m[1]), ['all', 'fleet', 'other'])

  const onlyOneTime = await schedulesHtml([elsewhere], [])
  assert.ok(onlyOneTime.includes('<div class="view-empty">No recurring schedules.</div>'))
  assert.equal(onlyOneTime.includes('No schedules found.'), false)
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
  // The scheduled run's title is on the Schedules page (above), not here.
  assert.deepEqual(titles(first), ['Check permissions', 'Export orders', 'Update pricing'])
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

// A clock the test moves; Date.now is restored after each use.
async function atClock(start: string, body: (move: (iso: string) => void) => Promise<void>) {
  const real = Date.now
  let clock = Date.parse(start)
  Date.now = () => clock
  try { await body(iso => { clock = Date.parse(iso) }) } finally { Date.now = real }
}
const onAction = (row: Child) => row.props.onAction as (wf: WorkflowSummary, action: string) => void
const waiting = (over: Partial<WorkflowSummary> = {}) =>
  wf('WaitingWorkflow', { startTime: '2027-01-01T09:00:00Z', executionTime: '2027-01-01T10:05:00Z', ...over })
const schedulesProps = (workflows: WorkflowSummary[], runAction: (w: WorkflowSummary, a: string) => void = () => {}) => ({
  schedules: [recurring], workflows, actions: { ...workflowActions, runAction },
  loading: false, workflowTypes: [], namespaces: [], onRefresh: () => {},
})

for (const action of ['cancel', 'terminate']) {
  test(`a One-time ${action} confirmed at or after the run's execution time dispatches nothing, and the bar goes`, async () => {
    const { default: Schedules } = await server.ssrLoadModule('/src/components/SchedulesView.tsx')
    await atClock('2027-01-01T10:00:00Z', async move => {
      const dispatched: string[] = []
      const run = waiting()
      const props = schedulesProps([run], (_w, a) => dispatched.push(a))
      const render = mount(Schedules)

      onAction(children(render(props), 'OneTimeRow')[0])(run, action)
      const bar = children(render(props), 'ConfirmBar')[0]
      assert.ok(bar, 'the confirmation is shown while the run waits')

      for (const later of ['2027-01-01T10:05:00Z', '2027-01-01T10:06:00Z']) {
        move(later)
        ;(bar.props.onConfirm as () => void)()
      }
      assert.deepEqual(dispatched, [], 'not at the execution time, and not after it')

      const after = render(props)
      assert.equal(children(after, 'ConfirmBar').length, 0, 'the run left One-time, and its confirmation with it')
      assert.equal(children(after, 'OneTimeRow').length, 0)
    })
  })
}

test('a One-time confirmation still acts before the run starts', async () => {
  const { default: Schedules } = await server.ssrLoadModule('/src/components/SchedulesView.tsx')
  await atClock('2027-01-01T10:00:00Z', async move => {
    const dispatched: string[] = []
    const run = waiting()
    const props = schedulesProps([run], (_w, a) => dispatched.push(a))
    const render = mount(Schedules)
    onAction(children(render(props), 'OneTimeRow')[0])(run, 'terminate')
    move('2027-01-01T10:04:59Z')
    ;(children(render(props), 'ConfirmBar')[0].props.onConfirm as () => void)()
    assert.deepEqual(dispatched, ['terminate'])
  })
})

test('when the selected namespace is no longer offered, the page falls back to all', async () => {
  const { default: Schedules } = await server.ssrLoadModule('/src/components/SchedulesView.tsx')
  await atClock('2027-01-01T10:00:00Z', async move => {
    const props = schedulesProps([waiting({ namespace: 'other' })])
    const render = mount(Schedules)
    hostElements(render(props)).find(e => e.props.className?.includes('ns-btn') && text(e.props.children) === 'other')!.props.onClick!()

    let tree = render(props)
    assert.equal(children(tree, 'OneTimeRow').length, 1)
    assert.equal(children(tree, 'ScheduleCard').length, 0, 'the fleet schedule is filtered out')

    // Its only run fires: "other" is gone from the selector, and so is the filter.
    move('2027-01-01T10:05:00Z')
    tree = render(props)
    assert.equal(hostElements(tree).some(e => e.props.className?.includes('ns-btn')), false)
    assert.equal(children(tree, 'ScheduleCard').length, 1, 'the remaining schedule is shown, not hidden by a stale filter')
    assert.equal(hostElements(tree).some(e => e.props.className === 'view-empty'), false)
  })
})
