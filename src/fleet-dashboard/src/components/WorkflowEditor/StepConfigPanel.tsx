import { useState, useRef, useEffect } from 'react'
import {
  PATH_DEFAULT,
  PATH_FOREACH_STEP,
  PATH_NOTIFY_STEP,
  STEP_COLORS,
  STEP_META,
  STEP_TYPES,
  type AnyStep,
  type StepPath,
  type StepType,
} from './editorTypes.ts'
import {
  ensureIds,
  getStepAtPath,
  kvRowsToPayload,
  kvRowsToRecord,
  payloadToKvRows,
  recordToKvRows,
  removeBranchCase,
  renameBranchCase,
  setParallelForEach,
  updateBranchCase,
  updateStepAtPath,
} from './treeUtils.ts'
import { makeStep } from './stepDefaults.ts'
import KeyValueEditor from './KeyValueEditor.tsx'
import { apiGet } from '../../utils'
import { agentNamesFromList } from '../../agentList.ts'
import { parseSchema, SchemaField, WorkflowTypeSelector, convertFieldValue } from './schemaUtils.tsx'
import type { SchemaProperty } from './schemaUtils.tsx'
import type { AgentState, WorkflowTypeInfo } from '../../types.ts'
import { StepIcon, ToolIcon } from './StepIcons.tsx'
import Icon from '../Icon.tsx'
import { useDefinitionExists } from '../../hooks/useDefinitionExists.ts'

function toFormValue(value: unknown, prop: SchemaProperty): string | boolean {
  if (value === undefined || value === null) return prop.type === 'boolean' ? false : ''
  if (prop.type === 'boolean') return typeof value === 'boolean' ? value : value === 'true'
  if (prop.type === 'array' && Array.isArray(value)) return value.join(', ')
  return String(value)
}

const DEFAULT_AGENT_CHIPS: string[] = []
const DEFAULT_ATTRIBUTE_NAMES = ['IssueNumber', 'PrNumber', 'Phase', 'Repo', 'GateRef', 'ReviewRef', 'ReviewScrub', 'DocPrs', 'ReviewDate', 'PositionId']

interface StepConfigPanelProps {
  root: AnyStep
  selectedPath: StepPath
  onChange: (newRoot: AnyStep) => void
  onSelect?: (path: StepPath) => void
  onDelete?: (path: StepPath) => void
  onDuplicate?: (path: StepPath) => void
  onWrap?: (path: StepPath, container: 'loop' | 'branch' | 'parallel') => void
  workflowTypes?: WorkflowTypeInfo[]
}

function formatSegmentLabel(seg: number | string): string {
  if (typeof seg === 'number') return `#${seg + 1}`
  if (seg === PATH_DEFAULT) return 'default'
  if (seg === PATH_FOREACH_STEP) return 'forEach.step'
  if (seg === PATH_NOTIFY_STEP) return 'notifyStep'
  return seg
}

export default function StepConfigPanel({
  root,
  selectedPath,
  onChange,
  onSelect,
  onDelete,
  onDuplicate,
  onWrap,
  workflowTypes = [],
}: StepConfigPanelProps) {
  const [advanced, setAdvanced] = useState(false)
  const [agentNames, setAgentNames] = useState<string[]>(DEFAULT_AGENT_CHIPS)
  const [attributeNames, setAttributeNames] = useState<string[]>(DEFAULT_ATTRIBUTE_NAMES)

  useEffect(() => {
    apiGet<unknown>('/api/agents')
      .then(list => {
        const names = agentNamesFromList(list)
        if (names.length > 0) setAgentNames(names)
      })
      .catch(() => {})
    apiGet<string[]>('/api/search-attributes')
      .then((data: string[]) => {
        if (Array.isArray(data) && data.length > 0) setAttributeNames(data)
      })
      .catch(() => {})
  }, [])

  const step = getStepAtPath(root, selectedPath)
  if (!step) {
    return (
      <div className="wfe-config-empty">
        Click any step or group on the canvas to inspect and edit its settings.
      </div>
    )
  }

  const meta = STEP_META[step.type]

  function updateStep(updater: (s: AnyStep) => AnyStep) {
    onChange(updateStepAtPath(root, selectedPath, updater))
  }

  function setField<K extends keyof AnyStep>(key: K, value: AnyStep[K]) {
    updateStep(s => {
      if (value === undefined) {
        const next = { ...s }
        delete next[key]
        return next
      }
      return { ...s, [key]: value }
    })
  }

  const minimalAgents: AgentState[] = agentNames.map(name => ({
    agentName: name,
    displayName: null,
    shortName: null,
    model: null,
    role: null,
    currentTask: null,
    currentTaskId: null,
    reportedStatus: 'unknown',
    effectiveStatus: 'running',
    lastSeen: '',
    version: null,
    queuedCount: 0,
    queuedMessages: null,
    backgroundTasks: null,
    journal: null,
    containerName: null,
    containerStartedAt: null,
    hostPort: null,
  }))

  const isRoot = selectedPath.length === 0
  const canDuplicate = !isRoot && typeof selectedPath[selectedPath.length - 1] === 'number'

  return (
    <div className="wfe-config-panel" data-advanced={advanced}>
      {/* Breadcrumb trail for nested slots */}
      {selectedPath.length > 0 && onSelect && (
        <div className="wfe-breadcrumb" aria-label="Step path">
          <button type="button" className="wfe-crumb" onClick={() => onSelect([])}>root</button>
          {selectedPath.map((seg, i) => {
            const subPath = selectedPath.slice(0, i + 1)
            const isLast = i === selectedPath.length - 1
            return (
              <span key={i} className="wfe-crumb-pair">
                <span className="wfe-crumb-sep">›</span>
                {isLast ? (
                  <span className="wfe-crumb current">{formatSegmentLabel(seg)}</span>
                ) : (
                  <button type="button" className="wfe-crumb" onClick={() => onSelect(subPath)}>
                    {formatSegmentLabel(seg)}
                  </button>
                )}
              </span>
            )
          })}
        </div>
      )}

      {/* Header */}
      <div className="wfe-config-header">
        <div className="wfe-config-title">
          {meta && (
            <span className="wfe-config-icon" style={{ color: meta.color }}>
              <StepIcon kind={meta.icon} size={16} />
            </span>
          )}
          <div>
            <div className="wfe-config-type" style={{ color: STEP_COLORS[step.type] ?? 'var(--text-2)' }}>
              {meta?.label ?? step.type}
            </div>
            <div className="wfe-config-type-raw">{step.type}</div>
          </div>
        </div>

        {!isRoot && (onDuplicate || onWrap || onDelete) && (
          <div className="wfe-config-quick">
            {canDuplicate && onDuplicate && (
              <button
                type="button"
                className="wfe-btn-sm"
                title="Duplicate step"
                onClick={() => onDuplicate(selectedPath)}
              >
                <ToolIcon name="duplicate" size={13} />
              </button>
            )}
            {onWrap && (
              <button
                type="button"
                className="wfe-btn-sm"
                title="Wrap in Loop"
                onClick={() => onWrap(selectedPath, 'loop')}
              >
                <StepIcon kind="loop" size={13} />
              </button>
            )}
            {onDelete && (
              <button
                type="button"
                className="wfe-btn-sm wfe-btn-danger"
                title="Delete step"
                onClick={() => onDelete(selectedPath)}
              >
                <Icon name="trash" size={13} />
              </button>
            )}
          </div>
        )}
      </div>

      <button className="wfe-btn-sm wfe-advanced-toggle" aria-expanded={advanced}
        onClick={() => setAdvanced(!advanced)}>Advanced {advanced ? '▴' : '▾'}</button>

      {/* Common fields */}
      <CommonFields step={step} setField={setField} />

      {/* Type-specific fields */}
      {(step.type === 'delegate' || step.type === 'delegate_with_escalation') && (
        <DelegateFields step={step} setField={setField} agentNames={agentNames} />
      )}
      {step.type === 'wait_for_signal' && (
        <WaitForSignalFields
          step={step}
          setField={setField}
          agentNames={agentNames}
          onEditNotify={onSelect ? () => onSelect([...selectedPath, PATH_NOTIFY_STEP]) : undefined}
        />
      )}
      {step.type === 'signal_workflow' && (
        <SignalWorkflowFields step={step} setField={setField} />
      )}
      {step.type === 'fail' && (
        <FailFields step={step} setField={setField} />
      )}
      {step.type === 'branch' && (
        <BranchFields step={step} path={selectedPath} root={root} onChange={onChange} onSelect={onSelect} />
      )}
      {step.type === 'loop' && (
        <LoopFields step={step} setField={setField} />
      )}
      {step.type === 'parallel' && (
        <ParallelFields
          step={step}
          setField={setField}
          setForEach={on => updateStep(s => setParallelForEach(s, on))}
          agentNames={agentNames}
          onEditTemplate={onSelect ? () => onSelect([...selectedPath, PATH_FOREACH_STEP]) : undefined}
        />
      )}
      {(step.type === 'child_workflow' || step.type === 'fire_and_forget') && (
        <ChildWorkflowFields step={step} setField={setField} workflowTypes={workflowTypes} agents={minimalAgents} />
      )}
      {step.type === 'cross_namespace_start' && (
        <CrossNamespaceFields step={step} setField={setField} workflowTypes={workflowTypes} agents={minimalAgents} />
      )}
      {step.type === 'set_variable' && (
        <SetVariableFields step={step} setField={setField} />
      )}
      {step.type === 'set_attribute' && (
        <SetAttributeFields step={step} setField={setField} attributeNames={attributeNames} />
      )}
      {step.type === 'http_request' && (
        <HttpRequestFields step={step} setField={setField} />
      )}
      {step.type === 'sleep' && (
        <SleepFields step={step} setField={setField} />
      )}
    </div>
  )
}

// ─── Common fields ───────────────────────────────────────────────────────────

interface FieldProps<T extends AnyStep = AnyStep> {
  step: T
  setField: <K extends keyof AnyStep>(k: K, v: AnyStep[K]) => void
}

function CommonFields({ step, setField }: FieldProps) {
  return (
    <div className="wfe-config-section">
      <div className="wfe-config-row">
        <label className="wfe-config-label">name</label>
        <input
          className="config-input"
          value={step.name ?? ''}
          onChange={e => setField('name', e.target.value || undefined)}
          placeholder="optional step identifier"
        />
      </div>
      <div className="wfe-config-row wfe-advanced">
        <label className="wfe-config-label">outputVar</label>
        <input
          className="config-input"
          value={step.outputVar ?? ''}
          onChange={e => setField('outputVar', e.target.value || undefined)}
          placeholder="optional vars key"
        />
      </div>
      <div className="wfe-config-row wfe-config-row-toggle wfe-advanced">
        <label className="wfe-config-label">ignoreFailure</label>
        <input
          type="checkbox"
          checked={step.ignoreFailure ?? (step.type === 'signal_workflow')}
          onChange={e => {
            if (step.type === 'signal_workflow') setField('ignoreFailure', e.target.checked)
            else setField('ignoreFailure', e.target.checked || undefined)
          }}
        />
      </div>
    </div>
  )
}

// ─── Delegate fields ──────────────────────────────────────────────────────────

interface DelegateFieldsProps extends FieldProps {
  agentNames: string[]
}

function DelegateFields({ step, setField, agentNames }: DelegateFieldsProps) {
  return (
    <div className="wfe-config-section">
      <div className="wfe-config-row">
        <label className="wfe-config-label">target *</label>
        <div>
          <input
            className="config-input"
            value={step.target ?? ''}
            onChange={e => setField('target', e.target.value)}
            placeholder="agent name or {{expr}}"
          />
          {agentNames.length > 0 && (
            <div className="wfe-agent-chips">
              {agentNames.map(a => (
                <button
                  key={a}
                  type="button"
                  className={`wfe-chip${step.target === a ? ' active' : ''}`}
                  onClick={() => setField('target', a)}
                >
                  {a}
                </button>
              ))}
            </div>
          )}
        </div>
      </div>

      <div className="wfe-config-row">
        <label className="wfe-config-label">instruction *</label>
        <ExprInput value={step.instruction ?? ''} onChange={v => setField('instruction', v)} rows={5} placeholder="task description…" />
      </div>

      <div className="wfe-config-row wfe-advanced">
        <label className="wfe-config-label">timeoutMinutes</label>
        <input
          className="config-input"
          type="number"
          value={step.timeoutMinutes ?? 30}
          onChange={e => setField('timeoutMinutes', e.target.value ? Number(e.target.value) : undefined)}
        />
      </div>
      <div className="wfe-config-row wfe-config-row-toggle wfe-advanced">
        <label className="wfe-config-label">retryOnIncomplete</label>
        <input
          type="checkbox"
          checked={step.retryOnIncomplete ?? true}
          onChange={e => setField('retryOnIncomplete', e.target.checked)}
        />
      </div>
      {(step.retryOnIncomplete ?? true) && (
        <div className="wfe-config-row wfe-advanced">
          <label className="wfe-config-label">maxIncompleteRetries</label>
          <input
            className="config-input"
            type="number"
            value={step.maxIncompleteRetries ?? 3}
            onChange={e => setField('maxIncompleteRetries', Number(e.target.value))}
          />
        </div>
      )}

      <details className="wfe-custom-args wfe-advanced" open={Boolean(step.repo || step.statusVar || step.noRedelivery)}>
        <summary>Advanced delegation options</summary>
        <div className="wfe-config-row">
          <label className="wfe-config-label">repo (owner/name)</label>
          <input
            className="config-input"
            value={step.repo ?? ''}
            onChange={e => setField('repo', e.target.value || undefined)}
            placeholder="{{input.Repo}}"
          />
        </div>
        <div className="wfe-config-row">
          <label className="wfe-config-label">statusVar</label>
          <input
            className="config-input"
            value={step.statusVar ?? ''}
            onChange={e => setField('statusVar', e.target.value || undefined)}
            placeholder="literal vars key"
          />
        </div>
        {step.type === 'delegate' && (
          <div className="wfe-config-row wfe-config-row-toggle">
            <label className="wfe-config-label">noRedelivery (at-most-once)</label>
            <input
              type="checkbox"
              checked={step.noRedelivery ?? false}
              onChange={e => setField('noRedelivery', e.target.checked || undefined)}
            />
          </div>
        )}
      </details>
    </div>
  )
}

// ─── WaitForSignal fields ─────────────────────────────────────────────────────

interface WaitForSignalFieldsProps extends FieldProps {
  agentNames: string[]
  onEditNotify?: () => void
}

function WaitForSignalFields({ step, setField, agentNames, onEditNotify }: WaitForSignalFieldsProps) {
  const hasNotify = !!step.notifyStep

  function addNotifyStep() {
    setField('notifyStep', ensureIds(makeStep('delegate')))
  }

  function removeNotifyStep() {
    setField('notifyStep', undefined)
  }

  function setNotifyField<K extends keyof AnyStep>(key: K, value: AnyStep[K]) {
    setField('notifyStep', { ...(step.notifyStep ?? makeStep('delegate')), [key]: value } as AnyStep)
  }

  return (
    <div className="wfe-config-section">
      <div className="wfe-config-row">
        <label className="wfe-config-label">signalName *</label>
        <input className="config-input" value={step.signalName ?? ''} onChange={e => setField('signalName', e.target.value)} />
      </div>
      <div className="wfe-config-row">
        <label className="wfe-config-label">phase</label>
        <input className="config-input" value={step.phase ?? ''} onChange={e => setField('phase', e.target.value || undefined)} />
      </div>
      <div className="wfe-config-row wfe-advanced">
        <label className="wfe-config-label">timeoutMinutes</label>
        <input
          className="config-input"
          type="number"
          value={step.timeoutMinutes ?? ''}
          onChange={e => setField('timeoutMinutes', e.target.value ? Number(e.target.value) : undefined)}
          placeholder="indefinite"
        />
      </div>
      <div className="wfe-config-row wfe-advanced">
        <label className="wfe-config-label">reminderIntervalMinutes</label>
        <input
          className="config-input"
          type="number"
          value={step.reminderIntervalMinutes ?? ''}
          onChange={e => setField('reminderIntervalMinutes', e.target.value ? Number(e.target.value) : undefined)}
          placeholder="optional"
        />
      </div>
      <div className="wfe-config-row wfe-advanced">
        <label className="wfe-config-label">maxReminders</label>
        <input
          className="config-input"
          type="number"
          value={step.maxReminders ?? 3}
          onChange={e => setField('maxReminders', Number(e.target.value))}
        />
      </div>
      <div className="wfe-config-row wfe-config-row-toggle wfe-advanced">
        <label className="wfe-config-label">autoCompleteOnTimeout</label>
        <input
          type="checkbox"
          checked={step.autoCompleteOnTimeout ?? false}
          onChange={e => setField('autoCompleteOnTimeout', e.target.checked || undefined)}
        />
      </div>

      <details className="wfe-custom-args wfe-advanced" open={Boolean(step.bindTo || step.bindField || step.visitVar)}>
        <summary>Correlation &amp; gate visit</summary>
        <div className="wfe-config-row">
          <label className="wfe-config-label">bindTo</label>
          <input className="config-input" value={step.bindTo ?? ''} onChange={e => setField('bindTo', e.target.value || undefined)} placeholder="optional correlation expr" />
        </div>
        <div className="wfe-config-row">
          <label className="wfe-config-label">bindField</label>
          <input className="config-input" value={step.bindField ?? ''} onChange={e => setField('bindField', e.target.value || undefined)} placeholder="blockerRef" />
        </div>
        <div className="wfe-config-row">
          <label className="wfe-config-label">visitVar</label>
          <input className="config-input" value={step.visitVar ?? ''} onChange={e => setField('visitVar', e.target.value || undefined)} placeholder="literal vars key" />
        </div>
      </details>

      <div className="wfe-config-row wfe-config-row-toggle wfe-advanced" style={{ marginTop: 10 }}>
        <label className="wfe-config-label">notifyStep</label>
        <div style={{ display: 'flex', gap: 4 }}>
          {hasNotify && onEditNotify && (
            <button type="button" className="wfe-btn-sm" onClick={onEditNotify}>Focus →</button>
          )}
          {hasNotify
            ? <button type="button" className="wfe-btn-sm" onClick={removeNotifyStep}>Remove</button>
            : <button type="button" className="wfe-btn-sm" onClick={addNotifyStep}>Add</button>
          }
        </div>
      </div>
      {hasNotify && step.notifyStep && (
        <div className="wfe-notify-step-section wfe-advanced">
          <div className="wfe-config-sublabel">notifyStep config</div>
          <DelegateFields step={step.notifyStep} setField={setNotifyField} agentNames={agentNames} />
        </div>
      )}
    </div>
  )
}

// ─── SignalWorkflow fields ────────────────────────────────────────────────────

function SignalWorkflowFields({ step, setField }: FieldProps) {
  const payloadRows = payloadToKvRows(step.payload)

  return (
    <div className="wfe-config-section">
      <div className="wfe-config-row">
        <label className="wfe-config-label">workflowId *</label>
        <ExprInput
          value={step.workflowId ?? ''}
          onChange={v => setField('workflowId', v)}
          placeholder="{{input.WaiterWorkflowId | default: ''}}"
        />
      </div>
      <div className="wfe-config-row">
        <label className="wfe-config-label">signalName *</label>
        <input
          className="config-input"
          value={step.signalName ?? ''}
          onChange={e => setField('signalName', e.target.value)}
          placeholder="blocker-resolved"
        />
      </div>
      <div className="wfe-config-row wfe-advanced">
        <label className="wfe-config-label">payload</label>
        <KeyValueEditor
          rows={payloadRows}
          keyPlaceholder="field"
          valuePlaceholder="value or {{expr}}"
          onChange={rows => setField('payload', kvRowsToPayload(rows, step.payload))}
        />
      </div>
    </div>
  )
}

// ─── Fail fields ──────────────────────────────────────────────────────────────

function FailFields({ step, setField }: FieldProps) {
  return (
    <div className="wfe-config-section">
      <div className="wfe-config-row">
        <label className="wfe-config-label">message *</label>
        <ExprInput
          value={step.message ?? ''}
          onChange={v => setField('message', v)}
          rows={3}
          placeholder="Non-retryable failure reason (supports {{expr}})"
        />
      </div>
    </div>
  )
}

// ─── Branch fields ────────────────────────────────────────────────────────────

interface BranchFieldsProps {
  step: AnyStep
  path: StepPath
  root: AnyStep
  onChange: (newRoot: AnyStep) => void
  onSelect?: (path: StepPath) => void
}

function BranchFields({ step, path, root, onChange, onSelect }: BranchFieldsProps) {
  const cases = step.cases ?? {}
  const [editingKey, setEditingKey] = useState<Record<string, string>>({})

  function setOn(val: string) {
    onChange(updateStepAtPath(root, path, s => ({ ...s, on: val })))
  }

  function addCase() {
    let n = Object.keys(cases).length + 1
    let key = `case${n}`
    while (key in cases) key = `case${++n}`
    onChange(updateBranchCase(root, path, key, ensureIds(makeStep('break'))))
  }

  function removeCase(key: string) {
    onChange(removeBranchCase(root, path, key))
  }

  function setCaseStepType(key: string, stepType: string) {
    const newStep = ensureIds(makeStep(stepType as StepType))
    onChange(updateBranchCase(root, path, key, newStep))
  }

  function renameKey(oldKey: string, newKey: string) {
    const trimmed = newKey.trim()
    if (trimmed && trimmed !== oldKey && !cases[trimmed]) {
      onChange(renameBranchCase(root, path, oldKey, trimmed))
      setEditingKey(prev => {
        const next = { ...prev }
        delete next[oldKey]
        return next
      })
    }
  }

  const defaultCase = step.default

  function setDefaultStepType(stepType: string) {
    const newStep = ensureIds(makeStep(stepType as StepType))
    onChange(updateStepAtPath(root, path, s => ({ ...s, default: newStep })))
  }

  function clearDefault() {
    onChange(
      updateStepAtPath(root, path, s => {
        const next = { ...s }
        delete next.default
        return next
      }),
    )
  }

  return (
    <div className="wfe-config-section">
      <div className="wfe-config-row wfe-advanced">
        <label className="wfe-config-label">on *</label>
        <ExprInput value={step.on ?? ''} onChange={setOn} placeholder="{{vars.result}}" />
      </div>
      <div className="wfe-config-label" style={{ marginBottom: 6 }}>Cases</div>
      <div className="wfe-branch-cases">
        {Object.entries(cases).map(([key, val]) => (
          <div key={key} className="wfe-branch-case">
            <div className="wfe-branch-case-row">
              <input
                className="config-input wfe-branch-key"
                value={editingKey[key] ?? key}
                onChange={e => setEditingKey(prev => ({ ...prev, [key]: e.target.value }))}
                onBlur={e => renameKey(key, e.target.value)}
                placeholder="case value"
              />
              {onSelect && (
                <button
                  type="button"
                  className="wfe-btn-sm wfe-branch-jump"
                  title={`Edit "${key}" step`}
                  onClick={() => onSelect([...path, key])}
                >
                  Edit →
                </button>
              )}
              <button type="button" className="wfe-kv-remove" onClick={() => removeCase(key)} title="Remove case">✕</button>
            </div>
            <select
              className="config-input wfe-branch-step-sel"
              value={val.type}
              onChange={e => setCaseStepType(key, e.target.value)}
            >
              {STEP_TYPES.map(t => <option key={t} value={t}>{t}</option>)}
            </select>
          </div>
        ))}
        <button type="button" className="wfe-add-btn" onClick={addCase}>+ Add case</button>
      </div>

      <div className="wfe-config-label" style={{ marginBottom: 6, marginTop: 12 }}>Default case</div>
      <div className="wfe-branch-cases">
        {defaultCase !== undefined ? (
          <div className="wfe-branch-case">
            <div className="wfe-branch-case-row">
              <span className="wfe-branch-key-label">default</span>
              {onSelect && (
                <button
                  type="button"
                  className="wfe-btn-sm wfe-branch-jump"
                  title="Edit default step"
                  onClick={() => onSelect([...path, PATH_DEFAULT])}
                >
                  Edit →
                </button>
              )}
              <button type="button" className="wfe-kv-remove" onClick={clearDefault} title="Remove default">✕</button>
            </div>
            <select
              className="config-input wfe-branch-step-sel"
              value={defaultCase.type}
              onChange={e => setDefaultStepType(e.target.value)}
            >
              {STEP_TYPES.map(t => <option key={t} value={t}>{t}</option>)}
            </select>
          </div>
        ) : (
          <button type="button" className="wfe-add-btn" onClick={() => setDefaultStepType('noop')}>+ Add default case</button>
        )}
      </div>
    </div>
  )
}

// ─── Loop fields ──────────────────────────────────────────────────────────────

function LoopFields({ step, setField }: FieldProps) {
  return (
    <div className="wfe-config-section">
      <div className="wfe-config-row">
        <label className="wfe-config-label">maxIterations</label>
        <input
          className="config-input"
          type="number"
          min={1}
          value={step.maxIterations ?? 5}
          onChange={e => setField('maxIterations', Number(e.target.value))}
        />
      </div>
    </div>
  )
}

// ─── Parallel fields ──────────────────────────────────────────────────────────

interface ParallelFieldsProps extends FieldProps {
  /** Switches static/forEach mode as one edit (several setField calls would each start from the old step). */
  setForEach: (on: boolean) => void
  agentNames: string[]
  onEditTemplate?: () => void
}

function ParallelFields({ step, setField, setForEach, agentNames, onEditTemplate }: ParallelFieldsProps) {
  const isForEach = Boolean(step.forEach !== undefined && step.forEach !== '') || Boolean(step.itemVar)

  function setTemplateStepType(type: string) {
    if (!type) return
    setField('step', ensureIds(makeStep(type as StepType)))
  }

  function setTemplateField<K extends keyof AnyStep>(key: K, value: AnyStep[K]) {
    setField('step', { ...(step.step ?? makeStep('delegate')), [key]: value } as AnyStep)
  }

  return (
    <div className="wfe-config-section">
      <div className="wfe-config-row wfe-config-row-toggle">
        <label className="wfe-config-label">forEach mode</label>
        <input
          type="checkbox"
          checked={isForEach}
          onChange={e => setForEach(e.target.checked)}
        />
      </div>
      {isForEach && (
        <>
          <div className="wfe-config-row wfe-advanced">
            <label className="wfe-config-label">forEach *</label>
            <ExprInput value={step.forEach ?? ''} onChange={v => setField('forEach', v)} placeholder="{{vars.items}}" />
          </div>
          <div className="wfe-config-row">
            <label className="wfe-config-label">itemVar *</label>
            <input className="config-input" value={step.itemVar ?? ''} onChange={e => setField('itemVar', e.target.value)} placeholder="item" />
          </div>
          <div className="wfe-config-row">
            <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', marginBottom: 4 }}>
              <label className="wfe-config-label" style={{ marginBottom: 0 }}>step type *</label>
              {step.step && onEditTemplate && (
                <button type="button" className="wfe-btn-sm" onClick={onEditTemplate}>Edit on canvas →</button>
              )}
            </div>
            <select className="config-input" value={step.step?.type ?? ''} onChange={e => setTemplateStepType(e.target.value)}>
              <option value="">— select —</option>
              {STEP_TYPES.map(t => <option key={t} value={t}>{t}</option>)}
            </select>
          </div>
          {step.step && (step.step.type === 'delegate' || step.step.type === 'delegate_with_escalation') && (
            <div className="wfe-notify-step-section wfe-advanced">
              <div className="wfe-config-sublabel">template step config</div>
              <DelegateFields step={step.step} setField={setTemplateField} agentNames={agentNames} />
            </div>
          )}
        </>
      )}
    </div>
  )
}

// ─── ChildWorkflow fields ─────────────────────────────────────────────────────

interface ChildWorkflowFieldsProps extends FieldProps {
  workflowTypes: WorkflowTypeInfo[]
  agents: AgentState[]
}

function ChildWorkflowFields({ step, setField, workflowTypes, agents }: ChildWorkflowFieldsProps) {
  const definitionExists = useDefinitionExists(step.workflowType)
  const selectedType = workflowTypes.find(t => t.name === step.workflowType)
  const schema = selectedType ? parseSchema(selectedType.inputSchema) : null
  const schemaKeys = new Set(Object.keys(schema?.properties ?? {}))
  const extraRows = Object.entries(step.args ?? {})
    .filter(([key]) => !schemaKeys.has(key))
    .map(([key, value]) => ({ key, value: String(value) }))
  const argsRows = Object.entries(step.args ?? {}).map(([key, value]) => ({ key, value: String(value) }))

  return (
    <div className="wfe-config-section">
      <div className="wfe-config-row">
        <label className="wfe-config-label">workflowType *</label>
        <WorkflowTypeSelector
          value={step.workflowType ?? ''}
          workflowTypes={workflowTypes}
          onSelect={(name, ns, tq) => {
            setField('workflowType', name)
            if (ns !== undefined) setField('namespace', ns)
            if (tq !== undefined) setField('taskQueue', tq)
            setField('args', {})
          }}
        />
        {definitionExists && step.workflowType && (
          // A new tab, so this editor's unsaved changes stay where they are (#812).
          <a className="wfe-open-def" href={`#wf-definitions/${encodeURIComponent(step.workflowType)}`}
            target="_blank" rel="noopener noreferrer">
            Open definition
          </a>
        )}
      </div>
      <div className="wfe-config-row wfe-advanced">
        <label className="wfe-config-label">namespace</label>
        <input className="config-input" value={step.namespace ?? ''} onChange={e => setField('namespace', e.target.value || undefined)} placeholder="optional" />
      </div>
      <div className="wfe-config-row wfe-advanced">
        <label className="wfe-config-label">taskQueue</label>
        <input className="config-input" value={step.taskQueue ?? ''} onChange={e => setField('taskQueue', e.target.value || undefined)} />
      </div>
      {step.type === 'child_workflow' && (
        <div className="wfe-config-row wfe-advanced">
          <label className="wfe-config-label">executionTimeoutMinutes</label>
          <input
            className="config-input"
            type="number"
            min={1}
            value={step.executionTimeoutMinutes ?? ''}
            onChange={e => setField('executionTimeoutMinutes', e.target.value ? Number(e.target.value) : undefined)}
            placeholder="optional deadline"
          />
        </div>
      )}
      <div className="wfe-config-row wfe-config-row-col wfe-advanced">
        <label className="wfe-config-label">args</label>
        {schema?.hasFields ? (
          <div className="wfe-schema-args">
            {Object.entries(schema.properties).map(([key, prop]) => (
              <SchemaField
                key={key}
                fieldKey={key}
                prop={prop}
                value={toFormValue(step.args?.[key], prop)}
                required={schema.required.includes(key)}
                onChange={v => {
                  const typed = convertFieldValue(v, prop, key)
                  if (typed === undefined) {
                    const nextArgs = { ...(step.args ?? {}) }
                    delete nextArgs[key]
                    setField('args', nextArgs)
                  } else {
                    setField('args', { ...(step.args ?? {}), [key]: typed })
                  }
                }}
                agents={agents}
              />
            ))}
            <details className="wfe-custom-args">
              <summary>Custom args</summary>
              <KeyValueEditor
                rows={extraRows}
                valuePlaceholder="JSON value or {{expr}}"
                onChange={rows => {
                  const schemaArgs: Record<string, unknown> = {}
                  for (const k of schemaKeys) {
                    if (step.args?.[k] !== undefined) schemaArgs[k] = step.args[k]
                  }
                  setField('args', { ...schemaArgs, ...Object.fromEntries(rows.map(r => [r.key, r.value])) })
                }}
              />
            </details>
          </div>
        ) : (
          <KeyValueEditor
            rows={argsRows}
            valuePlaceholder="JSON value or {{expr}}"
            onChange={rows => setField('args', Object.fromEntries(rows.map(r => [r.key, r.value])))}
          />
        )}
      </div>
    </div>
  )
}

// ─── CrossNamespace fields ────────────────────────────────────────────────────

function CrossNamespaceFields({ step, setField, workflowTypes, agents }: ChildWorkflowFieldsProps) {
  const selectedType = workflowTypes.find(t => t.name === step.workflowType)
  const schema = selectedType ? parseSchema(selectedType.inputSchema) : null
  const schemaKeys = new Set(Object.keys(schema?.properties ?? {}))
  const extraRows = Object.entries(step.args ?? {})
    .filter(([key]) => !schemaKeys.has(key))
    .map(([key, value]) => ({ key, value: String(value) }))
  const argsRows = Object.entries(step.args ?? {}).map(([key, value]) => ({ key, value: String(value) }))

  return (
    <div className="wfe-config-section">
      <div className="wfe-config-row">
        <label className="wfe-config-label">workflowType *</label>
        <WorkflowTypeSelector
          value={step.workflowType ?? ''}
          workflowTypes={workflowTypes}
          onSelect={(name, ns, tq) => {
            setField('workflowType', name)
            if (ns !== undefined) setField('namespace', ns)
            if (tq !== undefined) setField('taskQueue', tq)
            setField('args', {})
          }}
        />
      </div>
      <div className="wfe-config-row">
        <label className="wfe-config-label">namespace *</label>
        <input className="config-input" value={step.namespace ?? ''} onChange={e => setField('namespace', e.target.value)} />
      </div>
      <div className="wfe-config-row">
        <label className="wfe-config-label">taskQueue *</label>
        <input className="config-input" value={step.taskQueue ?? ''} onChange={e => setField('taskQueue', e.target.value)} />
      </div>
      <div className="wfe-config-row wfe-advanced">
        <label className="wfe-config-label">workflowId</label>
        <input className="config-input" value={step.workflowId ?? ''} onChange={e => setField('workflowId', e.target.value || undefined)} />
      </div>
      <div className="wfe-config-row wfe-config-row-col wfe-advanced">
        <label className="wfe-config-label">args</label>
        {schema?.hasFields ? (
          <div className="wfe-schema-args">
            {Object.entries(schema.properties).map(([key, prop]) => (
              <SchemaField
                key={key}
                fieldKey={key}
                prop={prop}
                value={toFormValue(step.args?.[key], prop)}
                required={schema.required.includes(key)}
                onChange={v => {
                  const typed = convertFieldValue(v, prop, key)
                  if (typed === undefined) {
                    const nextArgs = { ...(step.args ?? {}) }
                    delete nextArgs[key]
                    setField('args', nextArgs)
                  } else {
                    setField('args', { ...(step.args ?? {}), [key]: typed })
                  }
                }}
                agents={agents}
              />
            ))}
            <details className="wfe-custom-args">
              <summary>Custom args</summary>
              <KeyValueEditor
                rows={extraRows}
                valuePlaceholder="JSON value or {{expr}}"
                onChange={rows => {
                  const schemaArgs: Record<string, unknown> = {}
                  for (const k of schemaKeys) {
                    if (step.args?.[k] !== undefined) schemaArgs[k] = step.args[k]
                  }
                  setField('args', { ...schemaArgs, ...Object.fromEntries(rows.map(r => [r.key, r.value])) })
                }}
              />
            </details>
          </div>
        ) : (
          <KeyValueEditor
            rows={argsRows}
            valuePlaceholder="JSON value or {{expr}}"
            onChange={rows => setField('args', Object.fromEntries(rows.map(r => [r.key, r.value])))}
          />
        )}
      </div>
    </div>
  )
}

// ─── SetVariable fields ───────────────────────────────────────────────────────

function SetVariableFields({ step, setField }: FieldProps) {
  const rows = Object.entries(step.vars ?? {}).map(([key, value]) => ({ key, value: String(value ?? '') }))
  return (
    <div className="wfe-config-section">
      <div className="wfe-config-label" style={{ marginBottom: 6 }}>Variables</div>
      <KeyValueEditor
        rows={rows}
        keyPlaceholder="var name"
        valuePlaceholder="value or {{expr}}"
        onChange={nextRows => setField('vars', kvRowsToRecord(nextRows))}
      />
    </div>
  )
}

// ─── SetAttribute fields ──────────────────────────────────────────────────────

function SetAttributeFields({ step, setField, attributeNames }: FieldProps & { attributeNames: string[] }) {
  const rows = recordToKvRows(step.attributes)
  const listId = 'wfe-search-attr-datalist'

  function updateRow(i: number, field: 'key' | 'value', val: string) {
    const next = rows.map((r, idx) => (idx === i ? { ...r, [field]: val } : r))
    setField('attributes', kvRowsToRecord(next))
  }

  function removeRow(i: number) {
    setField('attributes', kvRowsToRecord(rows.filter((_, idx) => idx !== i)))
  }

  function addRow() {
    // Pick the first unused search attribute as default key so the row persists in the record immediately
    const existing = new Set(rows.map(r => r.key))
    const suggestion = attributeNames.find(n => !existing.has(n)) ?? `Attr${rows.length + 1}`
    setField('attributes', kvRowsToRecord([...rows, { key: suggestion, value: '' }]))
  }

  return (
    <div className="wfe-config-section">
      <div className="wfe-config-row wfe-config-row-toggle">
        <label className="wfe-config-label">required (fail if unknown)</label>
        <input
          type="checkbox"
          checked={step.required ?? false}
          onChange={e => setField('required', e.target.checked || undefined)}
        />
      </div>
      <div className="wfe-config-label" style={{ marginBottom: 6 }}>Attributes</div>
      <datalist id={listId}>
        {attributeNames.map(n => <option key={n} value={n} />)}
      </datalist>
      {rows.map((attr, i) => (
        <div key={i} className="wfe-kv-row">
          <input
            list={listId}
            className="config-input wfe-kv-key"
            value={attr.key}
            onChange={e => updateRow(i, 'key', e.target.value)}
            placeholder="Attribute"
          />
          <input
            className="config-input wfe-kv-val"
            value={attr.value}
            onChange={e => updateRow(i, 'value', e.target.value)}
            placeholder="value or {{expr}}"
          />
          <button type="button" className="wfe-kv-remove" onClick={() => removeRow(i)}>✕</button>
        </div>
      ))}
      <button type="button" className="wfe-add-btn" onClick={addRow}>+ Add attribute</button>
    </div>
  )
}

// ─── HttpRequest fields ───────────────────────────────────────────────────────

function HttpRequestFields({ step, setField }: FieldProps) {
  const headersRows = recordToKvRows(step.headers)
  const statusCodesStr = (step.expectedStatusCodes ?? []).join(', ')
  const bodyStr =
    step.body === undefined || step.body === null
      ? ''
      : typeof step.body === 'string'
        ? step.body
        : JSON.stringify(step.body, null, 2)

  function setHeaders(rows: Array<{ key: string; value: string }>) {
    setField('headers', rows.length > 0 ? kvRowsToRecord(rows) : undefined)
  }

  function setExpectedStatusCodes(val: string) {
    const codes = val
      .split(',')
      .map(s => parseInt(s.trim(), 10))
      .filter(n => !Number.isNaN(n))
    setField('expectedStatusCodes', codes.length > 0 ? codes : undefined)
  }

  return (
    <div className="wfe-config-section">
      <div className="wfe-config-row">
        <label className="wfe-config-label">url *</label>
        <ExprInput value={step.url ?? ''} onChange={v => setField('url', v)} placeholder="https://api.example.com/{{vars.id}}" />
      </div>
      <div className="wfe-config-row">
        <label className="wfe-config-label">method</label>
        <select className="config-input" value={step.method ?? 'GET'} onChange={e => setField('method', e.target.value)}>
          <option value="GET">GET</option>
          <option value="POST">POST</option>
          <option value="PUT">PUT</option>
          <option value="PATCH">PATCH</option>
          <option value="DELETE">DELETE</option>
        </select>
      </div>
      <div className="wfe-config-row wfe-advanced">
        <label className="wfe-config-label">timeoutSeconds</label>
        <input
          className="config-input"
          type="number"
          value={step.timeoutSeconds ?? 30}
          onChange={e => setField('timeoutSeconds', Number(e.target.value))}
        />
      </div>
      <div className="wfe-config-row wfe-advanced">
        <label className="wfe-config-label">expectedStatusCodes</label>
        <input className="config-input" value={statusCodesStr} onChange={e => setExpectedStatusCodes(e.target.value)} placeholder="200, 201" />
      </div>
      <div className="wfe-config-row wfe-advanced">
        <label className="wfe-config-label">headers</label>
        <KeyValueEditor
          rows={headersRows}
          keyPlaceholder="Header"
          valuePlaceholder="value or {{expr}}"
          onChange={setHeaders}
        />
      </div>
      <div className="wfe-config-row wfe-advanced">
        <label className="wfe-config-label">body</label>
        <ExprInput value={bodyStr} onChange={v => setField('body', v || undefined)} rows={3} placeholder="JSON body or {{vars.payload}}" />
      </div>
    </div>
  )
}

// ─── Sleep fields ─────────────────────────────────────────────────────────────

function SleepFields({ step, setField }: FieldProps) {
  return (
    <div className="wfe-config-section">
      <div className="wfe-config-row">
        <label className="wfe-config-label">seconds *</label>
        <input
          className="config-input"
          type="number"
          min={1}
          max={2592000}
          value={step.seconds ?? 60}
          onChange={e => setField('seconds', e.target.value ? Number(e.target.value) : undefined)}
          placeholder="1..2592000"
        />
      </div>
    </div>
  )
}

// ─── Expression input with {{ autocomplete ────────────────────────────────────

interface ExprInputProps {
  value: string
  onChange: (v: string) => void
  placeholder?: string
  rows?: number
}

function ExprInput({ value, onChange, placeholder, rows }: ExprInputProps) {
  const [showAc, setShowAc] = useState(false)
  const ref = useRef<HTMLTextAreaElement>(null)

  const SCOPES = ['input.', 'vars.', 'config.', 'workflow.']
  const FILTERS = ['| default:', '| extract:', '| json']

  function handleKeyUp(e: React.KeyboardEvent) {
    const val = (e.target as HTMLTextAreaElement).value
    const pos = (e.target as HTMLTextAreaElement).selectionStart
    const before = val.slice(0, pos)
    setShowAc(before.endsWith('{{'))
  }

  function insertScope(scope: string) {
    if (!ref.current) return
    const pos = ref.current.selectionStart
    const next = value.slice(0, pos) + scope + value.slice(pos)
    onChange(next)
    setShowAc(false)
    setTimeout(() => {
      if (!ref.current) return
      ref.current.focus()
      ref.current.selectionStart = ref.current.selectionEnd = pos + scope.length
    }, 0)
  }

  useEffect(() => {
    function handleClick(e: MouseEvent) {
      if (ref.current && !ref.current.contains(e.target as Node)) setShowAc(false)
    }
    document.addEventListener('mousedown', handleClick)
    return () => document.removeEventListener('mousedown', handleClick)
  }, [])

  return (
    <div style={{ position: 'relative' }}>
      <textarea
        ref={ref}
        className="config-input wfe-expr-input"
        rows={rows ?? 2}
        value={value}
        onChange={e => onChange(e.target.value)}
        onKeyUp={handleKeyUp}
        placeholder={placeholder}
        spellCheck={false}
      />
      {showAc && (
        <div className="wfe-ac-dropdown">
          <div className="wfe-ac-group">Scopes</div>
          {SCOPES.map(s => (
            <div key={s} className="wfe-ac-item" onMouseDown={() => insertScope(s)}>{s}</div>
          ))}
          <div className="wfe-ac-group">Filters</div>
          {FILTERS.map(f => (
            <div key={f} className="wfe-ac-item" onMouseDown={() => insertScope(f)}>{f}</div>
          ))}
        </div>
      )}
    </div>
  )
}
