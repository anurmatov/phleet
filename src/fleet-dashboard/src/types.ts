// Shared type definitions for the Fleet Dashboard

export interface QueuedMessageInfo {
  preview: string
  source: string
  queuedAt: string
  priority?: boolean
}

export interface BackgroundTaskSummary {
  taskId: string
  taskType: string
  description: string
  elapsedSeconds: number
  summary: string | null
}

export interface JournalHeartbeat {
  enabled: boolean
  spoolDepth: number
  oldestAgeSeconds: number | null
  dropped: number
  dead: number
  authFailed: number
  bindingFailed?: number
}

/** One row of `GET /api/agents` and one agent message on `/ws` (the orchestrator's `AgentState`). */
export interface AgentState {
  agentName: string
  /** Not sent by the orchestrator today; readers fall back to `agentName`. */
  displayName?: string | null
  /** Not sent by the orchestrator today. */
  shortName?: string | null
  model: string | null
  role: string | null
  currentTask: string | null
  currentTaskId: string | null
  reportedStatus: string
  effectiveStatus: string
  lastSeen: string
  version: string | null
  queuedCount: number
  priorityQueuedCount?: number
  queuedMessages: QueuedMessageInfo[] | null
  backgroundTasks: BackgroundTaskSummary[] | null
  containerName: string | null
  containerStartedAt: string | null
  hostPort: number | null
  journal: JournalHeartbeat | null
  /** #817: the named credential profile the running agent reports; absent or null for the default login. */
  credentialProfile?: string | null
  /** #878: the version of the agent's picture; absent or null for none. */
  avatarVersion?: string | null
}

/**
 * One card of `GET /api/activity` and of a `/ws/activity` frame (the orchestrator's `ActivityCard`):
 * an agent turn or a workflow run.
 */
export interface ActivityItem {
  id: number
  kind: 'turn' | 'run'
  origin: 'workflow' | 'relay' | 'telegram' | 'chat' | 'consultation' | 'check_in'
  agent: string | null
  sender: string | null
  /** Null for a turn whose text is not kept, such as a first-party chat turn. */
  title: string | null
  status: 'running' | 'waiting' | 'done' | 'failed' | 'canceled' | 'unknown' | 'idle'
  /** The last tool or phase, never what an agent wrote. */
  lastStep: string | null
  stepCount: number
  /** Grows with every change of the card. */
  rev: number
  namespace: string | null
  workflowId: string | null
  runId: string | null
  startedAt: string
  updatedAt: string
  endedAt: string | null
}

export interface ActivityStep {
  seq: number
  kind: 'request' | 'tool' | 'message' | 'notice' | 'phase' | 'result'
  text: string
  truncated: boolean
  at: string
}

/**
 * One step of `GET /api/activity/stream` and of a `/ws/activity` frame (the orchestrator's
 * `ActivityStreamEntry`), with what it needs of its card. Unique by `itemId` and `seq`.
 */
export interface ActivityStreamEntry extends Pick<ActivityItem, 'agent' | 'origin' | 'status' | 'title' | 'namespace' | 'workflowId' | 'runId'> {
  itemId: number
  seq: number
  kind: 'tool' | 'result' | 'phase'
  text: string
  truncated: boolean
  /** Always in UTC as `…+00:00`, to the microsecond: two of them compare as text. */
  at: string
  itemKind: ActivityItem['kind']
}

export interface TaskRecord {
  agentName: string
  taskText: string
  startedAt: string
  completedAt: string
  durationSeconds: number
}

export interface WorkflowSummary {
  workflowId: string
  runId: string
  workflowType: string
  namespace: string
  taskQueue: string | null
  status: string
  startTime: string
  closeTime: string | null
  issueNumber: number | null
  prNumber: number | null
  repo: string | null
  docPrs: string | null
  phase: string | null
  gateRef: string | null
  /** The run that started this one as a child workflow. Absent from an older orchestrator. */
  parentWorkflowId?: string | null
  parentRunId?: string | null
  /** The run that waits for this one: a driver that started it without being its Temporal parent. */
  waiterWorkflowId?: string | null
  /** True when the run is in autonomous mode (started with Autonomous=true or switched via go-autonomous). */
  autonomous?: boolean
  /** When a run started with a start delay fires (scheduledRuns.ts). Null or absent for any other run. */
  executionTime?: string | null
  title?: string | null
}

export interface WorkflowEvent {
  eventId: number
  eventType: string
  timestamp: string
  activityType: string | null
  agent: string | null
  inputSummary: string | null
  outputSummary: string | null
  failureMessage: string | null
  signalName: string | null
  /**
   * On an activity's terminal event: the eventId of the ActivityScheduled it closes. Not sent by
   * the current orchestrator; when present it is the exact link the execution graph uses.
   */
  scheduledEventId?: number | null
  startDelaySeconds?: number | null
}

export interface SignalButton {
  label: string
  payload: string
  requiresComment: boolean
}

export interface SignalDef {
  name: string
  label: string
  buttons: SignalButton[]
  validPhases: string[] | null
  /** False for optional control signals (e.g. go-autonomous) that do not mean waiting for a human. */
  isHumanGate?: boolean
}

export interface SignalModalState {
  wf: WorkflowSummary
  signalName: string
  button: SignalButton
  comment: string
}

export interface Alert {
  id: string
  type: 'agent-dead' | 'agent-stale' | 'task-stuck' | 'workflow-failed' | 'info'
  message: string
  timestamp: string
  dismissed: boolean
  showToast: boolean
  workflowId?: string
  workflowNamespace?: string
  agentName?: string
}

/** One header an HTTP MCP endpoint is sent with, and the Env Ref whose value it carries (#593). Names only. */
export interface McpHeaderEnvRef {
  headerName: string
  envRefName: string
}

export interface McpEndpointEntry {
  mcpName: string
  url: string
  transportType: string
  /**
   * #593. Absent from an older orchestrator, and then never sent: an omitted list keeps the stored
   * mappings. `[]` clears them.
   */
  headerEnvRefs?: McpHeaderEnvRef[]
}

export interface CreateForm {
  name: string
  displayName: string
  role: string
  model: string
  containerName: string
  memoryLimitMb: string
  isEnabled: boolean
  image: string
  permissionMode: string
  maxTurns: string
  workDir: string
  proactiveIntervalMinutes: string
  groupListenMode: string
  groupDebounceSeconds: string
  warmupTimeoutSeconds: string
  shortName: string
  effort: string
  jsonSchema: string
  agentsJson: string
  autoMemoryEnabled: boolean
  showStats: boolean
  prefixMessages: boolean
  formattingMode: number
  suppressToolMessages: boolean
  telegramSendOnly: boolean
  provider: string
  codexSandboxMode: string
  /** True for a local-model agent, even before a URL is entered. Claude and Codex only. */
  localMode: boolean
  /** Local server origin, or '' for none. Sent only in local mode. */
  localBaseUrl: string
  /** Codex local server software; the `<server>/` prefix of a Codex local model. */
  localServer: CodexLocalServer
  /** Context window in tokens, or '' for not set. Sent only in local mode. */
  contextWindow: string
  tools: string
  projects: string
  networks: string
  envRefs: string
  mcpEndpoints: McpEndpointEntry[]
  telegramUsers: string
  telegramGroups: string
  instructions: { name: string; loadOrder: number }[]
}

/**
 * `GET /api/agents/{name}/config`. The route sends the agent's `name`; it sends no display name
 * and no role, and `PUT` accepts neither (the role is in the agent list, `AgentState.role`).
 */
export interface AgentConfig {
  name: string
  model: string
  memoryLimitMb: number
  isEnabled: boolean
  image: string
  permissionMode: string
  maxTurns: number
  workDir: string
  proactiveIntervalMinutes: number
  groupListenMode: string
  groupDebounceSeconds: number
  warmupTimeoutSeconds: number
  shortName: string
  showStats: boolean
  prefixMessages: boolean
  formattingMode: number
  suppressToolMessages: boolean
  effort: string
  jsonSchema: string
  agentsJson: string
  autoMemoryEnabled: boolean
  journalEnabled: boolean
  journalCrossChatEnabled: boolean
  /** Absent from an orchestrator older than #530. */
  chatEnabled?: boolean
  hostPort: number | null
  telegramSendOnly: boolean
  provider: string
  codexSandboxMode: string | null
  outputStyle: string | null
  /** #817: the named credential profile the agent runs on, or null for the provider's default login. */
  credentialProfile?: string | null
  /** Origin of the local inference server for Claude or Codex, or null for cloud. */
  localBaseUrl?: string | null
  /** Older name of `localBaseUrl`; an older orchestrator returns only this. Read, never sent. */
  anthropicBaseUrl?: string | null
  /** The local server's context size in tokens, or null. Used only in local mode (#367, #382). */
  contextWindow?: number | null
  /** The one per-agent harness override (#460), verbatim, or null. Claude and Codex only. */
  harnessExtra?: string | null
  tools: { toolName: string; isEnabled: boolean }[]
  projects: string[]
  mcpEndpoints: McpEndpointEntry[]
  networks: string[]
  envRefs: string[]
  telegramUsers: number[]
  telegramGroups: number[]
  canReceiveChatRequests: boolean
  requestReceivedMessage: string | null
  mountDockerSock: boolean
  manageAllSchedules?: boolean
  /** #808: routed GitHub tokens may include workflows: write. Operator only to turn on. */
  allowWorkflowWrite?: boolean
  /** #986: the agent's chat history tools, or its delete tool, reach every chat. Operator only to turn on. */
  allowCrossChatSearch?: boolean
  allowCrossChatDelete?: boolean
  instructions: { name: string; loadOrder: number }[]
}

export interface ConfigEdits {
  model: string
  memoryLimitMb: string
  isEnabled: boolean
  image: string
  permissionMode: string
  maxTurns: string
  workDir: string
  proactiveIntervalMinutes: string
  groupListenMode: string
  groupDebounceSeconds: string
  warmupTimeoutSeconds: string
  shortName: string
  showStats: boolean
  prefixMessages: boolean
  formattingMode: number
  suppressToolMessages: boolean
  effort: string
  jsonSchema: string
  agentsJson: string
  autoMemoryEnabled: boolean
  journalEnabled: boolean
  journalCrossChatEnabled: boolean
  chatEnabled: boolean
  hostPort: string
  telegramSendOnly: boolean
  provider?: string
  codexSandboxMode: string
  tools: string
  /** Assigned project names in stored order, edited only through the project table. */
  projects: string[]
  networks: string
  envRefs: string
  mcpEndpoints: McpEndpointEntry[]
  telegramUsers: string
  telegramGroups: string
  canReceiveChatRequests: boolean
  requestReceivedMessage: string
  mountDockerSock: boolean
  manageAllSchedules?: boolean
  /** #808: routed GitHub tokens may include workflows: write. Operator only to turn on. */
  allowWorkflowWrite?: boolean
  /** #986: the agent's chat history tools, or its delete tool, reach every chat. Operator only to turn on. */
  allowCrossChatSearch?: boolean
  allowCrossChatDelete?: boolean
  /** Name of an output_styles row, or '' for none — the sentinel the API clears on. */
  outputStyle: string
  /** #817: a named credential profile, or '' for the default login — the sentinel the API clears on. */
  credentialProfile: string
  /** True while editing local-server mode, even before a URL is entered. */
  localMode: boolean
  /** Local server origin, or '' — the sentinel the API clears on. */
  localBaseUrl: string
  /** Codex local server software; the `<server>/` prefix of a Codex local model. */
  localServer: CodexLocalServer
  /** Context window in tokens, or '' for not set (sent as 0, which the API clears on). */
  contextWindow: string
  /** Extra harness settings (#460), '' for none. Sent only when it differs from the loaded value. */
  harnessExtra: string
  instructions: { name: string; loadOrder: number }[]
}

/** GET /api/agents/{name}/effective-harness (#460): the computed plan and the running agent's report. */
export interface EffectiveHarness {
  agent: string
  provider: 'claude' | 'codex' | 'gemini'
  mode: 'cloud' | 'local'
  /** `model`: the id a Codex family alias resolves to, or null when the stored model is sent as is. */
  codex: { configToml: string; threadConfig: Record<string, string | number | boolean>; model?: string | null } | null
  claude: { args: string[]; env: { name: string; value: string }[] } | null
  gemini?: { args: string[]; env: { name: string; value: string }[] } | null
  extra: { state: 'none' | 'applied' | 'ignored'; reason: string | null; replaced: string[]; notes?: string[] }
  planSha256: string
  computedPlanSha256: string
  startedPlanSha256: string | null
  pendingReprovision: boolean
}

/** The two local servers codex routes on (`ollama/<tag>`, `lmstudio/<tag>`). */
export type CodexLocalServer = 'ollama' | 'lmstudio'

export type LocalHarness = 'claude' | 'codex'

/** A suggestion chip in local mode: a public registry tag, never a URL or context size. */
export interface LocalModelSuggestion {
  label: string
  tag: string
  harnesses: LocalHarness[]
  /** Effort the chip also sets on Codex, with the note shown while it is in effect. */
  codexEffort?: { value: string; note: string }
  contextHint?: string
}

export interface AgentTemplateSummary {
  name: string
  displayName: string
  description: string
  defaultModel: string
  toolCount: number
  mcpCount: number
}

export interface OutputStyleSummary {
  name: string
  description: string | null
}

/** A style row with its full body and the agents assigned to it — what GET /api/output-styles returns. */
export interface OutputStyleDetail extends OutputStyleSummary {
  body: string
  agents: string[]
}

export interface InstructionSummary {
  name: string
  currentVersion: number
  isActive: boolean
  totalVersions: number
  agents: string[]
  /** UTF-8 bytes of the current version. Absent on an older orchestrator. */
  currentBytes?: number | null
}

export interface InstructionVersion {
  versionNumber: number
  content: string
  createdAt: string
  createdBy: string
  reason: string
}

export interface InstructionDetail {
  name: string
  currentVersion: number
  versions: InstructionVersion[]
}

export type WsStatus = 'connecting' | 'connected' | 'disconnected'
export type RestartState = 'idle' | 'confirming' | 'restarting' | 'success' | 'error'
export type ReprovisionState = 'idle' | 'confirming' | 'provisioning' | 'success' | 'error'
export type StopStartState = 'idle' | 'confirming' | 'pending' | 'success' | 'error'
export type WfActionState = 'idle' | 'confirming-cancel' | 'confirming-restart' | 'confirming-terminate' | 'pending' | 'success' | 'error'
export type CancelState = 'idle' | 'confirming' | 'cancelling' | 'success' | 'error'
/** `unverified`: the local model server check did not pass (#755), and the save waits for Save anyway. */
export type ConfigSaveState = 'idle' | 'saving' | 'success' | 'error' | 'unverified'
/** A page of the dashboard. Derived from the list in activeViews.ts, which is its one definition. */
export type { ActiveView } from './activeViews.ts'

// ── Memory types ──────────────────────────────────────────────────────────────

export interface MemoryListItem {
  id: string
  title: string
  project: string
  type: string
  tags: string[]
  updated_at: string
}

export interface MemoryDoc {
  id: string
  title: string
  type: string
  agent: string
  project: string
  tags: string[]
  source: string
  created_at: string
  updated_at: string
  content: string
  /** #346 — absent on an older fleet-memory. */
  size_guidance?: MemoryEmbeddingSize
}

/** #346 — `GET /internal/memory/{id}` size guidance; `limit_bytes` is null when the guidance is off. */
export interface MemoryEmbeddingSize {
  unit: 'utf8Bytes'
  bytes: number
  limit_bytes: number | null
  limit_key: string
}

/** #346 — the `size` report on a memory PUT (snake_case, like the rest of the fleet-memory API). */
export interface MemorySizeReport {
  kind: 'memory'
  unit: 'utf8Bytes'
  previous_bytes: number | null
  bytes: number
  limit_bytes: number | null
  limit_key: string
  status: 'under' | 'crossed' | 'stillOver' | 'disabled'
  warning: string | null
}

/** #346 — the `size` report on an instruction or project-context write. */
export interface PromptSizeReport {
  kind: 'instruction' | 'projectContext'
  unit: 'utf8Bytes'
  previousBytes: number | null
  bytes: number
  limitBytes: number | null
  limitKey: string
  status: 'under' | 'crossed' | 'stillOver' | 'disabled'
  warning: string | null
}

/** #346 — `GET /api/prompt-size-policy`; `limitBytes` is null when that check is disabled. */
export interface PromptSizeLimits {
  unit: 'utf8Bytes'
  instruction: { limitBytes: number | null; limitKey: string }
  projectContext: { limitBytes: number | null; limitKey: string }
}

/**
 * One hit of `GET /api/memory/search`. `match`, `highlights` and `score` are absent on an older
 * fleet-memory; memorySearch.ts is where they are read.
 */
export type { MemorySearchHit as MemorySearchResult } from './memorySearch.ts'

export interface AgentReadStatsDto {
  count: number
  lastReadAt: string
}

export interface MemoryReadStatsDto {
  memoryId: string
  total: number
  byAgent: Record<string, AgentReadStatsDto>
  lastReadAt: string
}

export interface MemoryStatsResponse {
  since: string
  entries: MemoryReadStatsDto[]
}

// The fields marked optional are absent from an orchestrator older than #681.
export interface ScheduleSummary {
  scheduleId: string
  namespace: string
  workflowType: string | null
  cronExpression: string | null
  cronExpressions?: string[]
  intervals?: string[]
  timeZone?: string
  paused: boolean
  memo: string | null
  owner?: string | null
  nextRunTime?: string | null
  lastRunTime?: string | null
}

export interface ScheduleRecentAction {
  scheduledAt: string
  startedAt: string
  workflowId: string | null
}

export interface ScheduleDetail extends ScheduleSummary {
  nextRunTime: string | null
  lastRunTime: string | null
  lastRunWorkflowId: string | null
  input: unknown
  inputError?: string | null
  taskQueue?: string | null
  recurring?: boolean
  limitedActions?: boolean
  remainingActions?: number | null
  overlapPolicy?: string | null
  numActions?: number
  createdAt?: string | null
  lastUpdatedAt?: string | null
  nextRunTimes?: string[]
  recentActions?: ScheduleRecentAction[]
}
export type ReprovisionAllState = 'idle' | 'confirming' | 'running' | 'success' | 'error'

export interface WorkflowDefinitionSummary {
  name: string
  namespace: string
  taskQueue: string
  version: number
  isActive: boolean
  description?: string
  updatedAt: string
}

export interface WorkflowDefinitionVersion {
  version: number
  definition: string
  reason?: string
  createdAt: string
  createdBy?: string
}

export interface WorkflowDefinitionDetail extends WorkflowDefinitionSummary {
  definition: string
  /** When and by whom the definition was first created: what its first version is dated by. */
  createdAt?: string
  createdBy?: string | null
  /**
   * The replaced versions, newest first. A row holds the step tree its version had, stamped with
   * the time, author and reason of the write that replaced it (see `definitionVersions`).
   */
  versions: WorkflowDefinitionVersion[]
}


export interface ProjectContextSummary {
  name: string
  currentVersion: number
  isActive: boolean
  totalVersions: number
  agents: string[]
  /** UTF-8 bytes of the canonical context (the current version). Absent on an older orchestrator. */
  currentBytes?: number | null
}

export interface ProjectContextVersion {
  versionNumber: number
  content: string
  createdAt: string
  createdBy: string
  reason: string
}

export interface ProjectContextDetail {
  name: string
  currentVersion: number
  versions: ProjectContextVersion[]
}

export interface WorkflowTypeInfo {
  name: string
  description: string
  namespace: string
  taskQueue: string
  inputSchema: string | null
}
