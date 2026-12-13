import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import {
  Background,
  BackgroundVariant,
  MarkerType,
  MiniMap,
  ReactFlow,
  ReactFlowProvider,
  useReactFlow,
  type Node,
} from '@xyflow/react'
import {
  PATH_FOREACH_STEP,
  PATH_NOTIFY_STEP,
  STEP_META,
  type AnyStep,
  type FlowDirection,
  type StepPath,
  type StepType,
  type ValidationError,
} from './editorTypes.ts'
import type { ExecutionOverlayResult } from './executionOverlay.ts'
import {
  collectCollapsibleIds,
  computeInitialCollapsed,
  treeToFlow,
  type InsertTarget,
  type WorkflowNodeData,
} from './treeToFlow.ts'
import {
  ancestorIdsForPath,
  buildNodeMap,
  cloneStepWithNewIds,
  ensureIds,
  getStepAtPath,
  insertStepAtPath,
  moveStep,
  removeStepAtPath,
  updateBranchCase,
  updateStepAtPath,
  wrapStepInContainer,
} from './treeUtils.ts'
import { makeStep } from './stepDefaults.ts'
import { FLOW_NODE_TYPES } from './FlowNodes.tsx'
import { FLOW_EDGE_TYPES } from './InsertableEdge.tsx'
import { FlowActionsContext, type FlowActionsContextValue } from './FlowContext.tsx'
import AddStepPopover from './AddStepPopover.tsx'
import { ToolIcon } from './StepIcons.tsx'
import Icon from '../Icon.tsx'

export const PALETTE_DRAG_MIME = 'application/x-phleet-step-type'

export interface WorkflowFlowCanvasProps {
  root: AnyStep
  selectedPath: StepPath
  onSelect: (path: StepPath) => void
  onChange?: (newRoot: AnyStep) => void
  errors?: ValidationError[]
  readonly?: boolean
  execution?: ExecutionOverlayResult | null
  /** Optional external request to focus/pan to a specific path (increment token to re-trigger). */
  focusRequest?: { path: StepPath; token: number } | null
  /** Default flow direction (defaults to classic n8n 'LR'). */
  defaultDirection?: FlowDirection
  /** Key identifying the loaded workflow so viewport & auto-collapse reset cleanly on switch. */
  workflowKey?: string
}

export default function WorkflowFlowCanvas(props: WorkflowFlowCanvasProps) {
  return (
    <ReactFlowProvider>
      <WorkflowFlowCanvasInner key={props.workflowKey ?? 'default'} {...props} />
    </ReactFlowProvider>
  )
}

function WorkflowFlowCanvasInner({
  root,
  selectedPath,
  onSelect,
  onChange,
  errors = [],
  readonly = false,
  execution = null,
  focusRequest = null,
  defaultDirection = 'LR',
}: WorkflowFlowCanvasProps) {
  const rf = useReactFlow()
  const [direction, setDirection] = useState<FlowDirection>(defaultDirection)
  const [collapsedIds, setCollapsedIds] = useState<Set<string>>(() =>
    computeInitialCollapsed(root, execution),
  )
  const [userToggledIds, setUserToggledIds] = useState<Set<string>>(() => new Set())
  const [showMiniMap, setShowMiniMap] = useState(true)
  const [searchQuery, setSearchQuery] = useState('')
  const [searchCursor, setSearchCursor] = useState(0)
  const [insertPopover, setInsertPopover] = useState<{
    target: InsertTarget
    anchor: { x: number; y: number }
  } | null>(null)
  const [dragOverCanvas, setDragOverCanvas] = useState(false)
  const didInitialFitRef = useRef(false)
  const lastFocusTokenRef = useRef<number>(-1)

  // Effective collapsed set automatically uncollapses ancestors of active execution focus or
  // external focusRequest (unless the user explicitly re-collapsed them).
  const effectiveCollapsedIds = useMemo(() => {
    const autoOpen = new Set<string>()
    if (execution?.focusPath) {
      for (const id of ancestorIdsForPath(root, execution.focusPath)) autoOpen.add(id)
    }
    if (focusRequest?.path) {
      for (const id of ancestorIdsForPath(root, focusRequest.path)) autoOpen.add(id)
    }
    if (autoOpen.size === 0) return collapsedIds
    const next = new Set(collapsedIds)
    for (const id of autoOpen) {
      if (!userToggledIds.has(id)) next.delete(id)
    }
    return next
  }, [collapsedIds, execution, focusRequest, root, userToggledIds])

  const { nodes, edges, matchedIds } = useMemo(
    () =>
      treeToFlow(root, {
        direction,
        selectedPath,
        collapsedIds: effectiveCollapsedIds,
        errors,
        searchQuery,
        readonly,
        execution,
      }),
    [root, direction, selectedPath, effectiveCollapsedIds, errors, searchQuery, readonly, execution],
  )

  const edgesWithMarkers = useMemo(
    () =>
      edges.map(e => ({
        ...e,
        markerEnd: {
          type: MarkerType.ArrowClosed,
          width: 15,
          height: 15,
          color:
            e.data?.tone === 'success'
              ? 'var(--accent)'
              : e.data?.tone === 'danger'
                ? 'var(--danger)'
                : e.data?.tone === 'warn'
                  ? 'var(--warn)'
                  : e.data?.tone === 'loop'
                    ? 'var(--purple)'
                    : e.data?.executionActive
                      ? 'var(--accent)'
                      : 'var(--border-strong)',
        },
      })),
    [edges],
  )

  const nodesRef = useRef(nodes)
  nodesRef.current = nodes
  const shellRef = useRef<HTMLDivElement>(null)

  const focusNodeById = useCallback(
    (nodeId: string) => {
      const target = nodesRef.current.find(n => n.id === nodeId)
      if (!target) return
      const w = Number(target.style?.width ?? 220)
      const h = Number(target.style?.height ?? 74)
      void rf.setCenter(target.position.x + w / 2, target.position.y + h / 2, {
        zoom: Math.max(rf.getZoom(), 0.9),
        duration: 240,
      })
    },
    [rf],
  )

  // Smart viewport framing on initial mount or direction switch:
  // - If execution focus exists, center directly on the active/waiting/failed node.
  // - Otherwise, if the whole graph fits comfortably (>= 0.65 zoom), fit everything.
  // - For wide/tall graphs that would shrink tiny under fitView, frame Start + opening steps at readable 0.85 zoom.
  const focusNodeId = execution?.focusNodeId ?? null
  useEffect(() => {
    const timer = window.setTimeout(() => {
      const currentNodes = nodesRef.current
      if (focusNodeId && !didInitialFitRef.current) {
        didInitialFitRef.current = true
        const focusNode = currentNodes.find(n => n.id === focusNodeId)
        if (focusNode) {
          const w = Number(focusNode.style?.width ?? 220)
          const h = Number(focusNode.style?.height ?? 74)
          void rf.setCenter(focusNode.position.x + w / 2, focusNode.position.y + h / 2, {
            zoom: 0.9,
            duration: 220,
          })
          return
        }
      }
      didInitialFitRef.current = true

      const rect = shellRef.current?.getBoundingClientRect()
      if (rect && rect.width > 0 && rect.height > 0 && currentNodes.length > 0) {
        let minX = Infinity
        let minY = Infinity
        let maxX = -Infinity
        let maxY = -Infinity
        for (const n of currentNodes) {
          const w = Number(n.style?.width ?? 200)
          const h = Number(n.style?.height ?? 60)
          minX = Math.min(minX, n.position.x)
          minY = Math.min(minY, n.position.y)
          maxX = Math.max(maxX, n.position.x + w)
          maxY = Math.max(maxY, n.position.y + h)
        }
        const graphW = Math.max(1, maxX - minX)
        const graphH = Math.max(1, maxY - minY)
        const fitZoom = Math.min((rect.width * 0.84) / graphW, (rect.height * 0.84) / graphH)

        if (fitZoom < 0.65) {
          const startNode = currentNodes.find(n => n.id === '__start__') ?? currentNodes[0]
          const startW = Number(startNode.style?.width ?? 108)
          const startH = Number(startNode.style?.height ?? 42)
          const zoom = 0.86
          if (direction === 'LR') {
            const x = 44 - startNode.position.x * zoom
            const y = rect.height / 2 - (startNode.position.y + startH / 2) * zoom
            void rf.setViewport({ x, y, zoom }, { duration: 220 })
          } else {
            const x = rect.width / 2 - (startNode.position.x + startW / 2) * zoom
            const y = 72 - startNode.position.y * zoom
            void rf.setViewport({ x, y, zoom }, { duration: 220 })
          }
          return
        }
      }

      void rf.fitView({ padding: 0.16, maxZoom: 1.0, duration: 220 })
    }, 50)
    return () => window.clearTimeout(timer)
  }, [direction, focusNodeId, rf])

  // Pan viewport when parent requests focusing a specific path (e.g. clicking a validation error pill)
  useEffect(() => {
    if (!focusRequest || focusRequest.token === lastFocusTokenRef.current) return
    lastFocusTokenRef.current = focusRequest.token
    const step = getStepAtPath(root, focusRequest.path)
    if (!step?._id) return
    const timer = window.setTimeout(() => focusNodeById(step._id!), 60)
    return () => window.clearTimeout(timer)
  }, [focusRequest, root, focusNodeById])

  // ── Editing mutations ─────────────────────────────────────────────────────

  const applyInsert = useCallback(
    (target: InsertTarget, type: StepType) => {
      if (!onChange || readonly) return
      const newStep = ensureIds(makeStep(type))
      if (target.kind === 'array') {
        const next = insertStepAtPath(root, target.parentPath, target.index, newStep)
        onChange(next)
        onSelect([...target.parentPath, target.index])
      } else if (target.kind === 'branchCase') {
        const branch = getStepAtPath(root, target.branchPath)
        const existingKeys = Object.keys(branch?.cases ?? {})
        let idx = existingKeys.length + 1
        let key = `case${idx}`
        while (existingKeys.includes(key)) key = `case${++idx}`
        const next = updateBranchCase(root, target.branchPath, key, newStep)
        onChange(next)
        onSelect([...target.branchPath, key])
      } else if (target.kind === 'forEachStep') {
        const next = updateStepAtPath(root, target.parallelPath, s => ({ ...s, step: newStep }))
        onChange(next)
        onSelect([...target.parallelPath, PATH_FOREACH_STEP])
      } else if (target.kind === 'notifyStep') {
        const next = updateStepAtPath(root, target.waitPath, s => ({ ...s, notifyStep: newStep }))
        onChange(next)
        onSelect([...target.waitPath, PATH_NOTIFY_STEP])
      }
      setInsertPopover(null)
    },
    [onChange, readonly, root, onSelect],
  )

  const handleToggleCollapse = useCallback((nodeId: string) => {
    setUserToggledIds(prev => {
      const next = new Set(prev)
      next.add(nodeId)
      return next
    })
    setCollapsedIds(prev => {
      const next = new Set(prev)
      if (next.has(nodeId)) next.delete(nodeId)
      else next.add(nodeId)
      return next
    })
  }, [])

  const handleDeletePath = useCallback(
    (path: StepPath) => {
      if (!onChange || readonly || path.length === 0) return
      onChange(removeStepAtPath(root, path))
      onSelect(path.slice(0, -1))
    },
    [onChange, readonly, root, onSelect],
  )

  const handleDuplicatePath = useCallback(
    (path: StepPath) => {
      if (!onChange || readonly || path.length === 0) return
      const step = getStepAtPath(root, path)
      if (!step) return
      const last = path[path.length - 1]
      const parentPath = path.slice(0, -1)
      if (typeof last === 'number') {
        const copy = cloneStepWithNewIds(step)
        onChange(insertStepAtPath(root, parentPath, last + 1, copy))
        onSelect([...parentPath, last + 1])
      }
    },
    [onChange, readonly, root, onSelect],
  )

  const handleMovePath = useCallback(
    (path: StepPath, delta: -1 | 1) => {
      if (!onChange || readonly || path.length === 0) return
      const last = path[path.length - 1]
      if (typeof last !== 'number') return
      const parentPath = path.slice(0, -1)
      const parent = getStepAtPath(root, parentPath)
      const count = parent?.steps?.length ?? 0
      const targetIdx = last + delta
      if (targetIdx < 0 || targetIdx >= count) return
      const next = moveStep(root, path, parentPath, delta > 0 ? last + 2 : last - 1)
      onChange(next)
      onSelect([...parentPath, targetIdx])
    },
    [onChange, readonly, root, onSelect],
  )

  const handleWrapPath = useCallback(
    (path: StepPath, container: 'loop' | 'branch' | 'parallel') => {
      if (!onChange || readonly) return
      const { root: next, containerPath } = wrapStepInContainer(root, path, container)
      onChange(next)
      onSelect(containerPath)
    },
    [onChange, readonly, root, onSelect],
  )

  const flowActions = useMemo<FlowActionsContextValue>(
    () => ({
      onSelectPath: onSelect,
      onToggleCollapse: handleToggleCollapse,
      onOpenInsert: (target, anchor) => {
        if (!readonly) setInsertPopover({ target, anchor })
      },
      onDeletePath: handleDeletePath,
      onDuplicatePath: handleDuplicatePath,
      onMovePath: handleMovePath,
      onWrapPath: handleWrapPath,
    }),
    [
      onSelect,
      handleToggleCollapse,
      readonly,
      handleDeletePath,
      handleDuplicatePath,
      handleMovePath,
      handleWrapPath,
    ],
  )

  // ── HTML5 Drag & Drop from StepPalette onto the canvas ───────────────────

  const handleDragOver = useCallback(
    (e: React.DragEvent) => {
      if (readonly) return
      if (e.dataTransfer.types.includes(PALETTE_DRAG_MIME)) {
        e.preventDefault()
        e.dataTransfer.dropEffect = 'copy'
        setDragOverCanvas(true)
      }
    },
    [readonly],
  )

  const handleDragLeave = useCallback(() => setDragOverCanvas(false), [])

  const handleDrop = useCallback(
    (e: React.DragEvent) => {
      setDragOverCanvas(false)
      if (readonly || !onChange) return
      const stepType = e.dataTransfer.getData(PALETTE_DRAG_MIME) as StepType | ''
      if (!stepType || !(stepType in STEP_META)) return
      e.preventDefault()

      const dropPos = rf.screenToFlowPosition({ x: e.clientX, y: e.clientY })
      const newStep = ensureIds(makeStep(stepType))

      // 1. Drop inside deepest expanded container frame
      const frames = nodes
        .filter(n => n.type === 'groupFrame')
        .filter(n => {
          const w = Number(n.style?.width ?? 0)
          const h = Number(n.style?.height ?? 0)
          return (
            dropPos.x >= n.position.x &&
            dropPos.x <= n.position.x + w &&
            dropPos.y >= n.position.y &&
            dropPos.y <= n.position.y + h
          )
        })
        .sort((a, b) => (b.zIndex ?? 0) - (a.zIndex ?? 0))

      if (frames.length > 0) {
        const frameData = frames[0].data
        if (frameData.kind === 'group') {
          const container = getStepAtPath(root, frameData.path)
          if (
            container &&
            (container.type === 'sequence' ||
              container.type === 'loop' ||
              (container.type === 'parallel' && !container.forEach))
          ) {
            const idx = container.steps?.length ?? 0
            onChange(insertStepAtPath(root, frameData.path, idx, newStep))
            onSelect([...frameData.path, idx])
            return
          }
          if (container?.type === 'parallel' && container.forEach) {
            onChange(updateStepAtPath(root, frameData.path, s => ({ ...s, step: newStep })))
            onSelect([...frameData.path, PATH_FOREACH_STEP])
            return
          }
        }
      }

      // 2. Otherwise insert after the nearest step card in its parent sequence/loop
      const stepNodes = nodes.filter(n => n.type === 'stepNode')
      let bestNode: Node<WorkflowNodeData> | null = null
      let bestDist = 180
      for (const n of stepNodes) {
        const w = Number(n.style?.width ?? 220)
        const h = Number(n.style?.height ?? 74)
        const cx = n.position.x + w / 2
        const cy = n.position.y + h / 2
        const dist = Math.hypot(dropPos.x - cx, dropPos.y - cy)
        if (dist < bestDist) {
          bestDist = dist
          bestNode = n
        }
      }

      if (bestNode && bestNode.data.kind === 'step' && bestNode.data.path.length > 0) {
        const path = bestNode.data.path
        const last = path[path.length - 1]
        if (typeof last === 'number') {
          const parentPath = path.slice(0, -1)
          const insertIdx = last + 1
          onChange(insertStepAtPath(root, parentPath, insertIdx, newStep))
          onSelect([...parentPath, insertIdx])
          return
        }
      }

      // 3. Fallback: append to root sequence
      if (root.type === 'sequence') {
        const idx = root.steps?.length ?? 0
        onChange(insertStepAtPath(root, [], idx, newStep))
        onSelect([idx])
      }
    },
    [readonly, onChange, rf, nodes, root, onSelect],
  )

  // ── Search jump navigation ────────────────────────────────────────────────

  const jumpToSearchMatch = useCallback(
    (nextIdx: number) => {
      if (matchedIds.length === 0) return
      const wrapped = ((nextIdx % matchedIds.length) + matchedIds.length) % matchedIds.length
      setSearchCursor(wrapped)
      const id = matchedIds[wrapped]
      const nodeMap = buildNodeMap(root)
      const info = nodeMap.get(id)
      if (info) {
        onSelect(info.path)
        const ancestors = ancestorIdsForPath(root, info.path)
        if (ancestors.length > 0) {
          setCollapsedIds(prev => {
            const next = new Set(prev)
            for (const a of ancestors) next.delete(a)
            return next
          })
        }
      }
      window.setTimeout(() => focusNodeById(id), 40)
    },
    [matchedIds, root, onSelect, focusNodeById],
  )

  const allCollapsible = useMemo(() => collectCollapsibleIds(root), [root])
  const hasCollapsed = effectiveCollapsedIds.size > 0

  const miniMapNodeColor = useCallback((n: Node<WorkflowNodeData>) => {
    if (n.type === 'groupFrame') return 'var(--surface-3)'
    if (n.type === 'terminalNode') return 'var(--accent)'
    if (n.type === 'joinNode' || n.type === 'placeholderNode') return 'var(--border-strong)'
    if (n.data.kind === 'step') {
      const st = n.data.execution?.status
      if (st === 'running') return 'var(--info)'
      if (st === 'waiting') return 'var(--warn)'
      if (st === 'failed') return 'var(--danger)'
      if (st === 'completed') return 'var(--accent)'
      return STEP_META[n.data.step.type]?.color ?? 'var(--text-3)'
    }
    return 'var(--border-strong)'
  }, [])

  return (
    <FlowActionsContext.Provider value={flowActions}>
      <div
        ref={shellRef}
        className={`wff-canvas-shell${dragOverCanvas ? ' is-drag-over' : ''}${readonly ? ' is-readonly' : ''}`}
        onDragOver={handleDragOver}
        onDragLeave={handleDragLeave}
        onDrop={handleDrop}
      >
        <ReactFlow
          nodes={nodes}
          edges={edgesWithMarkers}
          nodeTypes={FLOW_NODE_TYPES}
          edgeTypes={FLOW_EDGE_TYPES}
          fitView
          fitViewOptions={{ padding: 0.16, maxZoom: 1.05 }}
          minZoom={0.18}
          maxZoom={1.75}
          nodesDraggable={false}
          nodesConnectable={false}
          elementsSelectable
          panOnScroll
          selectionOnDrag={false}
          onPaneClick={() => {
            setInsertPopover(null)
            if (!readonly) onSelect([])
          }}
        >
          <Background
            variant={BackgroundVariant.Dots}
            gap={20}
            size={1.2}
            color="var(--border-strong)"
          />
          {showMiniMap && (
            <MiniMap
              className="wff-minimap"
              nodeColor={miniMapNodeColor}
              maskColor="color-mix(in srgb, var(--bg) 72%, transparent)"
              pannable
              zoomable
            />
          )}
        </ReactFlow>

        {/* Top-left floating search & jump bar */}
        <div className="wff-search-bar">
          <Icon name="search" size={14} className="wff-search-icon" />
          <input
            className="wff-search-input"
            placeholder="Find step, agent, signal…"
            value={searchQuery}
            onChange={e => {
              setSearchQuery(e.target.value)
              setSearchCursor(0)
            }}
            onKeyDown={e => {
              if (e.key === 'Enter' && matchedIds.length > 0) {
                e.preventDefault()
                jumpToSearchMatch(e.shiftKey ? searchCursor - 1 : searchCursor)
              } else if (e.key === 'Escape') {
                setSearchQuery('')
              }
            }}
          />
          {searchQuery.trim() && (
            <div className="wff-search-controls">
              <span className="wff-search-count">
                {matchedIds.length > 0
                  ? `${Math.min(searchCursor + 1, matchedIds.length)}/${matchedIds.length}`
                  : '0'}
              </span>
              {matchedIds.length > 0 && (
                <>
                  <button
                    type="button"
                    className="wff-search-nav"
                    title="Previous match"
                    onClick={() => jumpToSearchMatch(searchCursor - 1)}
                  >
                    <Icon name="chevronUp" size={13} />
                  </button>
                  <button
                    type="button"
                    className="wff-search-nav"
                    title="Next match"
                    onClick={() => jumpToSearchMatch(searchCursor + 1)}
                  >
                    <Icon name="chevronDown" size={13} />
                  </button>
                </>
              )}
              <button
                type="button"
                className="wff-search-nav"
                title="Clear search"
                onClick={() => setSearchQuery('')}
              >
                <Icon name="close" size={12} />
              </button>
            </div>
          )}
        </div>

        {/* Execution legend bar (in live overlay mode) */}
        {execution && (
          <div className="wff-exec-legend" aria-label="Execution status legend">
            <span className="wff-legend-item is-completed">
              <span className="wff-legend-dot" />
              Done ({execution.counts.completed})
            </span>
            {execution.counts.running > 0 && (
              <span className="wff-legend-item is-running">
                <span className="wff-legend-dot" />
                Running ({execution.counts.running})
              </span>
            )}
            {execution.counts.waiting > 0 && (
              <span className="wff-legend-item is-waiting">
                <span className="wff-legend-dot" />
                Waiting ({execution.counts.waiting})
              </span>
            )}
            {execution.counts.failed > 0 && (
              <span className="wff-legend-item is-failed">
                <span className="wff-legend-dot" />
                Failed ({execution.counts.failed})
              </span>
            )}
            {execution.focusNodeId && (
              <button
                type="button"
                className="wff-legend-focus"
                onClick={() => focusNodeById(execution.focusNodeId!)}
                title="Center on current step"
              >
                Locate active
              </button>
            )}
          </div>
        )}

        {/* Bottom-left floating n8n-style canvas toolbar */}
        <div className="wff-toolbar" role="toolbar" aria-label="Canvas controls">
          <button
            type="button"
            className="wff-tb-btn"
            title="Zoom in"
            aria-label="Zoom in"
            onClick={() => void rf.zoomIn({ duration: 160 })}
          >
            <ToolIcon name="zoomIn" />
          </button>
          <button
            type="button"
            className="wff-tb-btn"
            title="Zoom out"
            aria-label="Zoom out"
            onClick={() => void rf.zoomOut({ duration: 160 })}
          >
            <ToolIcon name="zoomOut" />
          </button>
          <button
            type="button"
            className="wff-tb-btn"
            title="Fit view"
            aria-label="Fit view"
            onClick={() => void rf.fitView({ padding: 0.16, maxZoom: 1.05, duration: 220 })}
          >
            <ToolIcon name="fitView" />
          </button>
          <span className="wff-tb-sep" />
          <button
            type="button"
            className={`wff-tb-btn wff-tb-labeled${direction === 'LR' ? ' active' : ''}`}
            title={direction === 'LR' ? 'Switch to Top-to-Bottom layout' : 'Switch to Left-to-Right layout'}
            aria-label="Toggle layout direction"
            onClick={() => setDirection(d => (d === 'LR' ? 'TB' : 'LR'))}
          >
            <ToolIcon name={direction === 'LR' ? 'dirLR' : 'dirTB'} />
            <span>{direction}</span>
          </button>
          {allCollapsible.size > 0 && (
            <>
              <span className="wff-tb-sep" />
              <button
                type="button"
                className="wff-tb-btn"
                title={hasCollapsed ? 'Expand all groups' : 'Collapse all groups'}
                aria-label={hasCollapsed ? 'Expand all groups' : 'Collapse all groups'}
                onClick={() => {
                  const nextCollapsed = hasCollapsed ? new Set<string>() : new Set(allCollapsible)
                  setCollapsedIds(nextCollapsed)
                  setUserToggledIds(new Set(allCollapsible))
                }}
              >
                <ToolIcon name={hasCollapsed ? 'expandAll' : 'collapseAll'} />
              </button>
            </>
          )}
          <button
            type="button"
            className={`wff-tb-btn${showMiniMap ? ' active' : ''}`}
            title={showMiniMap ? 'Hide minimap' : 'Show minimap'}
            aria-label="Toggle minimap"
            onClick={() => setShowMiniMap(s => !s)}
          >
            <ToolIcon name="minimap" />
          </button>
        </div>

        {/* Add Step command popover */}
        {insertPopover && !readonly && (
          <AddStepPopover
            anchor={insertPopover.anchor}
            onPick={type => applyInsert(insertPopover.target, type)}
            onClose={() => setInsertPopover(null)}
          />
        )}
      </div>
    </FlowActionsContext.Provider>
  )
}
