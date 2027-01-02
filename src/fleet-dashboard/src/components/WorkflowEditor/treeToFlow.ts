import type { Edge, Node } from '@xyflow/react'
import {
  PATH_DEFAULT,
  PATH_FOREACH_STEP,
  PATH_NOTIFY_STEP,
  STEP_META,
  type AnyStep,
  type FlowDirection,
  type StepPath,
  type ValidationError,
} from './editorTypes.ts'
import { previewRunStep, type RunInput } from './runInspection.ts'
import type { ExecutionOverlayResult, NodeExecutionInfo } from './executionOverlay.ts'
import {
  ancestorIdsForPath,
  countSteps,
  formatStepPath,
  getStepSummary,
  isCollapsibleStep,
  pathsEqual,
} from './treeUtils.ts'

// ─── Layout dimensions & spacing ─────────────────────────────────────────────

const STEP_W = 252
const STEP_H = 102
const COMPACT_W = 196
const COMPACT_H = 102
const TERMINAL_W = 108
const TERMINAL_H = 42
const JOIN_SIZE = 16
const PLACEHOLDER_W = 176
const PLACEHOLDER_H = 48

const MAIN_GAP_LR = 76
const MAIN_GAP_TB = 64
const BRANCH_GAP_LR = 222
const BRANCH_GAP_TB = 110
const CROSS_GAP = 26
const NOTIFY_OFFSET = 84

const FRAME_HEADER_H = 34
const FRAME_PAD_X = 24
const FRAME_PAD_TOP = 16
const FRAME_PAD_BOTTOM = 22
const LOOP_BACK_PAD = 36

const COMPACT_TYPES = new Set(['break', 'continue', 'noop', 'sleep', 'fail'])
const TERMINAL_FLOW_TYPES = new Set(['break', 'continue', 'fail'])

// ─── Typed Flow Node & Edge data payloads ────────────────────────────────────

export type InsertTarget =
  | { kind: 'array'; parentPath: StepPath; index: number }
  | { kind: 'before'; path: StepPath }
  | { kind: 'forEachStep'; parallelPath: StepPath }
  | { kind: 'notifyStep'; waitPath: StepPath }

export interface StepFlowNodeData extends Record<string, unknown> {
  kind: 'step'
  ports?: string[]
  step: AnyStep
  path: StepPath
  direction: FlowDirection
  selected: boolean
  previewSummary?: string
  collapsible: boolean
  collapsed: boolean
  childCount: number
  errors: ValidationError[]
  hasBlockingError: boolean
  searchMatch: boolean
  searchDimmed: boolean
  readonly: boolean
  canMoveUp: boolean
  canMoveDown: boolean
  canDelete: boolean
  execution?: NodeExecutionInfo
}

export interface GroupFrameNodeData extends Record<string, unknown> {
  kind: 'group'
  step: AnyStep
  path: StepPath
  direction: FlowDirection
  selected: boolean
  previewSummary?: string
  childCount: number
  errors: ValidationError[]
  hasBlockingError: boolean
  searchMatch: boolean
  readonly: boolean
  canDelete: boolean
  execution?: NodeExecutionInfo
  frameWidth: number
  frameHeight: number
}

export interface TerminalNodeData extends Record<string, unknown> {
  kind: 'terminal'
  terminalKind: 'start' | 'done'
  inspectable?: boolean
  selected?: boolean
  label: string
  direction: FlowDirection
  execution?: NodeExecutionInfo
}

export interface JoinNodeData extends Record<string, unknown> {
  kind: 'join'
  direction: FlowDirection
  variant: 'merge' | 'split' | 'loop'
}

export interface PlaceholderNodeData extends Record<string, unknown> {
  kind: 'placeholder'
  label: string
  direction: FlowDirection
  insertTarget?: InsertTarget
}

export type WorkflowNodeData =
  | StepFlowNodeData
  | GroupFrameNodeData
  | TerminalNodeData
  | JoinNodeData
  | PlaceholderNodeData

export interface WorkflowEdgeData extends Record<string, unknown> {
  label?: string
  tone?: 'default' | 'success' | 'danger' | 'warn' | 'muted' | 'loop'
  dashed?: boolean
  insertTarget?: InsertTarget
  readonly: boolean
  direction: FlowDirection
  executionActive?: boolean
  /** For loop-back edges: exact clearance from the junction dot to the outer loop margin. */
  loopArcOffset?: number
  /** For branch fan-out edges: place the label pill along the target lane segment to avoid trunk overlap. */
  labelNearTarget?: boolean
  laneInset?: number
}

export type WorkflowFlowNode = Node<WorkflowNodeData>
export type WorkflowFlowEdge = Edge<WorkflowEdgeData>

export interface TreeToFlowOptions {
  direction: FlowDirection
  selectedPath: StepPath
  collapsedIds: ReadonlySet<string>
  errors?: ValidationError[]
  searchQuery?: string
  readonly?: boolean
  execution?: ExecutionOverlayResult | null
  inspectStart?: boolean
  startSelected?: boolean
  runInputs?: RunInput | null
}

export interface TreeToFlowResult {
  nodes: WorkflowFlowNode[]
  edges: WorkflowFlowEdge[]
  /** Set of AST node IDs matching `searchQuery` (empty when query is blank). */
  matchedIds: string[]
}

// ─── Smart initial collapse helper ───────────────────────────────────────────

/**
 * For small/medium workflows (<= 40 steps), expand everything.
 * For large workflows (e.g. 137-step UwePrImplementationWorkflow), auto-collapse
 * deep nested containers (depth >= 3) while keeping every ancestor of the live
 * execution focus node expanded so active runs are immediately visible.
 */
export function computeInitialCollapsed(
  root: AnyStep,
  execution?: ExecutionOverlayResult | null,
): Set<string> {
  const collapsed = new Set<string>()
  const total = countSteps(root)
  if (total <= 40) return collapsed

  const keepOpen = new Set<string>()
  if (execution?.focusPath) {
    for (const id of ancestorIdsForPath(root, execution.focusPath)) {
      keepOpen.add(id)
    }
  }

  function visit(step: AnyStep, depth: number) {
    const id = step._id
    if (
      id &&
      depth >= 3 &&
      isCollapsibleStep(step) &&
      step.type !== 'wait_for_signal' &&
      !keepOpen.has(id)
    ) {
      collapsed.add(id)
      return
    }
    if (Array.isArray(step.steps)) {
      step.steps.forEach(c => visit(c, depth + 1))
    }
    if (step.cases) {
      for (const v of Object.values(step.cases)) {
        if (v && typeof v === 'object') visit(v, depth + 1)
      }
    }
    if (step.default && typeof step.default === 'object') visit(step.default, depth + 1)
    if (step.step && typeof step.step === 'object') visit(step.step, depth + 1)
  }

  visit(root, 0)
  return collapsed
}

/** Collect every collapsible node ID in the tree (excluding root sequence) for "Collapse all". */
export function collectCollapsibleIds(root: AnyStep): Set<string> {
  const ids = new Set<string>()
  function visit(step: AnyStep, depth: number) {
    if (depth > 0 && step._id && isCollapsibleStep(step)) {
      ids.add(step._id)
    }
    if (Array.isArray(step.steps)) step.steps.forEach(c => visit(c, depth + 1))
    if (step.cases) {
      for (const v of Object.values(step.cases)) {
        if (v && typeof v === 'object') visit(v, depth + 1)
      }
    }
    if (step.default && typeof step.default === 'object') visit(step.default, depth + 1)
    if (step.step && typeof step.step === 'object') visit(step.step, depth + 1)
  }
  visit(root, 0)
  return ids
}

// ─── Internal box-model layout ───────────────────────────────────────────────

interface ExitPort {
  nodeId: string
  sourceHandle?: string
  label?: string
  tone?: WorkflowEdgeData['tone']
  dashed?: boolean
}

interface LayoutBox {
  width: number
  height: number
  /** Distance from the box's cross-start (top in LR, left in TB) to its main flow spine. */
  anchorCross: number
  entryId: string
  exits: ExitPort[]
  nodes: WorkflowFlowNode[]
  edges: WorkflowFlowEdge[]
}

function classifyBranchTone(caseKey: string, targetStep: AnyStep): WorkflowEdgeData['tone'] {
  const k = caseKey.toLowerCase()
  if (targetStep.type === 'fail') return 'danger'
  if (/(reject|cancel|fail|error|denied|abort|timeout)/.test(k)) return 'danger'
  if (/(approve|pass|success|ok|merged|true|done|yes|complete)/.test(k)) return 'success'
  if (/(change|retry|revise|escalat|warn|pending|wait|loop)/.test(k)) return 'warn'
  return 'default'
}

function matchesSearch(step: AnyStep, q: string): boolean {
  if (!q) return false
  const needle = q.toLowerCase()
  const meta = STEP_META[step.type]
  const haystack = [
    step.type,
    meta?.label,
    step.name,
    step.target,
    step.signalName,
    step.workflowType,
    step.phase,
    step.on,
    step.outputVar,
    step.message,
    step.url,
    getStepSummary(step),
  ]
    .filter(Boolean)
    .join(' ')
    .toLowerCase()
  return haystack.includes(needle)
}

function shiftNodes(nodes: WorkflowFlowNode[], dx: number, dy: number): void {
  if (dx === 0 && dy === 0) return
  for (const n of nodes) {
    n.position = { x: n.position.x + dx, y: n.position.y + dy }
  }
}

/**
 * A no-op case with nothing of its own (#812): only its type, the editor's internal fields and
 * defaults. A named or failure-ignoring no-op keeps its own lane.
 */
export function isPlainNoop(step: AnyStep | undefined): boolean {
  return step?.type === 'noop' && Object.entries(step).every(([key, value]) =>
    key === 'type' || key.startsWith('_') || value === undefined || (key === 'ignoreFailure' && value === false))
}

export function treeToFlow(root: AnyStep, opts: TreeToFlowOptions): TreeToFlowResult {
  const {
    direction,
    selectedPath,
    collapsedIds,
    errors = [],
    searchQuery = '',
    readonly = false,
    execution = null,
    inspectStart = false,
    startSelected = false,
    runInputs = null,
  } = opts
  // #812: a lane standing for several plain no-op cases shows the run state of whichever case ran.
  const groupedExecution = new Map<string, NodeExecutionInfo>()
  const executionOf = (id: string) => groupedExecution.get(id) ?? execution?.byNodeId.get(id)

  const isLR = direction === 'LR'
  const mainGap = isLR ? MAIN_GAP_LR : MAIN_GAP_TB
  const branchGap = isLR ? BRANCH_GAP_LR : BRANCH_GAP_TB
  const trimmedSearch = searchQuery.trim()
  const matchedIds: string[] = []
  let auxCounter = 0
  const nextAuxId = (prefix: string) => `__${prefix}_${++auxCounter}__`

  const errorsByPath = new Map<string, ValidationError[]>()
  for (const err of errors) {
    const list = errorsByPath.get(err.pathStr) ?? []
    list.push(err)
    errorsByPath.set(err.pathStr, list)
  }

  function stepDimensions(step: AnyStep): { w: number; h: number } {
    if (COMPACT_TYPES.has(step.type)) return { w: COMPACT_W, h: COMPACT_H }
    return { w: STEP_W, h: STEP_H }
  }

  function makeEdge(params: {
    id: string
    source: string
    target: string
    sourceHandle?: string
    targetHandle?: string
    label?: string
    tone?: WorkflowEdgeData['tone']
    dashed?: boolean
    insertTarget?: InsertTarget
    loopArcOffset?: number
    labelNearTarget?: boolean
    laneInset?: number
  }): WorkflowFlowEdge {
    const srcExec = executionOf(params.source)?.status
    const tgtExec = executionOf(params.target)?.status
    const executionActive =
      (srcExec === 'completed' || srcExec === 'running') &&
      (tgtExec === 'completed' || tgtExec === 'running' || tgtExec === 'waiting')

    return {
      id: params.id,
      source: params.source,
      target: params.target,
      sourceHandle: params.sourceHandle ?? (isLR ? 'right' : 'bottom'),
      targetHandle: params.targetHandle ?? (isLR ? 'left' : 'top'),
      type: 'insertable',
      animated: tgtExec === 'running' || tgtExec === 'waiting',
      data: {
        label: params.label,
        tone: params.tone ?? 'default',
        dashed: params.dashed ?? false,
        insertTarget: readonly ? undefined : params.insertTarget,
        readonly,
        direction,
        executionActive,
        loopArcOffset: params.loopArcOffset,
        labelNearTarget: params.labelNearTarget,
        laneInset: params.laneInset,
      },
    }
  }

  function makeStepCardNode(
    step: AnyStep,
    path: StepPath,
    siblingIndex: number | null,
    siblingCount: number,
  ): WorkflowFlowNode {
    const id = step._id ?? nextAuxId('step')
    const pathStr = formatStepPath(path)
    const nodeErrors = errorsByPath.get(pathStr) ?? []
    const isMatch = matchesSearch(step, trimmedSearch)
    if (isMatch) matchedIds.push(id)

    const { w, h } = stepDimensions(step)
    const collapsible = path.length > 0 && isCollapsibleStep(step)
    const collapsed = collapsedIds.has(id)

    return {
      id,
      type: 'stepNode',
      position: { x: 0, y: 0 },
      draggable: false,
      zIndex: 100,
      style: { width: w, height: h },
      data: {
        kind: 'step',
        step,
        path,
        direction,
        selected: !startSelected && pathsEqual(path, selectedPath),
        previewSummary: readonly && runInputs && (executionOf(id)?.status ?? 'pending') === 'pending'
          ? getStepSummary(previewRunStep(step, runInputs)) : undefined,
        collapsible,
        collapsed,
        childCount: Math.max(0, countSteps(step) - 1),
        errors: nodeErrors,
        hasBlockingError: nodeErrors.some(e => e.blocking),
        searchMatch: isMatch,
        searchDimmed: Boolean(trimmedSearch) && !isMatch,
        readonly,
        canMoveUp: !readonly && siblingIndex !== null && siblingIndex > 0,
        canMoveDown: !readonly && siblingIndex !== null && siblingIndex < siblingCount - 1,
        canDelete: !readonly && path.length > 0,
        execution: executionOf(id),
      },
    }
  }

  function makeJoinNode(id: string, variant: JoinNodeData['variant']): WorkflowFlowNode {
    return {
      id,
      type: 'joinNode',
      position: { x: 0, y: 0 },
      draggable: false,
      selectable: false,
      zIndex: 80,
      style: { width: JOIN_SIZE, height: JOIN_SIZE },
      data: { kind: 'join', direction, variant },
    }
  }

  function makePlaceholderNode(id: string, label: string, insertTarget: InsertTarget): WorkflowFlowNode {
    return {
      id,
      type: 'placeholderNode',
      position: { x: 0, y: 0 },
      draggable: false,
      selectable: false,
      zIndex: 90,
      style: { width: PLACEHOLDER_W, height: PLACEHOLDER_H },
      data: { kind: 'placeholder', label: readonly ? 'Empty' : label, direction, insertTarget: readonly ? undefined : insertTarget },
    }
  }

  function makeGroupFrameNode(
    step: AnyStep,
    path: StepPath,
    depth: number,
    width: number,
    height: number,
  ): WorkflowFlowNode {
    const id = step._id ?? nextAuxId('grp')
    const pathStr = formatStepPath(path)
    const nodeErrors = errorsByPath.get(pathStr) ?? []
    const isMatch = matchesSearch(step, trimmedSearch)
    if (isMatch) matchedIds.push(id)

    return {
      id,
      type: 'groupFrame',
      position: { x: 0, y: 0 },
      draggable: false,
      zIndex: Math.min(20, depth),
      style: { width, height },
      data: {
        kind: 'group',
        step,
        path,
        direction,
        selected: !startSelected && pathsEqual(path, selectedPath),
        previewSummary: readonly && runInputs && (executionOf(id)?.status ?? 'pending') === 'pending'
          ? getStepSummary(previewRunStep(step, runInputs)) : undefined,
        childCount: Math.max(0, countSteps(step) - 1),
        errors: nodeErrors,
        hasBlockingError: nodeErrors.some(e => e.blocking),
        searchMatch: isMatch,
        readonly,
        canDelete: !readonly && path.length > 0,
        execution: executionOf(id),
        frameWidth: width,
        frameHeight: height,
      },
    }
  }

  /** Chain a list of already-laid-out child boxes sequentially along the main axis. */
  function chainSequential(
    boxes: LayoutBox[],
    parentPath: StepPath,
    gap: number,
  ): LayoutBox {
    const allNodes: WorkflowFlowNode[] = []
    const allEdges: WorkflowFlowEdge[] = []

    // Align every box's flow spine along a shared cross coordinate
    const maxAbove = Math.max(...boxes.map(b => b.anchorCross))
    const maxBelow = Math.max(...boxes.map(b => (isLR ? b.height : b.width) - b.anchorCross))
    const totalCross = maxAbove + maxBelow

    let mainCursor = 0
    for (let i = 0; i < boxes.length; i++) {
      const box = boxes[i]
      const crossOffset = maxAbove - box.anchorCross
      const dx = isLR ? mainCursor : crossOffset
      const dy = isLR ? crossOffset : mainCursor
      shiftNodes(box.nodes, dx, dy)
      allNodes.push(...box.nodes)
      allEdges.push(...box.edges)

      if (i > 0) {
        const prev = boxes[i - 1]
        for (let eIdx = 0; eIdx < prev.exits.length; eIdx++) {
          const ex = prev.exits[eIdx]
          allEdges.push(
            makeEdge({
              id: `e:${ex.nodeId}->${box.entryId}:${i}:${eIdx}`,
              source: ex.nodeId,
              target: box.entryId,
              sourceHandle: ex.sourceHandle,
              label: ex.label,
              tone: ex.tone,
              dashed: ex.dashed,
              insertTarget: { kind: 'array', parentPath, index: i },
            }),
          )
        }
      }

      mainCursor += (isLR ? box.width : box.height) + (i < boxes.length - 1 ? gap : 0)
    }

    const last = boxes[boxes.length - 1]
    return {
      width: isLR ? mainCursor : totalCross,
      height: isLR ? totalCross : mainCursor,
      anchorCross: maxAbove,
      entryId: boxes[0].entryId,
      exits: last.exits,
      nodes: allNodes,
      edges: allEdges,
    }
  }

  /** Wrap an inner LayoutBox inside a visual container frame (loop / parallel / sequence). */
  function wrapInFrame(
    step: AnyStep,
    path: StepPath,
    depth: number,
    inner: LayoutBox,
    extraBottom = 0,
    extraRight = 0,
  ): LayoutBox {
    const contentOffsetX = FRAME_PAD_X
    const contentOffsetY = FRAME_HEADER_H + FRAME_PAD_TOP
    const frameW = inner.width + FRAME_PAD_X * 2 + extraRight
    const frameH = FRAME_HEADER_H + FRAME_PAD_TOP + inner.height + FRAME_PAD_BOTTOM + extraBottom

    shiftNodes(inner.nodes, contentOffsetX, contentOffsetY)
    const frameNode = makeGroupFrameNode(step, path, depth, frameW, frameH)

    return {
      width: frameW,
      height: frameH,
      anchorCross: isLR ? contentOffsetY + inner.anchorCross : contentOffsetX + inner.anchorCross,
      entryId: inner.entryId,
      exits: inner.exits,
      nodes: [frameNode, ...inner.nodes],
      edges: inner.edges,
    }
  }

  function layoutStep(
    step: AnyStep,
    path: StepPath,
    depth: number,
    siblingIndex: number | null,
    siblingCount: number,
  ): LayoutBox {
    const id = step._id ?? nextAuxId('step')
    const isCollapsed = path.length > 0 && collapsedIds.has(id)

    // ── Collapsed container → single summary card ─────────────────────────
    if (isCollapsed && isCollapsibleStep(step)) {
      const card = makeStepCardNode(step, path, siblingIndex, siblingCount)
      const { w, h } = stepDimensions(step)
      return {
        width: w,
        height: h,
        anchorCross: isLR ? h / 2 : w / 2,
        entryId: card.id,
        exits: [{ nodeId: card.id }],
        nodes: [card],
        edges: [],
      }
    }

    // ── Sequence ──────────────────────────────────────────────────────────
    if (step.type === 'sequence') {
      const children = step.steps ?? []
      let inner: LayoutBox
      if (children.length === 0) {
        const phId = nextAuxId('empty_seq')
        const ph = makePlaceholderNode(phId, '+ Add step', {
          kind: 'array',
          parentPath: path,
          index: 0,
        })
        inner = {
          width: PLACEHOLDER_W,
          height: PLACEHOLDER_H,
          anchorCross: isLR ? PLACEHOLDER_H / 2 : PLACEHOLDER_W / 2,
          entryId: phId,
          exits: [{ nodeId: phId }],
          nodes: [ph],
          edges: [],
        }
      } else {
        const boxes = children.map((child, i) =>
          layoutStep(child, [...path, i], depth + 1, i, children.length),
        )
        inner = chainSequential(boxes, path, mainGap)
      }

      // A sequence is a path, not a frame. Keep configured sequences addressable.
      const configured = Object.keys(step).some(k => !k.startsWith('_') && k !== 'type' && k !== 'steps')
      if (configured || (step._id && errorsByPath.has(formatStepPath(path)))) {
        const width = Math.min(260, inner.width)
        const label = makeGroupFrameNode(step, path, depth, width, FRAME_HEADER_H)
        if (!isLR) {
          label.position.x = Math.max(0, inner.anchorCross - width / 2)
          label.zIndex = 105
        }
        shiftNodes(inner.nodes, 0, FRAME_HEADER_H + 6)
        inner.nodes.unshift(label)
        inner.width = Math.max(inner.width, label.position.x + width)
        inner.height += FRAME_HEADER_H + 6
        if (isLR) inner.anchorCross += FRAME_HEADER_H + 6
      }
      // A nested sequence end is distinct from the next outer wire.
      if (depth > 0 && children.length && !readonly) {
        const end = makePlaceholderNode(nextAuxId('seq_end'), '+', {
          kind: 'array', parentPath: path, index: children.length,
        })
        end.style = { width: 24, height: 24 }
        end.position = isLR
          ? { x: inner.width + 14, y: inner.anchorCross - 12 }
          : { x: inner.anchorCross - 12, y: inner.height + 14 }
        if (isLR) inner.width += 52
        else inner.height += 52
        inner.nodes.push(end)
      }
      return inner
    }

    // ── Loop ──────────────────────────────────────────────────────────────
    if (step.type === 'loop') {
      const children = step.steps ?? []
      let body: LayoutBox
      if (children.length === 0) {
        const phId = nextAuxId('empty_loop')
        const ph = makePlaceholderNode(phId, '+ Add loop step', {
          kind: 'array',
          parentPath: path,
          index: 0,
        })
        body = {
          width: PLACEHOLDER_W,
          height: PLACEHOLDER_H,
          anchorCross: isLR ? PLACEHOLDER_H / 2 : PLACEHOLDER_W / 2,
          entryId: phId,
          exits: [{ nodeId: phId }],
          nodes: [ph],
          edges: [],
        }
      } else {
        const boxes = children.map((child, i) =>
          layoutStep(child, [...path, i], depth + 1, i, children.length),
        )
        body = chainSequential(boxes, path, mainGap)
      }

      // Add compact loop-entry and loop-exit junction dots so the repeat edge & exit wire stay crisp
      const entryDotId = nextAuxId('loop_in')
      const exitDotId = nextAuxId('loop_out')
      const entryDot = makeJoinNode(entryDotId, 'loop')
      const exitDot = makeJoinNode(exitDotId, 'loop')

      const leadGap = 44
      const tailGap = 52
      const dotHalf = JOIN_SIZE / 2
      const crossSize = Math.max(JOIN_SIZE, isLR ? body.height : body.width)
      const anchor = Math.max(dotHalf, body.anchorCross)

      const entryDotPos = isLR
        ? { x: 0, y: anchor - dotHalf }
        : { x: anchor - dotHalf, y: 0 }
      entryDot.position = entryDotPos

      const bodyShiftX = isLR ? JOIN_SIZE + leadGap : anchor - body.anchorCross
      const bodyShiftY = isLR ? anchor - body.anchorCross : JOIN_SIZE + leadGap
      shiftNodes(body.nodes, bodyShiftX, bodyShiftY)

      const exitMain = JOIN_SIZE + leadGap + (isLR ? body.width : body.height) + tailGap
      exitDot.position = isLR
        ? { x: exitMain, y: anchor - dotHalf }
        : { x: anchor - dotHalf, y: exitMain }

      const edges: WorkflowFlowEdge[] = [
        ...body.edges,
        makeEdge({
          id: `e:${entryDotId}->${body.entryId}`,
          source: entryDotId,
          target: body.entryId,
          insertTarget: { kind: 'array', parentPath: path, index: 0 },
        }),
      ]

      // Wire continuing body exits to loop exit dot
      for (let i = 0; i < body.exits.length; i++) {
        const ex = body.exits[i]
        edges.push(
          makeEdge({
            id: `e:${ex.nodeId}->${exitDotId}:${i}`,
            source: ex.nodeId,
            target: exitDotId,
            sourceHandle: ex.sourceHandle,
            label: ex.label,
            tone: ex.tone,
            dashed: ex.dashed,
            insertTarget: { kind: 'array', parentPath: path, index: children.length },
          }),
        )
      }

      // Dashed loop-back arc routed cleanly below (LR) or right of (TB) the entire loop body
      const loopArcOffset = Math.max(28, crossSize - anchor + 22)
      edges.push(
        makeEdge({
          id: `e:loopback:${id}`,
          source: exitDotId,
          target: entryDotId,
          sourceHandle: isLR ? 'bottom' : 'right',
          targetHandle: isLR ? 'bottom' : 'right',
          label: `repeat ≤ ${step.maxIterations ?? 5}×`,
          tone: 'loop',
          dashed: true,
          loopArcOffset,
        }),
      )

      const totalMain = exitMain + JOIN_SIZE
      const innerBox: LayoutBox = {
        width: isLR ? totalMain : crossSize,
        height: isLR ? crossSize : totalMain,
        anchorCross: anchor,
        entryId: entryDotId,
        exits: [{ nodeId: exitDotId }],
        nodes: [entryDot, ...body.nodes, exitDot],
        edges,
      }

      return wrapInFrame(
        step,
        path,
        depth,
        innerBox,
        isLR ? LOOP_BACK_PAD : 0,
        isLR ? 0 : LOOP_BACK_PAD,
      )
    }

    // ── Parallel (forEach OR static branches) ─────────────────────────────
    if (step.type === 'parallel') {
      const isForEach = Boolean(step.forEach) || Boolean(step.itemVar)
      if (isForEach) {
        let inner: LayoutBox
        if (step.step) {
          inner = layoutStep(step.step, [...path, PATH_FOREACH_STEP], depth + 1, null, 1)
        } else {
          const phId = nextAuxId('foreach_empty')
          const ph = makePlaceholderNode(phId, '+ Add template step', {
            kind: 'forEachStep',
            parallelPath: path,
          })
          inner = {
            width: PLACEHOLDER_W,
            height: PLACEHOLDER_H,
            anchorCross: isLR ? PLACEHOLDER_H / 2 : PLACEHOLDER_W / 2,
            entryId: phId,
            exits: [{ nodeId: phId }],
            nodes: [ph],
            edges: [],
          }
        }
        return wrapInFrame(step, path, depth, inner)
      }

      const branches = step.steps ?? []
      const splitId = nextAuxId('par_split')
      const joinId = nextAuxId('par_join')
      const splitNode = makeJoinNode(splitId, 'split')
      const joinNode = makeJoinNode(joinId, 'merge')

      const laneBoxes: LayoutBox[] = branches.map((b, i) =>
        layoutStep(b, [...path, i], depth + 1, i, branches.length),
      )

      if (!readonly) {
        const addId = nextAuxId('par_add')
        const addNode = makePlaceholderNode(addId, '+ Add branch', {
          kind: 'array',
          parentPath: path,
          index: branches.length,
        })
        laneBoxes.push({
          width: PLACEHOLDER_W,
          height: PLACEHOLDER_H,
          anchorCross: isLR ? PLACEHOLDER_H / 2 : PLACEHOLDER_W / 2,
          entryId: addId,
          exits: [],
          nodes: [addNode],
          edges: [],
        })
      } else if (laneBoxes.length === 0) {
        const emptyId = nextAuxId('par_empty')
        const emptyNode = makeJoinNode(emptyId, 'merge')
        laneBoxes.push({
          width: JOIN_SIZE,
          height: JOIN_SIZE,
          anchorCross: JOIN_SIZE / 2,
          entryId: emptyId,
          exits: [{ nodeId: emptyId }],
          nodes: [emptyNode],
          edges: [],
        })
      }

      const maxLaneMain = Math.max(...laneBoxes.map(b => (isLR ? b.width : b.height)))
      const totalCross =
        laneBoxes.reduce((acc, b) => acc + (isLR ? b.height : b.width), 0) +
        CROSS_GAP * Math.max(0, laneBoxes.length - 1)
      const anchor = totalCross / 2
      const dotHalf = JOIN_SIZE / 2
      const fanGap = 52

      splitNode.position = isLR
        ? { x: 0, y: anchor - dotHalf }
        : { x: anchor - dotHalf, y: 0 }

      const allNodes: WorkflowFlowNode[] = [splitNode]
      const allEdges: WorkflowFlowEdge[] = []

      let crossCursor = 0
      for (let i = 0; i < laneBoxes.length; i++) {
        const lb = laneBoxes[i]
        const dx = isLR ? JOIN_SIZE + fanGap : crossCursor
        const dy = isLR ? crossCursor : JOIN_SIZE + fanGap
        shiftNodes(lb.nodes, dx, dy)
        allNodes.push(...lb.nodes)
        allEdges.push(...lb.edges)

        const isAddLane = !readonly && i === laneBoxes.length - 1
        allEdges.push(
          makeEdge({
            id: `e:${splitId}->${lb.entryId}:${i}`,
            source: splitId,
            target: lb.entryId,
            dashed: isAddLane,
            tone: isAddLane ? 'muted' : 'default',
          }),
        )
        for (let eIdx = 0; eIdx < lb.exits.length; eIdx++) {
          const ex = lb.exits[eIdx]
          allEdges.push(
            makeEdge({
              id: `e:${ex.nodeId}->${joinId}:${i}:${eIdx}`,
              source: ex.nodeId,
              target: joinId,
              sourceHandle: ex.sourceHandle,
              label: ex.label,
              tone: ex.tone,
              dashed: ex.dashed,
            }),
          )
        }
        crossCursor += (isLR ? lb.height : lb.width) + CROSS_GAP
      }

      const joinMain = JOIN_SIZE + fanGap + maxLaneMain + fanGap
      joinNode.position = isLR
        ? { x: joinMain, y: anchor - dotHalf }
        : { x: anchor - dotHalf, y: joinMain }
      allNodes.push(joinNode)

      const totalMain = joinMain + JOIN_SIZE
      const innerBox: LayoutBox = {
        width: isLR ? totalMain : totalCross,
        height: isLR ? totalCross : totalMain,
        anchorCross: anchor,
        entryId: splitId,
        exits: [{ nodeId: joinId }],
        nodes: allNodes,
        edges: allEdges,
      }
      return wrapInFrame(step, path, depth, innerBox)
    }

    // ── Branch (decision node + labeled lanes + merge dot) ────────────────
    if (step.type === 'branch') {
      const decisionCard = makeStepCardNode(step, path, siblingIndex, siblingCount)

      const caseEntries = Object.entries(step.cases ?? {})

      interface BranchLane {
        label: string
        tone: WorkflowEdgeData['tone']
        dashed: boolean
        insertTarget?: InsertTarget
        box: LayoutBox
      }

      // #812: plain no-op cases (often "1" / "True" / "true" of one boolean guard) share one lane,
      // drawn at the first of them and labelled with all their keys. Every case stays in the step.
      const plainNoops = caseEntries.filter(([, caseStep]) => isPlainNoop(caseStep))
      // Editing needs one independently addressable wire per case.
      const grouped = readonly && plainNoops.length > 1 ? plainNoops : []
      const lanes: BranchLane[] = []
      function before(child: AnyStep, key: string): InsertTarget {
        const slot = [...path, key]
        return child.type === 'sequence'
          ? { kind: 'array', parentPath: slot, index: 0 }
          : { kind: 'before', path: slot }
      }
      for (const [caseKey, caseStep] of caseEntries) {
        const inGroup = grouped.some(([key]) => key === caseKey)
        if (inGroup && caseKey !== grouped[0][0]) continue
        if (inGroup && caseStep._id) {
          const ran = grouped.map(([, s]) => s._id && execution?.byNodeId.get(s._id))
            .find(info => info && info.status !== 'pending')
          if (ran) groupedExecution.set(caseStep._id, ran)
        }
        lanes.push({
          label: inGroup ? grouped.map(([key]) => key).join(' / ') : caseKey,
          tone: classifyBranchTone(caseKey, caseStep),
          dashed: false,
          insertTarget: before(caseStep, caseKey),
          box: layoutStep(caseStep, [...path, caseKey], depth + 1, null, 1),
        })
      }

      if (step.default) {
        lanes.push({
          label: 'default',
          tone: step.default.type === 'fail' ? 'danger' : 'muted',
          dashed: true,
          insertTarget: before(step.default, PATH_DEFAULT),
          box: layoutStep(step.default, [...path, PATH_DEFAULT], depth + 1, null, 1),
        })
      }

      // Give implicit fallthrough its own clear route instead of crossing the case cards.
      if (lanes.length && !step.default) {
        const dot = makeJoinNode(nextAuxId('otherwise'), 'merge')
        lanes.push({
          label: 'otherwise', tone: 'muted', dashed: true,
          box: { width: JOIN_SIZE, height: JOIN_SIZE, anchorCross: JOIN_SIZE / 2,
            entryId: dot.id, exits: [{ nodeId: dot.id }], nodes: [dot], edges: [] },
        })
      }
      const cardW = isLR ? STEP_W : Math.max(STEP_W, lanes.length * 96)
      const cardH = STEP_H + (isLR ? lanes.length * 26 : 30)
      decisionCard.style = { width: cardW, height: cardH }
      if (decisionCard.data.kind === 'step') decisionCard.data.ports = lanes.map(lane => lane.label)

      if (lanes.length === 0) {
        return {
          width: cardW,
          height: cardH,
          anchorCross: isLR ? cardH / 2 : cardW / 2,
          entryId: decisionCard.id,
          exits: [{ nodeId: decisionCard.id }],
          nodes: [decisionCard],
          edges: [],
        }
      }

      const lanesCrossTotal =
        lanes.reduce((acc, l) => acc + (isLR ? l.box.height : l.box.width), 0) +
        CROSS_GAP * Math.max(0, lanes.length - 1)
      const maxLaneMain = Math.max(...lanes.map(l => (isLR ? l.box.width : l.box.height)))
      const cardCross = isLR ? cardH : cardW
      const cardMain = isLR ? cardW : cardH
      const totalCross = Math.max(cardCross, lanesCrossTotal)
      const anchor = totalCross / 2

      // Place branch decision card centered on anchor
      decisionCard.position = isLR
        ? { x: 0, y: anchor - cardH / 2 }
        : { x: anchor - cardW / 2, y: 0 }

      const allNodes: WorkflowFlowNode[] = [decisionCard]
      const allEdges: WorkflowFlowEdge[] = []

      const continuingExits: ExitPort[] = []
      let crossCursor = (totalCross - lanesCrossTotal) / 2
      const laneStartMain = cardMain + branchGap

      for (let i = 0; i < lanes.length; i++) {
        const lane = lanes[i]
        const dx = isLR ? laneStartMain : crossCursor
        const dy = isLR ? crossCursor : laneStartMain
        shiftNodes(lane.box.nodes, dx, dy)
        allNodes.push(...lane.box.nodes)
        allEdges.push(...lane.box.edges)

        allEdges.push(
          makeEdge({
            id: `e:${decisionCard.id}->${lane.box.entryId}:${lane.label}:${i}`,
            source: decisionCard.id,
            target: lane.box.entryId,
            sourceHandle: `case-${i}`,
            insertTarget: lane.insertTarget,
            label: lane.label,
            tone: lane.tone,
            dashed: lane.dashed,
            labelNearTarget: true,
            laneInset: !isLR ? (lane.box.nodes.find(n => n.id === lane.box.entryId)?.position.y ?? dy) - dy : 0,
          }),
        )

        continuingExits.push(...lane.box.exits)
        crossCursor += (isLR ? lane.box.height : lane.box.width) + CROSS_GAP
      }

      if (!continuingExits.length) {
        const totalMain = laneStartMain + maxLaneMain
        return {
          width: isLR ? totalMain : totalCross,
          height: isLR ? totalCross : totalMain,
          anchorCross: anchor,
          entryId: decisionCard.id,
          exits: [],
          nodes: allNodes,
          edges: allEdges,
        }
      }

      const mergeId = nextAuxId('br_merge')
      const mergeNode = makeJoinNode(mergeId, 'merge')
      const mergeGap = 56
      const mergeMain = laneStartMain + maxLaneMain + mergeGap
      const dotHalf = JOIN_SIZE / 2
      mergeNode.position = isLR
        ? { x: mergeMain, y: anchor - dotHalf }
        : { x: anchor - dotHalf, y: mergeMain }
      allNodes.push(mergeNode)

      for (let i = 0; i < continuingExits.length; i++) {
        const ex = continuingExits[i]
        allEdges.push(
          makeEdge({
            id: `e:${ex.nodeId}->${mergeId}:${i}`,
            source: ex.nodeId,
            target: mergeId,
            sourceHandle: ex.sourceHandle,
            label: ex.label,
            tone: ex.tone,
            dashed: ex.dashed,
          }),
        )
      }

      const totalMain = mergeMain + JOIN_SIZE
      return {
        width: isLR ? totalMain : totalCross,
        height: isLR ? totalCross : totalMain,
        anchorCross: anchor,
        entryId: decisionCard.id,
        exits: [{ nodeId: mergeId }],
        nodes: allNodes,
        edges: allEdges,
      }
    }

    // ── Wait for Signal (+ optional notifyStep spur) ──────────────────────
    if (step.type === 'wait_for_signal' && step.notifyStep) {
      const gateCard = makeStepCardNode(step, path, siblingIndex, siblingCount)
      const { w: gateW, h: gateH } = stepDimensions(step)
      const notifyBox = layoutStep(step.notifyStep, [...path, PATH_NOTIFY_STEP], depth + 1, null, 1)

      if (isLR) {
        // Place notifyStep neatly beneath the gate card; main horizontal spine stays aligned on gateCard!
        const notifyOffsetX = Math.max(0, (gateW - notifyBox.width) / 2)
        const notifyOffsetY = gateH + NOTIFY_OFFSET
        shiftNodes(notifyBox.nodes, notifyOffsetX, notifyOffsetY)
        const boxW = Math.max(gateW, notifyBox.width)
        const boxH = notifyOffsetY + notifyBox.height
        return {
          width: boxW,
          height: boxH,
          anchorCross: gateH / 2,
          entryId: gateCard.id,
          exits: [{ nodeId: gateCard.id }],
          nodes: [gateCard, ...notifyBox.nodes],
          edges: [
            ...notifyBox.edges,
            makeEdge({
              id: `e:${gateCard.id}->${notifyBox.entryId}:notify`,
              source: gateCard.id,
              target: notifyBox.entryId,
              sourceHandle: 'bottom',
              targetHandle: 'top',
              label: 'notify',
              tone: 'warn',
              dashed: true,
            }),
          ],
        }
      } else {
        // In TB mode, tuck notifyStep neatly to the right of the gate card
        const notifyOffsetX = gateW + NOTIFY_OFFSET
        const notifyOffsetY = Math.max(0, (gateH - notifyBox.height) / 2)
        shiftNodes(notifyBox.nodes, notifyOffsetX, notifyOffsetY)
        const boxW = notifyOffsetX + notifyBox.width
        const boxH = Math.max(gateH, notifyBox.height)
        return {
          width: boxW,
          height: boxH,
          anchorCross: gateW / 2,
          entryId: gateCard.id,
          exits: [{ nodeId: gateCard.id }],
          nodes: [gateCard, ...notifyBox.nodes],
          edges: [
            ...notifyBox.edges,
            makeEdge({
              id: `e:${gateCard.id}->${notifyBox.entryId}:notify`,
              source: gateCard.id,
              target: notifyBox.entryId,
              sourceHandle: 'right',
              targetHandle: 'left',
              label: 'notify',
              tone: 'warn',
              dashed: true,
            }),
          ],
        }
      }
    }

    // ── Leaf step card ────────────────────────────────────────────────────
    const card = makeStepCardNode(step, path, siblingIndex, siblingCount)
    const { w, h } = stepDimensions(step)
    const terminatesFlow = TERMINAL_FLOW_TYPES.has(step.type)
    return {
      width: w,
      height: h,
      anchorCross: isLR ? h / 2 : w / 2,
      entryId: card.id,
      exits: terminatesFlow ? [] : [{ nodeId: card.id }],
      nodes: [card],
      edges: [],
    }
  }

  // ── Assemble Start → Root → Done ──────────────────────────────────────────
  const rootBox = layoutStep(root, [], 0, null, 1)
  const startNode: WorkflowFlowNode = {
    id: '__start__',
    type: 'terminalNode',
    position: { x: 0, y: 0 },
    draggable: false,
    selectable: false,
    zIndex: 100,
    style: { width: TERMINAL_W, height: TERMINAL_H },
    data: {
      kind: 'terminal',
      terminalKind: 'start',
      label: 'Start',
      inspectable: readonly && inspectStart,
      selected: readonly && inspectStart && startSelected,
      direction,
      execution: executionOf('__start__'),
    },
  }

  const doneNode: WorkflowFlowNode = {
    id: '__done__',
    type: 'terminalNode',
    position: { x: 0, y: 0 },
    draggable: false,
    selectable: false,
    zIndex: 100,
    style: { width: TERMINAL_W, height: TERMINAL_H },
    data: {
      kind: 'terminal',
      terminalKind: 'done',
      label: 'Done',
      direction,
      execution: executionOf('__done__'),
    },
  }

  const termCross = isLR ? TERMINAL_H : TERMINAL_W
  const termMain = isLR ? TERMINAL_W : TERMINAL_H
  const anchor = Math.max(termCross / 2, rootBox.anchorCross)

  startNode.position = isLR
    ? { x: 0, y: anchor - TERMINAL_H / 2 }
    : { x: anchor - TERMINAL_W / 2, y: 0 }

  const rootShiftX = isLR ? termMain + mainGap : anchor - rootBox.anchorCross
  const rootShiftY = isLR ? anchor - rootBox.anchorCross : termMain + mainGap
  shiftNodes(rootBox.nodes, rootShiftX, rootShiftY)

  const doneMain = termMain + mainGap + (isLR ? rootBox.width : rootBox.height) + mainGap
  doneNode.position = isLR
    ? { x: doneMain, y: anchor - TERMINAL_H / 2 }
    : { x: anchor - TERMINAL_W / 2, y: doneMain }

  const isRootSequence = root.type === 'sequence'
  const rootChildCount = isRootSequence ? (root.steps?.length ?? 0) : 0

  const topEdges: WorkflowFlowEdge[] = [
    makeEdge({
      id: `e:__start__->${rootBox.entryId}`,
      source: '__start__',
      target: rootBox.entryId,
      insertTarget:
        isRootSequence && rootChildCount > 0
          ? { kind: 'array', parentPath: [], index: 0 }
          : undefined,
    }),
    ...rootBox.edges,
  ]

  for (let i = 0; i < rootBox.exits.length; i++) {
    const ex = rootBox.exits[i]
    topEdges.push(
      makeEdge({
        id: `e:${ex.nodeId}->__done__:${i}`,
        source: ex.nodeId,
        target: '__done__',
        sourceHandle: ex.sourceHandle,
        label: ex.label,
        tone: ex.tone,
        dashed: ex.dashed,
        insertTarget:
          isRootSequence && rootChildCount > 0
            ? { kind: 'array', parentPath: [], index: rootChildCount }
            : undefined,
      }),
    )
  }

  return {
    // The canvas gets new node objects on every click. Without `measured`, React Flow hides them
    // until it measures them again, and a rebuild that lands on a measurement leaves them hidden.
    nodes: [startNode, ...rootBox.nodes, doneNode].map(n => ({
      ...n,
      measured: { width: Number(n.style?.width), height: Number(n.style?.height) },
    })),
    edges: topEdges,
    matchedIds,
  }
}
