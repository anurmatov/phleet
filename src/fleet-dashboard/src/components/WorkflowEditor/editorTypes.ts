// Workflow Definition Editor — TypeScript AST types & step metadata
// Mirrors src/Fleet.Temporal/Engine/StepDefinition.cs (all 19 UWE step types).

export type StepType =
  | 'sequence'
  | 'parallel'
  | 'loop'
  | 'branch'
  | 'break'
  | 'continue'
  | 'fail'
  | 'delegate'
  | 'delegate_with_escalation'
  | 'wait_for_signal'
  | 'signal_workflow'
  | 'child_workflow'
  | 'fire_and_forget'
  | 'cross_namespace_start'
  | 'set_variable'
  | 'set_attribute'
  | 'http_request'
  | 'sleep'
  | 'noop'

export const STEP_TYPES: StepType[] = [
  'sequence',
  'parallel',
  'loop',
  'branch',
  'break',
  'continue',
  'fail',
  'delegate',
  'delegate_with_escalation',
  'wait_for_signal',
  'signal_workflow',
  'child_workflow',
  'fire_and_forget',
  'cross_namespace_start',
  'set_variable',
  'set_attribute',
  'http_request',
  'sleep',
  'noop',
]

export const STEP_TYPE_SET: ReadonlySet<string> = new Set(STEP_TYPES)

export type StepCategory = 'Control Flow' | 'Agent' | 'Signal' | 'Workflow' | 'Utility'

export type StepIconKind =
  | 'sequence'
  | 'parallel'
  | 'loop'
  | 'branch'
  | 'break'
  | 'continue'
  | 'fail'
  | 'delegate'
  | 'escalate'
  | 'gate'
  | 'signal'
  | 'child'
  | 'fire'
  | 'crossNs'
  | 'variable'
  | 'attribute'
  | 'http'
  | 'sleep'
  | 'noop'

export interface StepMeta {
  type: StepType
  label: string
  shortDesc: string
  category: StepCategory
  color: string
  icon: StepIconKind
}

export const STEP_META: Record<StepType, StepMeta> = {
  delegate: {
    type: 'delegate',
    label: 'Delegate',
    shortDesc: 'Send a task to an agent and await its reply',
    category: 'Agent',
    color: 'var(--info)',
    icon: 'delegate',
  },
  delegate_with_escalation: {
    type: 'delegate_with_escalation',
    label: 'Delegate + Escalate',
    shortDesc: 'Delegate with human escalation on failure',
    category: 'Agent',
    color: 'var(--info)',
    icon: 'escalate',
  },
  wait_for_signal: {
    type: 'wait_for_signal',
    label: 'Wait for Signal',
    shortDesc: 'Pause at a gate until a signal or approval arrives',
    category: 'Signal',
    color: 'var(--warn)',
    icon: 'gate',
  },
  signal_workflow: {
    type: 'signal_workflow',
    label: 'Signal Workflow',
    shortDesc: 'Send a signal to another running workflow by ID',
    category: 'Signal',
    color: 'var(--warn)',
    icon: 'signal',
  },
  sequence: {
    type: 'sequence',
    label: 'Sequence',
    shortDesc: 'Run child steps one after another',
    category: 'Control Flow',
    color: 'var(--purple)',
    icon: 'sequence',
  },
  parallel: {
    type: 'parallel',
    label: 'Parallel',
    shortDesc: 'Run branches concurrently or fan out over forEach items',
    category: 'Control Flow',
    color: 'var(--purple)',
    icon: 'parallel',
  },
  loop: {
    type: 'loop',
    label: 'Loop',
    shortDesc: 'Repeat steps up to maxIterations until break',
    category: 'Control Flow',
    color: 'var(--purple)',
    icon: 'loop',
  },
  branch: {
    type: 'branch',
    label: 'Branch',
    shortDesc: 'Route execution based on a template expression',
    category: 'Control Flow',
    color: 'var(--purple)',
    icon: 'branch',
  },
  break: {
    type: 'break',
    label: 'Break',
    shortDesc: 'Exit the enclosing loop immediately',
    category: 'Control Flow',
    color: 'var(--warn)',
    icon: 'break',
  },
  continue: {
    type: 'continue',
    label: 'Continue',
    shortDesc: 'Skip to the next iteration of the enclosing loop',
    category: 'Control Flow',
    color: 'var(--warn)',
    icon: 'continue',
  },
  fail: {
    type: 'fail',
    label: 'Fail',
    shortDesc: 'Fail the workflow explicitly with an error message',
    category: 'Control Flow',
    color: 'var(--danger)',
    icon: 'fail',
  },
  child_workflow: {
    type: 'child_workflow',
    label: 'Child Workflow',
    shortDesc: 'Start and await a child Temporal workflow',
    category: 'Workflow',
    color: 'var(--accent)',
    icon: 'child',
  },
  fire_and_forget: {
    type: 'fire_and_forget',
    label: 'Fire & Forget',
    shortDesc: 'Start an abandoned workflow without awaiting it',
    category: 'Workflow',
    color: 'var(--accent)',
    icon: 'fire',
  },
  cross_namespace_start: {
    type: 'cross_namespace_start',
    label: 'Cross-NS Start',
    shortDesc: 'Start a workflow in another Temporal namespace',
    category: 'Workflow',
    color: 'var(--accent)',
    icon: 'crossNs',
  },
  set_variable: {
    type: 'set_variable',
    label: 'Set Variable',
    shortDesc: 'Evaluate expressions and store results in vars',
    category: 'Utility',
    color: 'var(--text-2)',
    icon: 'variable',
  },
  set_attribute: {
    type: 'set_attribute',
    label: 'Set Attribute',
    shortDesc: 'Upsert Temporal search attributes (Phase, Repo, …)',
    category: 'Utility',
    color: 'var(--text-2)',
    icon: 'attribute',
  },
  http_request: {
    type: 'http_request',
    label: 'HTTP Request',
    shortDesc: 'Call an HTTP endpoint with template interpolation',
    category: 'Utility',
    color: 'var(--info)',
    icon: 'http',
  },
  sleep: {
    type: 'sleep',
    label: 'Sleep',
    shortDesc: 'Pause durably for a fixed number of seconds',
    category: 'Utility',
    color: 'var(--warn)',
    icon: 'sleep',
  },
  noop: {
    type: 'noop',
    label: 'No-op',
    shortDesc: 'Explicit no-op step that does nothing',
    category: 'Utility',
    color: 'var(--text-3)',
    icon: 'noop',
  },
}

// Step colors by type — CSS theme tokens so every badge stays legible in both dark and light modes.
export const STEP_COLORS: Record<string, string> = Object.fromEntries(
  STEP_TYPES.map(t => [t, STEP_META[t].color]),
)

export const STEP_CATEGORIES: { label: StepCategory; types: StepType[] }[] = [
  { label: 'Agent', types: ['delegate', 'delegate_with_escalation'] },
  { label: 'Signal', types: ['wait_for_signal', 'signal_workflow'] },
  { label: 'Control Flow', types: ['branch', 'loop', 'parallel', 'sequence', 'break', 'continue', 'fail'] },
  { label: 'Workflow', types: ['child_workflow', 'fire_and_forget', 'cross_namespace_start'] },
  { label: 'Utility', types: ['set_variable', 'set_attribute', 'http_request', 'sleep', 'noop'] },
]

export interface DelegatedGuardConfig {
  marker?: string
  require?: Record<string, string>
}

export interface AnyStep {
  /** Internal editor-only stable key, stripped by serializeStep(). */
  _id?: string
  /**
   * Editor-only: a notifyStep loaded without a `type` (the engine's slot is a concrete DelegateStep,
   * so none is needed). The editor fills in `delegate`; serializeStep() leaves it out again.
   */
  _implicitType?: boolean
  type: StepType
  name?: string
  outputVar?: string
  ignoreFailure?: boolean
  // sequence / parallel / loop
  steps?: AnyStep[]
  // parallel forEach
  forEach?: string
  itemVar?: string
  step?: AnyStep
  // loop
  maxIterations?: number
  // branch
  on?: string
  cases?: Record<string, BranchCaseValue>
  default?: BranchCaseValue
  // fail
  message?: string
  // delegate / delegate_with_escalation
  target?: string
  instruction?: string
  timeoutMinutes?: number
  retryOnIncomplete?: boolean
  maxIncompleteRetries?: number
  noRedelivery?: boolean
  repo?: string
  statusVar?: string
  // wait_for_signal
  signalName?: string
  reminderIntervalMinutes?: number
  maxReminders?: number
  phase?: string
  autoCompleteOnTimeout?: boolean
  notifyStep?: AnyStep
  bindTo?: string
  bindField?: string
  visitVar?: string
  delegatedGuard?: DelegatedGuardConfig
  // signal_workflow
  workflowId?: string
  payload?: Record<string, unknown>
  // child_workflow / fire_and_forget / cross_namespace_start
  workflowType?: string
  args?: Record<string, unknown>
  namespace?: string
  taskQueue?: string
  executionTimeoutMinutes?: number
  // set_variable
  vars?: Record<string, string>
  // set_attribute (backend Dictionary<string, string>; legacy drafts may contain array form)
  attributes?: Record<string, string> | Array<{ name: string; value: string }>
  required?: boolean
  // http_request (backend Dictionary<string, string>; legacy drafts may contain array form)
  url?: string
  method?: string
  headers?: Record<string, string> | Array<{ name: string; value: string }>
  body?: unknown
  timeoutSeconds?: number
  expectedStatusCodes?: number[]
  // sleep
  seconds?: number
  // Preserve any forward-compatible fields without dropping them on round-trip
  [extra: string]: unknown
}

export type BranchCaseValue = AnyStep

/**
 * Sentinel path segments for non-indexed child slots.
 * Never collide with user branch case keys and format cleanly as `.default`, `.step`, `.notifyStep`.
 */
export const PATH_DEFAULT = '__wfe_default__'
export const PATH_FOREACH_STEP = '__wfe_foreach_step__'
export const PATH_NOTIFY_STEP = '__wfe_notify_step__'

export type StepPath = (number | string)[]

export type FlowDirection = 'LR' | 'TB'

export type ViewMode = 'visual' | 'json' | 'split'

export interface ValidationError {
  pathStr: string
  path?: StepPath
  message: string
  blocking: boolean
  /** The JSON cannot be drawn as a step tree (unparseable, wrong field type, not a step): never applied to the canvas. */
  structural?: boolean
}

export interface WorkflowMeta {
  name: string
  namespace: string
  taskQueue: string
  description: string
  version: number
  versions: Array<{
    version: number
    definition: string
    reason?: string
    createdAt?: string
  }>
}
