import { memo } from 'react'
import {
  BaseEdge,
  EdgeLabelRenderer,
  getSmoothStepPath,
  type EdgeProps,
} from '@xyflow/react'
import type { WorkflowEdgeData, WorkflowFlowEdge } from './treeToFlow.ts'
import { useFlowActions } from './FlowContext.tsx'

export const InsertableEdge = memo(function InsertableEdge(props: EdgeProps<WorkflowFlowEdge>) {
  const {
    id,
    sourceX,
    sourceY,
    targetX,
    targetY,
    sourcePosition,
    targetPosition,
    data,
    markerEnd,
  } = props
  const actions = useFlowActions()
  const d = (data ?? { readonly: true, direction: 'LR' }) as WorkflowEdgeData

  let edgePath: string
  let labelX: number
  let labelY: number

  if (d.tone === 'loop') {
    // Route loop-back arc cleanly along the outer bottom (LR) or outer right (TB) edge of the loop frame
    const clearance = d.loopArcOffset ?? 36
    if (d.direction === 'LR') {
      const arcY = Math.max(sourceY, targetY) + clearance
      const r = 14
      const sx = sourceX
      const tx = targetX
      const dir = sx >= tx ? -1 : 1
      edgePath = [
        `M ${sx} ${sourceY}`,
        `L ${sx} ${arcY - r}`,
        `Q ${sx} ${arcY} ${sx + dir * r} ${arcY}`,
        `L ${tx - dir * r} ${arcY}`,
        `Q ${tx} ${arcY} ${tx} ${arcY - r}`,
        `L ${tx} ${targetY}`,
      ].join(' ')
      labelX = (sx + tx) / 2
      labelY = arcY
    } else {
      const arcX = Math.max(sourceX, targetX) + clearance
      const r = 14
      const sy = sourceY
      const ty = targetY
      const dir = sy >= ty ? -1 : 1
      edgePath = [
        `M ${sourceX} ${sy}`,
        `L ${arcX - r} ${sy}`,
        `Q ${arcX} ${sy} ${arcX} ${sy + dir * r}`,
        `L ${arcX} ${ty - dir * r}`,
        `Q ${arcX} ${ty} ${arcX - r} ${ty}`,
        `L ${targetX} ${ty}`,
      ].join(' ')
      labelX = arcX
      labelY = (sy + ty) / 2
    }
  } else if (d.labelNearTarget) {
    // Separate the curves at the named ports; reserve a straight segment for each label.
    if (d.direction === 'LR') {
      labelX = targetX - 91
      labelY = targetY
      const bend = targetX - 150
      edgePath = `M ${sourceX} ${sourceY} C ${sourceX + 40} ${sourceY}, ${bend - 40} ${targetY}, ${bend} ${targetY} H ${targetX}`
    } else {
      labelX = targetX
      labelY = targetY - (d.laneInset ?? 0) - 32
      const bend = labelY - 20
      edgePath = `M ${sourceX} ${sourceY} C ${sourceX} ${sourceY + 32}, ${targetX} ${bend - 32}, ${targetX} ${bend} V ${targetY}`
    }
  } else {
    const [path, lx, ly] = getSmoothStepPath({
      sourceX, sourceY, sourcePosition, targetX, targetY, targetPosition,
      borderRadius: 14,
      offset: 22,
    })
    edgePath = path
    labelX = lx
    labelY = ly
  }

  const toneClass = d.tone ? `wff-edge-${d.tone}` : 'wff-edge-default'
  const showInsert = !d.readonly && Boolean(d.insertTarget)

  return (
    <>
      <BaseEdge
        id={id}
        path={edgePath}
        markerEnd={markerEnd}
        className={[
          'wff-edge-path',
          toneClass,
          d.dashed ? 'is-dashed' : '',
          d.executionActive ? 'is-exec-active' : '',
        ]
          .filter(Boolean)
          .join(' ')}
      />
      {(d.label || showInsert) && (
        <EdgeLabelRenderer>
          <div
            className="wff-edge-overlay nodrag nopan"
            style={{
              transform: `translate(-50%, -50%) translate(${labelX}px, ${labelY}px)`,
            }}
          >
            {d.label && (
              <span className={`wff-edge-pill ${toneClass}`} title={d.label}>
                {d.label}
              </span>
            )}
            {showInsert && d.insertTarget && (
              <button
                type="button"
                className="wff-edge-add-btn"
                title="Insert step here"
                aria-label={d.label ? `Insert step on ${d.label}` : 'Insert step here'}
                onClick={e => {
                  e.stopPropagation()
                  actions.onOpenInsert(d.insertTarget!, { x: e.clientX, y: e.clientY })
                }}
              >
                +
              </button>
            )}
          </div>
        </EdgeLabelRenderer>
      )}
    </>
  )
})

export const FLOW_EDGE_TYPES = {
  insertable: InsertableEdge,
}
