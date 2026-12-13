import type { WorkflowEvent, WorkflowSummary } from '../../types.ts'
import {
  PATH_DEFAULT,
  PATH_FOREACH_STEP,
  PATH_NOTIFY_STEP,
  type AnyStep,
  type StepPath,
} from './editorTypes.ts'
import { recordToKvRows } from './treeUtils.ts'

export type NodeExecutionStatus = 'completed' | 'running' | 'waiting' | 'failed' | 'pending'

export interface NodeExecutionInfo {
  status: NodeExecutionStatus
  /** Number of times this step ran (relevant inside loops). */
  attempts: number
  /** Resolved agent name for delegate steps. */
  agent?: string | null
  /** Most recent failure message, if any. */
  failureMessage?: string | null
  /** ISO timestamp of the latest matched event. */
  lastTimestamp?: string | null
  /** Chronological list of matched Temporal history events for click-to-inspect. */
  events: WorkflowEvent[]
}

export interface ExecutionOverlayResult {
  byNodeId: Map<string, NodeExecutionInfo>
  counts: Record<NodeExecutionStatus, number>
  /** Node ID of the currently running, waiting, or failed node (for auto-expanding and focusing). */
  focusNodeId: string | null
  /** Path to the focus node, if any. */
  focusPath: StepPath | null
}

interface IndexedStep {
  id: string
  path: StepPath
  step: AnyStep
  isNotifyStep: boolean
}

const BOOTSTRAP_ACTIVITIES = new Set(['LoadWorkflowDefinition', 'LoadWorkflowConfig'])

function escapeRegex(value: string): string {
  return value.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')
}

function walkSteps(
  step: AnyStep,
  path: StepPath,
  isNotifyStep: boolean,
  out: IndexedStep[],
): void {
  if (step._id) {
    out.push({ id: step._id, path, step, isNotifyStep })
  }
  if (Array.isArray(step.steps)) {
    step.steps.forEach((child, i) => walkSteps(child, [...path, i], false, out))
  }
  if (step.cases) {
    for (const [k, v] of Object.entries(step.cases)) {
      if (v && typeof v === 'object') walkSteps(v, [...path, k], false, out)
    }
  }
  if (step.default && typeof step.default === 'object') {
    walkSteps(step.default, [...path, PATH_DEFAULT], false, out)
  }
  if (step.step && typeof step.step === 'object') {
    walkSteps(step.step, [...path, PATH_FOREACH_STEP], false, out)
  }
  if (step.notifyStep && typeof step.notifyStep === 'object') {
    walkSteps(step.notifyStep, [...path, PATH_NOTIFY_STEP], true, out)
  }
}

/**
 * Extract the step name encoded by UniversalWorkflow.DelegationTaskId:
 * `"<workflowId>/<step.Name ?? 'delegate'>"` (optionally followed by `#branchPath`).
 */
export function extractStepNameFromInput(
  inputSummary: string | null | undefined,
  workflowId: string,
): string | null {
  if (!inputSummary || !workflowId) return null
  const re = new RegExp(`${escapeRegex(workflowId)}/([^"\\\\\\s,#\\]]+)`)
  const m = inputSummary.match(re)
  if (!m) return null
  const name = m[1]
  return name && name !== 'delegate' ? name : null
}

/** Milliseconds of a server timestamp. The orchestrator writes DateTime columns without an offset; they hold UTC. */
function parseServerTime(value: string | null | undefined): number | null {
  if (!value) return null
  const t = Date.parse(/(?:Z|[+-]\d\d:?\d\d)$/i.test(value) ? value : `${value}Z`)
  return Number.isNaN(t) ? null : t
}

/**
 * Whether the definition was saved after the run started: the run may have executed another step
 * tree than the current definition, so the graph overlay would put its events on the wrong steps.
 */
export function definitionChangedSinceRun(
  definitionUpdatedAt: string | null | undefined,
  runStartTime: string | null | undefined,
): boolean {
  const updated = parseServerTime(definitionUpdatedAt)
  const started = parseServerTime(runStartTime)
  return updated !== null && started !== null && updated > started
}

interface PairedActivity {
  activityType: string
  agent: string | null
  inputSummary: string | null
  scheduled: WorkflowEvent
  terminal: WorkflowEvent | null
  /** `unknown`: never closed in the history of a run that did not complete; its outcome is not known. */
  status: 'running' | 'completed' | 'failed' | 'unknown'
}

const TERMINAL_ACTIVITY_STATUS = new Map<string, 'completed' | 'failed'>([
  ['ActivityCompleted', 'completed'],
  ['ActivityFailed', 'failed'],
  ['ActivityTimedOut', 'failed'],
])

/**
 * The scheduled activity a terminal event closes. Temporal links them by scheduledEventId; when the
 * history carries it that is the answer. Otherwise only an unambiguous match is taken: the
 * orchestrator copies the scheduled event's activity type, agent and (on completion) input onto the
 * terminal event, so exactly one open activity must agree on all of them. Ambiguous → unattributed.
 */
function scheduledFor(ev: WorkflowEvent, open: Map<number, PairedActivity>): PairedActivity | null {
  if (typeof ev.scheduledEventId === 'number') return open.get(ev.scheduledEventId) ?? null
  const candidates = [...open.values()].filter(a =>
    a.activityType === (ev.activityType ?? '') &&
    a.agent === (ev.agent ?? null) &&
    (ev.inputSummary == null || a.inputSummary === ev.inputSummary),
  )
  return candidates.length === 1 ? candidates[0] : null
}

function pairActivityEvents(chronological: WorkflowEvent[], wfStatus: string): PairedActivity[] {
  const paired: PairedActivity[] = []
  const open = new Map<number, PairedActivity>()

  for (const ev of chronological) {
    if (ev.eventType === 'ActivityScheduled') {
      const actType = ev.activityType ?? ''
      if (BOOTSTRAP_ACTIVITIES.has(actType)) continue
      const entry: PairedActivity = {
        activityType: actType,
        agent: ev.agent ?? null,
        inputSummary: ev.inputSummary ?? null,
        scheduled: ev,
        terminal: null,
        status: 'running',
      }
      paired.push(entry)
      open.set(ev.eventId, entry)
    } else {
      const terminalStatus = TERMINAL_ACTIVITY_STATUS.get(ev.eventType)
      if (!terminalStatus || BOOTSTRAP_ACTIVITIES.has(ev.activityType ?? '')) continue
      const matched = scheduledFor(ev, open)
      if (!matched) continue
      open.delete(matched.scheduled.eventId)
      matched.terminal = ev
      matched.status = terminalStatus
    }
  }

  // Still open: running on a live run. On a closed run its outcome is unknown: only a matched
  // completion is success, since a completed run may have ignored a failure the history could not
  // attribute (e.g. a parallel delegate with ignoreFailure).
  const status = wfStatus.toLowerCase()
  for (const a of open.values()) {
    a.status = status === 'running' ? 'running' : 'unknown'
  }

  return paired
}

function getOrCreate(map: Map<string, NodeExecutionInfo>, id: string): NodeExecutionInfo {
  let info = map.get(id)
  if (!info) {
    info = { status: 'pending', attempts: 0, events: [] }
    map.set(id, info)
  }
  return info
}

function statusPriority(s: NodeExecutionStatus): number {
  switch (s) {
    case 'running': return 5
    case 'waiting': return 4
    case 'failed': return 3
    case 'completed': return 2
    case 'pending': return 1
  }
}

/**
 * Correlate a live or completed Temporal workflow execution (summary + history events)
 * onto the nodes of its UWE definition AST.
 */
export function computeExecutionOverlay(
  root: AnyStep,
  wf: WorkflowSummary,
  history: WorkflowEvent[],
): ExecutionOverlayResult {
  const chronological = [...history].sort((a, b) => a.eventId - b.eventId)
  const indexed: IndexedStep[] = []
  walkSteps(root, [], false, indexed)

  const byNodeId = new Map<string, NodeExecutionInfo>()
  const pathById = new Map<string, StepPath>()
  for (const item of indexed) {
    pathById.set(item.id, item.path)
  }

  // Build lookup lists
  const delegates = indexed.filter(
    i => i.step.type === 'delegate' || i.step.type === 'delegate_with_escalation',
  )
  const delegateByName = new Map<string, IndexedStep>()
  for (const d of delegates) {
    if (d.step.name) delegateByName.set(d.step.name, d)
  }
  const waitSteps = indexed.filter(i => i.step.type === 'wait_for_signal')
  const httpSteps = indexed.filter(i => i.step.type === 'http_request')
  const crossNsSteps = indexed.filter(i => i.step.type === 'cross_namespace_start')
  const failSteps = indexed.filter(i => i.step.type === 'fail')
  const setAttrSteps = indexed.filter(i => i.step.type === 'set_attribute')

  // 1. Match activities
  const paired = pairActivityEvents(chronological, wf.status)
  let delegateCursor = 0
  let httpCursor = 0
  let crossNsCursor = 0
  let lastMatchedId: string | null = null
  let runningId: string | null = null
  let failedId: string | null = null

  for (const act of paired) {
    let target: IndexedStep | undefined

    if (act.activityType === 'DelegateToAgent' || act.activityType === 'DelegateWithEscalation') {
      const stepName = extractStepNameFromInput(act.inputSummary, wf.workflowId)
      if (stepName && delegateByName.has(stepName)) {
        target = delegateByName.get(stepName)
      } else if (act.agent) {
        // Match next delegate whose literal target equals the agent, or fall back to any matching target
        const fromCursor = delegates
          .slice(delegateCursor)
          .find(d => d.step.target === act.agent)
        target = fromCursor ?? delegates.find(d => d.step.target === act.agent)
      }
      if (!target && delegates.length > 0) {
        target = delegates[Math.min(delegateCursor, delegates.length - 1)]
      }
      if (target) {
        const idx = delegates.indexOf(target)
        if (idx >= delegateCursor) delegateCursor = idx + 1
      }
    } else if (act.activityType === 'HttpRequest') {
      target = httpSteps.find(
        h => h.step.url && act.inputSummary && act.inputSummary.includes(h.step.url.split('{{')[0]),
      ) ?? httpSteps[Math.min(httpCursor, httpSteps.length - 1)]
      httpCursor++
    } else if (act.activityType === 'StartCrossNamespaceWorkflow') {
      target = crossNsSteps.find(
        c => c.step.workflowType && act.inputSummary && act.inputSummary.includes(c.step.workflowType),
      ) ?? crossNsSteps[Math.min(crossNsCursor, crossNsSteps.length - 1)]
      crossNsCursor++
    }

    if (!target) continue

    const info = getOrCreate(byNodeId, target.id)
    info.attempts += 1
    if (act.agent) info.agent = act.agent
    info.events.push(act.scheduled)
    if (act.terminal) info.events.push(act.terminal)
    info.lastTimestamp = act.terminal?.timestamp ?? act.scheduled.timestamp
    if (act.terminal?.failureMessage) info.failureMessage = act.terminal.failureMessage
    // Latest attempt status wins on this node (e.g. a retry that succeeded clears an earlier failure)
    if (act.status !== 'unknown') info.status = act.status

    lastMatchedId = target.id
    if (act.status === 'running') runningId = target.id
    if (act.status === 'failed') failedId = target.id
  }

  // 2. Match received signals → wait_for_signal gates. A signal resolves at most one wait, and the
  // history does not say which: it is attributed only when a single wait listens for its name.
  // Same-name waits (sequential gates) stay unmarked rather than marking a gate that has not run.
  for (const ev of chronological) {
    if (ev.eventType !== 'SignalReceived' || !ev.signalName) continue
    const matches = waitSteps.filter(w => w.step.signalName === ev.signalName)
    if (matches.length !== 1) continue
    const w = matches[0]
    const info = getOrCreate(byNodeId, w.id)
    info.attempts += 1
    info.events.push(ev)
    info.lastTimestamp = ev.timestamp
    info.status = 'completed'
    lastMatchedId = w.id
  }

  // 3. Match active waiting phase on a running workflow
  let waitingId: string | null = null
  const isRunning = wf.status.toLowerCase() === 'running'
  if (isRunning && wf.phase) {
    // Mark set_attribute nodes that set this phase as completed
    for (const sa of setAttrSteps) {
      const rows = recordToKvRows(sa.step.attributes)
      if (rows.some(r => r.key === 'Phase' && r.value === wf.phase)) {
        const info = getOrCreate(byNodeId, sa.id)
        if (info.status === 'pending') info.status = 'completed'
      }
    }

    // Check if a wait_for_signal owns this phase
    const waitingGate = waitSteps.find(w => w.step.phase === wf.phase)
    if (waitingGate && !runningId) {
      const info = getOrCreate(byNodeId, waitingGate.id)
      info.status = 'waiting'
      waitingId = waitingGate.id
    } else if (!runningId && waitSteps.length > 0) {
      // Fallback: if a notifyStep just completed and its parent wait_for_signal hasn't received a signal after it
      for (const w of waitSteps) {
        const notifyId = w.step.notifyStep?._id
        if (!notifyId) continue
        const notifyInfo = byNodeId.get(notifyId)
        if (!notifyInfo || notifyInfo.status !== 'completed') continue
        const waitInfo = byNodeId.get(w.id)
        const notifyLast = notifyInfo.events[notifyInfo.events.length - 1]?.eventId ?? 0
        const waitLast = waitInfo?.events[waitInfo.events.length - 1]?.eventId ?? 0
        if (notifyLast > waitLast) {
          const info = getOrCreate(byNodeId, w.id)
          info.status = 'waiting'
          waitingId = w.id
        }
      }
    }
  }

  // 4. Match WorkflowFailed to explicit `fail` step if no activity failed
  const wfFailedEvent = [...chronological].reverse().find(e => e.eventType === 'WorkflowFailed')
  if (wfFailedEvent && !failedId) {
    const msg = wfFailedEvent.failureMessage ?? ''
    const matchedFail = failSteps.find(f => {
      if (!f.step.message) return false
      const staticPrefix = f.step.message.split('{{')[0].trim()
      return staticPrefix.length >= 6 && msg.includes(staticPrefix)
    }) ?? (failSteps.length === 1 ? failSteps[0] : undefined)

    if (matchedFail) {
      const info = getOrCreate(byNodeId, matchedFail.id)
      info.status = 'failed'
      info.attempts = Math.max(1, info.attempts)
      info.failureMessage = msg || matchedFail.step.message
      info.lastTimestamp = wfFailedEvent.timestamp
      info.events.push(wfFailedEvent)
      failedId = matchedFail.id
    }
  }

  // 5. Roll up container statuses bottom-up so collapsed groups & container headers show live status
  function rollup(step: AnyStep): NodeExecutionStatus {
    const id = step._id
    const ownStatus = id ? (byNodeId.get(id)?.status ?? 'pending') : 'pending'
    const children: AnyStep[] = []
    if (Array.isArray(step.steps)) children.push(...step.steps)
    if (step.cases) children.push(...Object.values(step.cases))
    if (step.default) children.push(step.default)
    if (step.step) children.push(step.step)
    if (step.notifyStep) children.push(step.notifyStep)

    if (children.length === 0) return ownStatus

    let best: NodeExecutionStatus = ownStatus
    for (const child of children) {
      const childStatus = rollup(child)
      if (statusPriority(childStatus) > statusPriority(best)) {
        best = childStatus
      }
    }

    // For wait_for_signal, its own 'waiting' or 'completed' state takes priority over notifyStep's 'completed'
    if (step.type === 'wait_for_signal' && ownStatus !== 'pending') {
      return ownStatus
    }

    if (id && best !== 'pending' && ownStatus === 'pending') {
      const info = getOrCreate(byNodeId, id)
      info.status = best
    }
    return best
  }
  rollup(root)

  // 6. Terminal Start/Done status markers
  const startEvent = chronological.find(e => e.eventType === 'WorkflowStarted')
  byNodeId.set('__start__', {
    status: 'completed',
    attempts: 1,
    lastTimestamp: startEvent?.timestamp ?? wf.startTime,
    events: startEvent ? [startEvent] : [],
  })

  const lowerStatus = wf.status.toLowerCase()
  const doneEvent = [...chronological]
    .reverse()
    .find(e => e.eventType === 'WorkflowCompleted' || e.eventType === 'WorkflowFailed' || e.eventType === 'WorkflowCanceled')
  if (lowerStatus === 'completed') {
    byNodeId.set('__done__', {
      status: 'completed',
      attempts: 1,
      lastTimestamp: doneEvent?.timestamp ?? wf.closeTime,
      events: doneEvent ? [doneEvent] : [],
    })
  } else if (lowerStatus === 'failed' || lowerStatus === 'terminated') {
    byNodeId.set('__done__', {
      status: 'failed',
      attempts: 1,
      failureMessage: doneEvent?.failureMessage ?? wf.status,
      lastTimestamp: doneEvent?.timestamp ?? wf.closeTime,
      events: doneEvent ? [doneEvent] : [],
    })
  }

  // 7. Count leaf-level statuses for the header legend
  const counts: Record<NodeExecutionStatus, number> = {
    completed: 0,
    running: 0,
    waiting: 0,
    failed: 0,
    pending: 0,
  }
  for (const item of indexed) {
    const isContainer =
      item.step.type === 'sequence' ||
      item.step.type === 'loop' ||
      item.step.type === 'parallel' ||
      item.step.type === 'branch'
    if (isContainer) continue
    const st = byNodeId.get(item.id)?.status ?? 'pending'
    counts[st] += 1
  }

  const focusNodeId = runningId ?? waitingId ?? failedId ?? lastMatchedId ?? null
  const focusPath = focusNodeId ? (pathById.get(focusNodeId) ?? null) : null

  return { byNodeId, counts, focusNodeId, focusPath }
}
