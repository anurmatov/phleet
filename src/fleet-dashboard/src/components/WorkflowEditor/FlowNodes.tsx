import { memo, useEffect } from 'react'
import { Handle, Position, useUpdateNodeInternals, type NodeProps } from '@xyflow/react'
import { STEP_META } from './editorTypes.ts'
import type {
  GroupFrameNodeData,
  JoinNodeData,
  PlaceholderNodeData,
  StepFlowNodeData,
  TerminalNodeData,
  WorkflowFlowNode,
} from './treeToFlow.ts'
import { getStepSummary } from './treeUtils.ts'
import type { NodeExecutionInfo } from './executionOverlay.ts'
import { StepIcon, ToolIcon } from './StepIcons.tsx'
import { useFlowActions } from './FlowContext.tsx'
import Icon from '../Icon.tsx'

function ExecutionPill({ exec }: { exec?: NodeExecutionInfo }) {
  if (!exec || exec.status === 'pending') return null
  const label =
    exec.status === 'running'
      ? 'running'
      : exec.status === 'waiting'
        ? 'waiting'
        : exec.status === 'failed'
          ? 'failed'
          : exec.attempts > 1
            ? `done ×${exec.attempts}`
            : 'done'
  return (
    <span className={`wff-exec-pill wff-exec-${exec.status}`} title={exec.failureMessage ?? label}>
      <span className="wff-exec-dot" />
      <span>{label}</span>
    </span>
  )
}

function AllHandles() {
  return (
    <>
      <Handle type="target" position={Position.Left} id="left" className="wff-handle" />
      <Handle type="source" position={Position.Left} id="left" className="wff-handle" />
      <Handle type="target" position={Position.Right} id="right" className="wff-handle" />
      <Handle type="source" position={Position.Right} id="right" className="wff-handle" />
      <Handle type="target" position={Position.Top} id="top" className="wff-handle" />
      <Handle type="source" position={Position.Top} id="top" className="wff-handle" />
      <Handle type="target" position={Position.Bottom} id="bottom" className="wff-handle" />
      <Handle type="source" position={Position.Bottom} id="bottom" className="wff-handle" />
    </>
  )
}

function cardSummary({ step, previewSummary }: StepFlowNodeData, detail: string) {
  switch (step.type) {
    case 'delegate':
    case 'delegate_with_escalation': {
      const agent = previewSummary?.replace(/^→ /, '') ?? step.target
      return agent ? `Ask ${agent} to run the task` : 'Choose an agent'
    }
    case 'wait_for_signal': return `Wait for ${detail.replace(/^signal: /, '')}`
    case 'signal_workflow': return `Send ${detail.replace(/^emit: /, '')}`
    case 'branch': return `Route by ${detail}`
    case 'sleep': return `Pause for ${detail}`
    case 'child_workflow': return `Run ${detail} and wait`
    case 'fire_and_forget':
    case 'cross_namespace_start': return `Start ${detail}`
    case 'set_variable': return `Set ${detail}`
    case 'set_attribute': return `Update ${detail}`
    case 'noop': return 'Continue without changes'
    default: return detail
  }
}

export const StepFlowNode = memo(function StepFlowNode({ id, data }: NodeProps<WorkflowFlowNode>) {
  const d = data as StepFlowNodeData
  const refresh = useUpdateNodeInternals()
  useEffect(() => { refresh(id) }, [id, refresh, d.direction, d.ports?.length])
  const actions = useFlowActions()
  const meta = STEP_META[d.step.type] ?? {
    label: d.step.type,
    color: 'var(--text-2)',
    icon: 'noop' as const,
  }
  const title = d.step.name?.trim() || meta.label
  const detail = d.previewSummary ?? getStepSummary(d.step)
  const summary = cardSummary(d, detail)
  const execStatus = d.execution?.status

  const cls = [
    'wff-card',
    d.selected ? 'is-selected' : '',
    d.hasBlockingError ? 'has-error' : d.errors.length > 0 ? 'has-warning' : '',
    d.searchMatch ? 'is-search-match' : '',
    d.searchDimmed ? 'is-search-dimmed' : '',
    execStatus ? `is-exec-${execStatus}` : '',
    d.step.type === 'wait_for_signal' ? 'is-gate' : '',
    d.step.type === 'branch' ? 'is-branch' : '',
  ]
    .filter(Boolean)
    .join(' ')

  return (
    <div
      tabIndex={-1}
      className={cls}
      style={{ '--step-color': meta.color } as React.CSSProperties}
      onClick={e => {
        e.stopPropagation()
        e.currentTarget.focus({ preventScroll: true })
        actions.onSelectPath(d.path)
      }}
      data-step-type={d.step.type}
      data-step-name={d.step.name ?? ''}
    >
      <AllHandles />

      <div className="wff-card-heading">
        <StepIcon kind={meta.icon} size={15} />
        {meta.category} · {meta.label}
      </div>

      {/* Main body */}
      <div className="wff-card-body">
        <div className="wff-card-top">
          <span className="wff-card-title" title={title}>{title}</span>
          {d.errors.length > 0 && (
            <span
              className={`wff-err-badge${d.hasBlockingError ? ' blocking' : ' warning'}`}
              title={d.errors.map(e => e.message).join('\n')}
            >
              !
            </span>
          )}
          {d.collapsible && d.step._id && (
            <button
              type="button"
              className="wff-collapse-btn nodrag nopan"
              title={d.collapsed ? `Expand (${d.childCount} nested)` : 'Collapse'}
              aria-label={d.collapsed ? 'Expand step' : 'Collapse step'}
              onClick={e => {
                e.stopPropagation()
                actions.onToggleCollapse(d.step._id!)
              }}
            >
              {d.collapsed ? `▸ ${d.childCount}` : '▾'}
            </button>
          )}
        </div>
        <div className="wff-card-sub">
          {summary && <span className="wff-card-summary" title={summary}>{summary}</span>}
        </div>
      </div>

      {d.ports && (
        <div className={`wff-ports wff-ports-${d.direction}`}>
          {d.ports.map((label, index) => (
            <div key={index} className="wff-port">
              <span title={label}>{label}</span>
              <Handle type="source" aria-label={label} id={`case-${index}`} position={d.direction === 'LR' ? Position.Right : Position.Bottom} />
            </div>
          ))}
        </div>
      )}
      {/* Execution overlay pill */}
      <ExecutionPill exec={d.execution} />

      {/* Floating quick actions on hover/select in edit mode */}
      {!d.readonly && d.path.length > 0 && (
        <div className="wff-card-actions nodrag nopan" onClick={e => e.stopPropagation()}>
          {d.canMoveUp && (
            <button
              type="button"
              className="wff-act-btn"
              title="Move earlier"
              aria-label="Move step earlier"
              onClick={() => actions.onMovePath(d.path, -1)}
            >
              <Icon name={d.direction === 'LR' ? 'chevronLeft' : 'chevronUp'} size={13} />
            </button>
          )}
          {d.canMoveDown && (
            <button
              type="button"
              className="wff-act-btn"
              title="Move later"
              aria-label="Move step later"
              onClick={() => actions.onMovePath(d.path, 1)}
            >
              <Icon name={d.direction === 'LR' ? 'chevronRight' : 'chevronDown'} size={13} />
            </button>
          )}
          <button
            type="button"
            className="wff-act-btn"
            title="Duplicate step"
            aria-label="Duplicate step"
            onClick={() => actions.onDuplicatePath(d.path)}
          >
            <ToolIcon name="duplicate" size={13} />
          </button>
          <button
            type="button"
            className="wff-act-btn"
            title="Wrap in Loop"
            aria-label="Wrap in loop"
            onClick={() => actions.onWrapPath(d.path, 'loop')}
          >
            <StepIcon kind="loop" size={13} />
          </button>
          {d.canDelete && (
            <button
              type="button"
              className="wff-act-btn wff-act-danger"
              title="Delete step"
              aria-label="Delete step"
              onClick={() => actions.onDeletePath(d.path)}
            >
              <Icon name="trash" size={13} />
            </button>
          )}
        </div>
      )}
    </div>
  )
})

export const GroupFrameNode = memo(function GroupFrameNode({ data }: NodeProps<WorkflowFlowNode>) {
  const d = data as GroupFrameNodeData
  const actions = useFlowActions()
  const meta = STEP_META[d.step.type] ?? { label: d.step.type, color: 'var(--purple)', icon: 'sequence' as const }
  const summary = d.previewSummary ?? getStepSummary(d.step)
  const title = d.step.name?.trim() || meta.label
  const execStatus = d.execution?.status

  const cls = [
    'wff-frame',
    `wff-frame-${d.step.type}`,
    d.selected ? 'is-selected' : '',
    d.hasBlockingError ? 'has-error' : '',
    d.searchMatch ? 'is-search-match' : '',
    execStatus ? `is-exec-${execStatus}` : '',
  ]
    .filter(Boolean)
    .join(' ')

  return (
    <div
      className={cls}
      style={{
        width: d.frameWidth,
        height: d.frameHeight,
        '--step-color': meta.color,
      } as React.CSSProperties}
      data-step-type={d.step.type}
    >
      <div
        tabIndex={-1}
        className="wff-frame-header nodrag nopan"
        onClick={e => {
          e.stopPropagation()
          e.currentTarget.focus({ preventScroll: true })
          actions.onSelectPath(d.path)
        }}
      >
        <span className="wff-frame-icon">
          <StepIcon kind={meta.icon} size={13} />
        </span>
        <span className="wff-frame-title" title={title}>{title}</span>
        {summary && d.step.type !== 'sequence' && <span className="wff-frame-summary">{summary}</span>}
        <ExecutionPill exec={d.execution} />
        {d.errors.length > 0 && (
          <span
            className={`wff-err-badge${d.hasBlockingError ? ' blocking' : ' warning'}`}
            title={d.errors.map(e => e.message).join('\n')}
          >
            !
          </span>
        )}
        <div className="wff-frame-tools">
          {d.step._id && d.path.length > 0 && (
            <button
              type="button"
              className="wff-frame-btn"
              title="Collapse group"
              aria-label="Collapse group"
              onClick={e => {
                e.stopPropagation()
                actions.onToggleCollapse(d.step._id!)
              }}
            >
              ▾
            </button>
          )}
          {!d.readonly && d.canDelete && (
            <button
              type="button"
              className="wff-frame-btn wff-act-danger"
              title="Delete container"
              aria-label="Delete container"
              onClick={e => {
                e.stopPropagation()
                actions.onDeletePath(d.path)
              }}
            >
              <Icon name="trash" size={12} />
            </button>
          )}
        </div>
      </div>
    </div>
  )
})

export const TerminalFlowNode = memo(function TerminalFlowNode({ data }: NodeProps<WorkflowFlowNode>) {
  const d = data as TerminalNodeData
  const { onSelectStart } = useFlowActions()
  const execStatus = d.execution?.status
  const cls = [
    'wff-terminal',
    `wff-terminal-${d.terminalKind}`,
    d.inspectable ? 'is-inspectable nodrag nopan' : '',
    d.selected ? 'is-selected' : '',
    execStatus ? `is-exec-${execStatus}` : '',
  ]
    .filter(Boolean)
    .join(' ')

  const contents = (
    <>
      <AllHandles />
      <span className="wff-terminal-icon">
        <Icon name={d.terminalKind === 'start' ? 'play' : execStatus === 'failed' ? 'cancel' : 'check'} size={13} />
      </span>
      <span className="wff-terminal-label">{d.label}</span>
    </>
  )
  return d.inspectable ? (
    <button type="button" className={cls} aria-pressed={d.selected} onClick={e => {
      e.stopPropagation()
      onSelectStart?.()
    }}>
      {contents}
    </button>
  ) : <div className={cls}>{contents}</div>
})

export const JoinFlowNode = memo(function JoinFlowNode({ data }: NodeProps<WorkflowFlowNode>) {
  const d = data as JoinNodeData
  return (
    <div className={`wff-join wff-join-${d.variant}`}>
      <AllHandles />
    </div>
  )
})

export const PlaceholderFlowNode = memo(function PlaceholderFlowNode({ data }: NodeProps<WorkflowFlowNode>) {
  const d = data as PlaceholderNodeData
  const actions = useFlowActions()
  const target = d.insertTarget
  if (!target) return <div className="wff-placeholder"><AllHandles />{d.label}</div>
  return (
    <button
      type="button"
      className="wff-placeholder nodrag nopan"
      aria-label={d.label === '+' ? 'Append to sequence' : d.label}
      onClick={e => {
        e.stopPropagation()
        actions.onOpenInsert(target, { x: e.clientX, y: e.clientY })
      }}
    >
      <AllHandles />
      <span>{d.label}</span>
    </button>
  )
})

export const FLOW_NODE_TYPES = {
  stepNode: StepFlowNode,
  groupFrame: GroupFrameNode,
  terminalNode: TerminalFlowNode,
  joinNode: JoinFlowNode,
  placeholderNode: PlaceholderFlowNode,
}
