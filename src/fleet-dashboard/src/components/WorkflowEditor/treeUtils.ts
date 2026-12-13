import {
  PATH_DEFAULT,
  PATH_FOREACH_STEP,
  PATH_NOTIFY_STEP,
  type AnyStep,
  type BranchCaseValue,
  type StepPath,
} from './editorTypes.ts'
import { makeStep } from './stepDefaults.ts'

let _nextId = 1
export function genId(): string {
  return `n${_nextId++}`
}

/** Recursively assign stable `_id` values to every step node in the AST (including default, forEach step, notifyStep). */
export function ensureIds(step: AnyStep): AnyStep {
  const s: AnyStep = { ...step, _id: step._id ?? genId() }
  if (Array.isArray(s.steps)) s.steps = s.steps.map(ensureIds)
  if (s.cases) {
    const cases: Record<string, BranchCaseValue> = {}
    for (const [k, v] of Object.entries(s.cases)) {
      cases[k] = v && typeof v === 'object' ? ensureIds(v) : v
    }
    s.cases = cases
  }
  if (s.default && typeof s.default === 'object') {
    s.default = ensureIds(s.default)
  }
  if (s.step && typeof s.step === 'object') {
    s.step = ensureIds(s.step)
  }
  if (s.notifyStep && typeof s.notifyStep === 'object') {
    // The engine's notifyStep slot is a concrete DelegateStep: a definition may leave out its `type`.
    const notify = s.notifyStep.type === undefined
      ? { ...s.notifyStep, type: 'delegate' as const, _implicitType: true }
      : s.notifyStep
    s.notifyStep = ensureIds(notify)
  }
  return s
}

/** Deep-clone a step tree assigning fresh `_id` values to every node. */
export function cloneStepWithNewIds(step: AnyStep): AnyStep {
  return ensureIds(stripIds(step))
}

/**
 * Strip internal `_id` fields recursively while preserving every other UWE property untouched.
 * With `wire`, also drop the `type` the editor filled into a notifyStep that was loaded without one.
 */
export function stripIds(step: AnyStep, wire = false): AnyStep {
  let out: AnyStep = { ...step }
  delete out._id
  delete out._implicitType
  if (wire && step._implicitType && out.type === 'delegate') {
    const { type: _type, ...rest } = out
    out = rest as AnyStep
  }
  if (Array.isArray(out.steps)) out.steps = out.steps.map(s => stripIds(s, wire))
  if (out.cases) {
    const cases: Record<string, BranchCaseValue> = {}
    for (const [k, v] of Object.entries(out.cases)) {
      cases[k] = v && typeof v === 'object' ? stripIds(v, wire) : v
    }
    out.cases = cases
  }
  if (out.default && typeof out.default === 'object') {
    out.default = stripIds(out.default, wire)
  }
  if (out.step && typeof out.step === 'object') {
    out.step = stripIds(out.step, wire)
  }
  if (out.notifyStep && typeof out.notifyStep === 'object') {
    out.notifyStep = stripIds(out.notifyStep, wire)
  }
  return out
}

export function serializeStep(step: AnyStep): string {
  return JSON.stringify(stripIds(step, true), null, 2)
}

export function deserializeStep(json: string): AnyStep {
  const parsed = JSON.parse(json) as AnyStep
  return ensureIds(parsed)
}

/** Format a StepPath identically to validation.ts path strings (e.g. `root.steps[0].default`). */
export function formatStepPath(path: StepPath): string {
  if (path.length === 0) return 'root'
  let out = 'root'
  for (const seg of path) {
    if (typeof seg === 'number') out += `.steps[${seg}]`
    else if (seg === PATH_DEFAULT) out += '.default'
    else if (seg === PATH_FOREACH_STEP) out += '.step'
    else if (seg === PATH_NOTIFY_STEP) out += '.notifyStep'
    else out += `.cases["${seg}"]`
  }
  return out
}

export function pathsEqual(a: StepPath, b: StepPath): boolean {
  if (a.length !== b.length) return false
  return a.every((v, i) => v === b[i])
}

export function getStepAtPath(root: AnyStep, path: StepPath): AnyStep | null {
  let curr: AnyStep | undefined = root
  for (const seg of path) {
    if (!curr) return null
    if (typeof seg === 'number') {
      curr = curr.steps?.[seg]
    } else if (seg === PATH_DEFAULT) {
      curr = curr.default
    } else if (seg === PATH_FOREACH_STEP) {
      curr = curr.step
    } else if (seg === PATH_NOTIFY_STEP) {
      curr = curr.notifyStep
    } else {
      curr = curr.cases?.[seg]
    }
  }
  return curr ?? null
}

export function updateStepAtPath(
  root: AnyStep,
  path: StepPath,
  updater: (s: AnyStep) => AnyStep,
): AnyStep {
  if (path.length === 0) return updater(root)
  const [head, ...tail] = path
  if (typeof head === 'number') {
    const steps = [...(root.steps ?? [])]
    if (head < 0 || head >= steps.length) return root
    steps[head] = updateStepAtPath(steps[head], tail, updater)
    return { ...root, steps }
  }
  if (head === PATH_DEFAULT) {
    if (!root.default) return root
    return { ...root, default: updateStepAtPath(root.default, tail, updater) }
  }
  if (head === PATH_FOREACH_STEP) {
    if (!root.step) return root
    return { ...root, step: updateStepAtPath(root.step, tail, updater) }
  }
  if (head === PATH_NOTIFY_STEP) {
    if (!root.notifyStep) return root
    return { ...root, notifyStep: updateStepAtPath(root.notifyStep, tail, updater) }
  }
  const cases = { ...(root.cases ?? {}) }
  const existing = cases[head]
  if (existing && typeof existing === 'object') {
    cases[head] = updateStepAtPath(existing, tail, updater)
  }
  return { ...root, cases }
}

export function insertStepAtPath(
  root: AnyStep,
  parentPath: StepPath,
  index: number,
  step: AnyStep,
): AnyStep {
  return updateStepAtPath(root, parentPath, parent => {
    const steps = [...(parent.steps ?? [])]
    const clamped = Math.max(0, Math.min(index, steps.length))
    steps.splice(clamped, 0, ensureIds(step))
    return { ...parent, steps }
  })
}

export function removeStepAtPath(root: AnyStep, path: StepPath): AnyStep {
  if (path.length === 0) return root
  const parentPath = path.slice(0, -1)
  const lastSeg = path[path.length - 1]
  return updateStepAtPath(root, parentPath, parent => {
    if (typeof lastSeg === 'number') {
      const steps = [...(parent.steps ?? [])]
      steps.splice(lastSeg, 1)
      return { ...parent, steps }
    }
    if (lastSeg === PATH_DEFAULT) {
      const next = { ...parent }
      delete next.default
      return next
    }
    if (lastSeg === PATH_FOREACH_STEP) {
      const next = { ...parent }
      delete next.step
      return next
    }
    if (lastSeg === PATH_NOTIFY_STEP) {
      const next = { ...parent }
      delete next.notifyStep
      return next
    }
    const cases = { ...(parent.cases ?? {}) }
    delete cases[lastSeg]
    return { ...parent, cases }
  })
}

/**
 * Wrap the step at `path` inside a container (`loop`, `sequence`, `parallel`, or `branch`).
 * Returns the updated tree and the path of the newly created container.
 */
export function wrapStepInContainer(
  root: AnyStep,
  path: StepPath,
  containerType: 'loop' | 'sequence' | 'parallel' | 'branch',
): { root: AnyStep; containerPath: StepPath } {
  const existing = getStepAtPath(root, path)
  if (!existing) return { root, containerPath: path }
  const wrapped: AnyStep =
    containerType === 'branch'
      ? ensureIds({
          ...makeStep('branch'),
          cases: { match: existing },
        })
      : ensureIds({
          ...makeStep(containerType),
          steps: [existing],
        })
  return {
    root: updateStepAtPath(root, path, () => wrapped),
    containerPath: path,
  }
}

export function moveStep(
  root: AnyStep,
  fromPath: StepPath,
  toParentPath: StepPath,
  toIndex: number,
): AnyStep {
  const step = getStepAtPath(root, fromPath)
  if (!step) return root
  let adjustedIndex = toIndex
  const fromParent = fromPath.slice(0, -1)
  const fromIdx = fromPath[fromPath.length - 1]
  if (
    typeof fromIdx === 'number' &&
    pathsEqual(fromParent, toParentPath) &&
    fromIdx < toIndex
  ) {
    adjustedIndex = toIndex - 1
  }
  const without = removeStepAtPath(root, fromPath)
  return insertStepAtPath(without, toParentPath, adjustedIndex, step)
}

export type NodeInfo = {
  path: StepPath
  step: AnyStep
  parentPath: StepPath
  segment: number | string | null
  depth: number
}

export function buildNodeMap(
  root: AnyStep,
  path: StepPath = [],
  parentPath: StepPath = [],
  segment: number | string | null = null,
  depth = 0,
): Map<string, NodeInfo> {
  const map = new Map<string, NodeInfo>()
  if (root._id) map.set(root._id, { path, step: root, parentPath, segment, depth })
  if (Array.isArray(root.steps)) {
    root.steps.forEach((child, i) => {
      for (const [k, v] of buildNodeMap(child, [...path, i], path, i, depth + 1)) {
        map.set(k, v)
      }
    })
  }
  if (root.cases) {
    for (const [key, val] of Object.entries(root.cases)) {
      if (val && typeof val === 'object') {
        for (const [k, v] of buildNodeMap(val, [...path, key], path, key, depth + 1)) {
          map.set(k, v)
        }
      }
    }
  }
  if (root.default && typeof root.default === 'object') {
    for (const [k, v] of buildNodeMap(
      root.default,
      [...path, PATH_DEFAULT],
      path,
      PATH_DEFAULT,
      depth + 1,
    )) {
      map.set(k, v)
    }
  }
  if (root.step && typeof root.step === 'object') {
    for (const [k, v] of buildNodeMap(
      root.step,
      [...path, PATH_FOREACH_STEP],
      path,
      PATH_FOREACH_STEP,
      depth + 1,
    )) {
      map.set(k, v)
    }
  }
  if (root.notifyStep && typeof root.notifyStep === 'object') {
    for (const [k, v] of buildNodeMap(
      root.notifyStep,
      [...path, PATH_NOTIFY_STEP],
      path,
      PATH_NOTIFY_STEP,
      depth + 1,
    )) {
      map.set(k, v)
    }
  }
  return map
}

export function countSteps(step: AnyStep): number {
  let n = 1
  if (Array.isArray(step.steps)) {
    for (const c of step.steps) n += countSteps(c)
  }
  if (step.cases) {
    for (const v of Object.values(step.cases)) {
      if (v && typeof v === 'object') n += countSteps(v)
    }
  }
  if (step.default && typeof step.default === 'object') n += countSteps(step.default)
  if (step.step && typeof step.step === 'object') n += countSteps(step.step)
  if (step.notifyStep && typeof step.notifyStep === 'object') n += countSteps(step.notifyStep)
  return n
}

export function isCollapsibleStep(step: AnyStep): boolean {
  if (step.type === 'loop') return (step.steps?.length ?? 0) > 0
  if (step.type === 'sequence') return (step.steps?.length ?? 0) > 0
  if (step.type === 'parallel') {
    return (step.steps?.length ?? 0) > 0 || !!step.step
  }
  if (step.type === 'branch') {
    return Object.keys(step.cases ?? {}).length > 0 || !!step.default
  }
  if (step.type === 'wait_for_signal') return !!step.notifyStep
  return false
}

/** Collect all ancestor `_id`s along `path` (excluding the leaf itself) so we can uncollapse them on jump/focus. */
export function ancestorIdsForPath(root: AnyStep, path: StepPath): string[] {
  const ids: string[] = []
  let curr: AnyStep | undefined = root
  for (let i = 0; i < path.length; i++) {
    if (!curr) break
    if (curr._id) ids.push(curr._id)
    const seg = path[i]
    if (typeof seg === 'number') curr = curr.steps?.[seg]
    else if (seg === PATH_DEFAULT) curr = curr.default
    else if (seg === PATH_FOREACH_STEP) curr = curr.step
    else if (seg === PATH_NOTIFY_STEP) curr = curr.notifyStep
    else curr = curr.cases?.[seg]
  }
  return ids
}

/**
 * Normalize attributes / headers that may be stored as either a backend Record<string, string>
 * or a legacy editor Array<{ name: string; value: string }>.
 */
export function recordToKvRows(
  input: Record<string, string> | Array<{ name: string; value: string }> | undefined,
): Array<{ key: string; value: string }> {
  if (!input) return []
  if (Array.isArray(input)) {
    return input.filter(item => item !== null && typeof item === 'object')
      .map(item => ({ key: item.name, value: item.value }))
  }
  return Object.entries(input).map(([key, value]) => ({ key, value: String(value ?? '') }))
}

export function kvRowsToRecord(rows: Array<{ key: string; value: string }>): Record<string, string> {
  const out: Record<string, string> = {}
  for (const r of rows) {
    if (r.key.trim() !== '') out[r.key] = r.value
  }
  return out
}

/** A signal_workflow payload value as row text: a string as itself, any other JSON value as JSON. */
function payloadValueText(value: unknown): string {
  return typeof value === 'string' ? value : JSON.stringify(value ?? null)
}

export function payloadToKvRows(payload: Record<string, unknown> | undefined): Array<{ key: string; value: string }> {
  return Object.entries(payload ?? {}).map(([key, value]) => ({ key, value: payloadValueText(value) }))
}

/**
 * Rows back to a signal_workflow payload. A row whose text still shows its current value keeps that
 * value with its JSON type (boolean, number, null, object, array); an edited or new row is text.
 */
export function kvRowsToPayload(
  rows: Array<{ key: string; value: string }>,
  current: Record<string, unknown> | null | undefined,
): Record<string, unknown> | undefined {
  const out: Record<string, unknown> = {}
  for (const r of rows) {
    if (r.key.trim() === '') continue
    // A null payload is an absent one.
    const untouched = current != null
      && Object.prototype.hasOwnProperty.call(current, r.key)
      && payloadValueText(current[r.key]) === r.value
    out[r.key] = untouched ? current![r.key] : r.value
  }
  return Object.keys(out).length > 0 ? out : undefined
}

/**
 * Switch a parallel step between static branches and forEach fan-out as one edit, keeping only the
 * active mode's fields: the engine runs `steps` whenever it is non-empty, ignoring forEach.
 */
export function setParallelForEach(step: AnyStep, forEach: boolean): AnyStep {
  const next: AnyStep = { ...step }
  if (forEach) {
    delete next.steps
    next.forEach = step.forEach || '{{vars.items}}'
    next.itemVar = step.itemVar || 'item'
    next.step = step.step ?? ensureIds(makeStep('delegate'))
  } else {
    delete next.forEach
    delete next.itemVar
    delete next.step
    next.steps = step.steps ?? []
  }
  return next
}

/**
 * Place a step dropped onto the container frame at `framePath`: appended to a sequence, loop or
 * static parallel, or made the template of a forEach parallel that has none. `'decline'` when the
 * forEach already has a template (replacing it would discard its subtree); null when the frame is
 * not a drop container.
 */
export function dropStepIntoFrame(
  root: AnyStep,
  framePath: StepPath,
  newStep: AnyStep,
): { root: AnyStep; path: StepPath } | 'decline' | null {
  const container = getStepAtPath(root, framePath)
  if (!container) return null
  if (
    container.type === 'sequence' ||
    container.type === 'loop' ||
    (container.type === 'parallel' && !container.forEach)
  ) {
    const idx = container.steps?.length ?? 0
    return { root: insertStepAtPath(root, framePath, idx, newStep), path: [...framePath, idx] }
  }
  if (container.type === 'parallel' && container.forEach) {
    if (container.step) return 'decline'
    return {
      root: updateStepAtPath(root, framePath, s => ({ ...s, step: newStep })),
      path: [...framePath, PATH_FOREACH_STEP],
    }
  }
  return null
}

export function getStepSummary(step: AnyStep): string {
  switch (step.type) {
    case 'delegate':
    case 'delegate_with_escalation':
      return step.target ? `→ ${step.target}` : 'unassigned'
    case 'wait_for_signal':
      return step.signalName ? `signal: ${step.signalName}` : 'no signal'
    case 'signal_workflow':
      return step.signalName ? `emit: ${step.signalName}` : 'no signal'
    case 'branch':
      return step.on ? truncate(step.on, 32) : 'expression?'
    case 'loop':
      return `max ${step.maxIterations ?? 5}×`
    case 'parallel':
      return step.forEach
        ? `forEach ${truncate(step.forEach, 24)}`
        : `${step.steps?.length ?? 0} branches`
    case 'sequence':
      return `${step.steps?.length ?? 0} steps`
    case 'child_workflow':
    case 'fire_and_forget':
    case 'cross_namespace_start':
      return step.workflowType ? truncate(step.workflowType, 28) : 'workflow?'
    case 'set_variable': {
      const keys = Object.keys(step.vars ?? {})
      if (keys.length === 0) return '0 vars'
      return keys.length === 1 ? keys[0] : `${keys[0]} +${keys.length - 1}`
    }
    case 'set_attribute': {
      const rows = recordToKvRows(step.attributes)
      if (rows.length === 0) return '0 attrs'
      const first = rows[0]
      const head = first.value ? `${first.key}=${truncate(first.value, 16)}` : first.key
      return rows.length === 1 ? head : `${head} +${rows.length - 1}`
    }
    case 'http_request':
      return `${step.method ?? 'GET'} ${truncate(step.url ?? '…', 24)}`
    case 'sleep':
      return step.seconds !== undefined ? formatDuration(step.seconds) : '?s'
    case 'fail':
      return step.message ? truncate(step.message, 28) : 'explicit fail'
    case 'break':
      return 'exit loop'
    case 'continue':
      return 'next iteration'
    case 'noop':
      return 'no-op'
    default:
      return ''
  }
}

function truncate(s: string, max: number): string {
  return s.length > max ? `${s.slice(0, max - 1)}…` : s
}

function formatDuration(seconds: number): string {
  if (seconds >= 3600 && seconds % 3600 === 0) return `${seconds / 3600}h`
  if (seconds >= 60 && seconds % 60 === 0) return `${seconds / 60}m`
  return `${seconds}s`
}

export function updateBranchCase(
  root: AnyStep,
  path: StepPath,
  caseKey: string,
  value: BranchCaseValue,
): AnyStep {
  return updateStepAtPath(root, path, s => ({
    ...s,
    cases: { ...(s.cases ?? {}), [caseKey]: ensureIds(value) },
  }))
}

export function removeBranchCase(root: AnyStep, path: StepPath, caseKey: string): AnyStep {
  return updateStepAtPath(root, path, s => {
    const cases = { ...(s.cases ?? {}) }
    delete cases[caseKey]
    return { ...s, cases }
  })
}

export function renameBranchCase(
  root: AnyStep,
  path: StepPath,
  oldKey: string,
  newKey: string,
): AnyStep {
  return updateStepAtPath(root, path, s => {
    const entries = Object.entries(s.cases ?? {}).map(([k, v]) => (k === oldKey ? [newKey, v] : [k, v]))
    return { ...s, cases: Object.fromEntries(entries) }
  })
}

export function isDescendant(fromPath: StepPath, toPath: StepPath): boolean {
  if (toPath.length < fromPath.length) return false
  return fromPath.every((seg, i) => toPath[i] === seg)
}
