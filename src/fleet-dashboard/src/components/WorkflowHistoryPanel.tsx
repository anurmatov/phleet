import { useEffect, useMemo, useState } from 'react'
import type { WorkflowActions } from '../hooks/useWorkflowActions.ts'
import type { WorkflowDefinitionDetail, WorkflowSummary } from '../types.ts'
import { apiGet, decodeUnicode } from '../utils'
import Modal from './Modal.tsx'
import Icon from './Icon.tsx'
import { STEP_META, type AnyStep, type StepPath } from './WorkflowEditor/editorTypes.ts'
import { deserializeStep, getStepAtPath, getStepSummary } from './WorkflowEditor/treeUtils.ts'
import { computeExecutionOverlay, definitionChangedSinceRun } from './WorkflowEditor/executionOverlay.ts'
import WorkflowFlowCanvas from './WorkflowEditor/WorkflowFlowCanvas.tsx'
import { StepIcon } from './WorkflowEditor/StepIcons.tsx'

type DetailTab = 'graph' | 'timeline'

interface WorkflowHistoryPanelProps {
  actions: WorkflowActions
  onEditDefinition?: (defName: string) => void
}

/**
 * A workflow's execution history & live UWE graph overlay.
 * For UWE workflows (where GET /api/workflow-definitions/{workflowType} resolves), offers a
 * live n8n-style Graph view overlaid with runtime status alongside the Timeline view.
 * For compiled workflows (no UWE definition), stays cleanly on the Timeline view.
 */
export default function WorkflowHistoryPanel({ actions, onEditDefinition }: WorkflowHistoryPanelProps) {
  if (!actions.selectedWf) return null
  return (
    <WorkflowHistoryPanelOpen
      actions={actions}
      selectedWf={actions.selectedWf}
      onEditDefinition={onEditDefinition}
    />
  )
}

function WorkflowHistoryPanelOpen({
  actions,
  selectedWf,
  onEditDefinition,
}: WorkflowHistoryPanelProps & { selectedWf: WorkflowSummary }) {
  const { history, historyLoading, historyError, expandedEvents, toggleEvent, closeDetail, refreshDetail } = actions
  const [loadedDef, setLoadedDef] = useState<{ workflowType: string; root: AnyStep; updatedAt?: string } | null>(null)
  const [preferredTab, setPreferredTab] = useState<DetailTab | null>(null)
  const [selectedPath, setSelectedPath] = useState<StepPath>([])

  const wfType = selectedWf.workflowType

  useEffect(() => {
    let cancelled = false
    apiGet<WorkflowDefinitionDetail>(`/api/workflow-definitions/${encodeURIComponent(wfType)}`)
      .then(data => {
        if (cancelled || !data?.definition) return
        try {
          const parsed = deserializeStep(data.definition)
          if (parsed && typeof parsed === 'object' && parsed.type) {
            setLoadedDef({ workflowType: wfType, root: parsed, updatedAt: data.updatedAt })
          }
        } catch {
          // Malformed definition JSON — fall back gracefully to Timeline
        }
      })
      .catch(() => {
        // 404 for compiled workflows — Timeline mode remains active
      })
    return () => {
      cancelled = true
    }
  }, [wfType])

  const activeDef = loadedDef?.workflowType === wfType ? loadedDef.root : null

  const overlay = useMemo(() => {
    if (!activeDef) return null
    return computeExecutionOverlay(activeDef, selectedWf, history)
  }, [activeDef, selectedWf, history])

  // A run started before the definition's last save may have run other steps than the graph would
  // draw, so it opens on its Timeline; the Graph tab stays one click away.
  const definitionChanged = Boolean(activeDef) && definitionChangedSinceRun(loadedDef?.updatedAt, selectedWf.startTime)
  const showGraph = Boolean(activeDef) && (preferredTab ?? (definitionChanged ? 'timeline' : 'graph')) === 'graph'

  // Resolve which step is currently inspected in the Graph side drawer
  const inspectedPath = selectedPath.length > 0 ? selectedPath : (overlay?.focusPath ?? [])
  const inspectedStep = activeDef && inspectedPath.length > 0 ? getStepAtPath(activeDef, inspectedPath) : null
  const inspectedExec = inspectedStep?._id ? overlay?.byNodeId.get(inspectedStep._id) : undefined

  // A completion event carries no agent; it is the one its activity was scheduled for.
  const agentByActivityType = new Map<string, string>()
  for (const e of history) {
    if (e.eventType === 'ActivityScheduled' && e.agent && e.activityType) agentByActivityType.set(e.activityType, e.agent)
  }

  return (
    <Modal
      label="Workflow history"
      overlayClassName="wf-detail-overlay"
      className={`wf-detail-modal${showGraph ? ' wf-detail-modal--graph' : ''}`}
      onClose={() => {
        setSelectedPath([])
        closeDetail()
      }}
    >
      <div className="wf-detail-header">
        <span className="wf-detail-title">
          <span className="wf-detail-title-row">
            <span>{selectedWf.workflowType}</span>
            <span className={`pill wf-status-badge wf-status-${selectedWf.status.toLowerCase()}`}>
              {selectedWf.status.toLowerCase()}
            </span>
            {selectedWf.phase && <span className="pill wf-detail-phase">{selectedWf.phase}</span>}
          </span>
          <span className="wf-detail-id">{selectedWf.workflowId}</span>
        </span>
        <div className="wf-detail-header-actions">
          {activeDef && (
            <div className="seg wf-detail-tabs" role="tablist" aria-label="Execution view">
              <button
                type="button"
                role="tab"
                aria-selected={showGraph}
                className={`seg-btn${showGraph ? ' active' : ''}`}
                onClick={() => setPreferredTab('graph')}
                title={definitionChanged ? 'The definition changed after this run started: the graph shows the current definition' : undefined}
              >
                Graph
              </button>
              <button
                type="button"
                role="tab"
                aria-selected={!showGraph}
                className={`seg-btn${!showGraph ? ' active' : ''}`}
                onClick={() => setPreferredTab('timeline')}
              >
                Timeline
              </button>
            </div>
          )}
          {activeDef && onEditDefinition && (
            <button
              type="button"
              className="btn btn-s btn-quiet wf-detail-edit-btn"
              onClick={() => {
                const name = selectedWf.workflowType
                closeDetail()
                onEditDefinition(name)
              }}
              title="Open workflow definition in visual editor"
            >
              <Icon name="edit" size={14} />Edit definition
            </button>
          )}
          <button className="icon-btn wf-detail-refresh" onClick={refreshDetail} disabled={historyLoading} title="Refresh history" aria-label="Refresh history">
            <Icon name="refresh" />
          </button>
          <button
            className="icon-btn wf-detail-close"
            onClick={() => {
              setSelectedPath([])
              closeDetail()
            }}
            title="Close"
            aria-label="Close"
          >
            <Icon name="close" />
          </button>
        </div>
      </div>

      {showGraph && activeDef ? (
        <div className="wf-detail-graph-wrap">
          <div className="wf-detail-graph-canvas">
            <WorkflowFlowCanvas
              root={activeDef}
              selectedPath={inspectedPath}
              onSelect={setSelectedPath}
              readonly
              execution={overlay}
              workflowKey={`${selectedWf.namespace}/${selectedWf.workflowId}:${selectedWf.workflowType}`}
            />
          </div>
          {inspectedStep && (
            <aside className="wf-detail-inspector" aria-label="Step inspection">
              <div className="wf-detail-insp-head">
                <div className="wf-detail-insp-title">
                  <span
                    className="wf-detail-insp-icon"
                    style={{ color: STEP_META[inspectedStep.type]?.color ?? 'var(--text-2)' }}
                  >
                    <StepIcon kind={STEP_META[inspectedStep.type]?.icon ?? 'noop'} size={15} />
                  </span>
                  <div className="wf-detail-insp-names">
                    <div className="wf-detail-insp-name">
                      {inspectedStep.name || STEP_META[inspectedStep.type]?.label || inspectedStep.type}
                    </div>
                    <div className="wf-detail-insp-type">{inspectedStep.type}</div>
                  </div>
                </div>
                <button
                  type="button"
                  className="icon-btn"
                  onClick={() => setSelectedPath([])}
                  title="Close step inspector"
                  aria-label="Close step inspector"
                >
                  <Icon name="close" size={15} />
                </button>
              </div>

              <div className="wf-detail-insp-body">
                {/* Execution status card */}
                <div className={`wf-insp-status is-${inspectedExec?.status ?? 'pending'}`}>
                  <span className="wf-insp-status-dot" />
                  <span className="wf-insp-status-text">{inspectedExec?.status ?? 'pending'}</span>
                  {inspectedExec && inspectedExec.attempts > 0 && (
                    <span className="wf-insp-status-meta">
                      {inspectedExec.attempts === 1 ? '1 run' : `${inspectedExec.attempts} runs`}
                    </span>
                  )}
                  {inspectedExec?.agent && (
                    <span className="wf-insp-status-meta">→ {inspectedExec.agent}</span>
                  )}
                </div>

                {/* Step summary */}
                <div className="wf-insp-section">
                  <div className="wf-ev-section-label">Configuration</div>
                  <div className="wf-insp-summary">{getStepSummary(inspectedStep) || inspectedStep.type}</div>
                  {inspectedStep.target && (
                    <div className="wf-insp-kv"><span>Target</span><code>{inspectedStep.target}</code></div>
                  )}
                  {inspectedStep.signalName && (
                    <div className="wf-insp-kv"><span>Signal</span><code>{inspectedStep.signalName}</code></div>
                  )}
                  {inspectedStep.phase && (
                    <div className="wf-insp-kv"><span>Phase</span><code>{inspectedStep.phase}</code></div>
                  )}
                  {inspectedStep.workflowType && (
                    <div className="wf-insp-kv"><span>Workflow</span><code>{inspectedStep.workflowType}</code></div>
                  )}
                  {inspectedStep.on && (
                    <div className="wf-insp-kv"><span>Switch on</span><code>{inspectedStep.on}</code></div>
                  )}
                  {inspectedStep.instruction && (
                    <details className="wf-insp-details">
                      <summary>Instruction template</summary>
                      <pre className="wf-ev-payload">{inspectedStep.instruction}</pre>
                    </details>
                  )}
                </div>

                {/* Matched runtime history events */}
                <div className="wf-insp-section">
                  <div className="wf-ev-section-label">
                    Matched events ({inspectedExec?.events.length ?? 0})
                  </div>
                  {(!inspectedExec || inspectedExec.events.length === 0) ? (
                    <div className="wf-insp-empty">No execution events recorded for this step yet.</div>
                  ) : (
                    <div className="wf-insp-events">
                      {inspectedExec.events.map(ev => (
                        <div key={ev.eventId} className={`wf-insp-ev wf-ev-${ev.eventType.toLowerCase()}`}>
                          <div className="wf-insp-ev-head">
                            <span className="wf-ev-type">{ev.eventType}</span>
                            <span className="wf-ev-time">{new Date(ev.timestamp).toLocaleTimeString()}</span>
                          </div>
                          {ev.failureMessage && (
                            <pre className="wf-ev-payload wf-insp-fail">{decodeUnicode(ev.failureMessage)}</pre>
                          )}
                          {ev.outputSummary && (
                            <details className="wf-insp-details" open={ev.eventType === 'ActivityCompleted'}>
                              <summary>Output</summary>
                              <pre className="wf-ev-payload">{decodeUnicode(ev.outputSummary)}</pre>
                            </details>
                          )}
                          {ev.inputSummary && (
                            <details className="wf-insp-details">
                              <summary>Input</summary>
                              <pre className="wf-ev-payload">{decodeUnicode(ev.inputSummary)}</pre>
                            </details>
                          )}
                        </div>
                      ))}
                    </div>
                  )}
                </div>
              </div>
            </aside>
          )}
        </div>
      ) : (
        <div className="wf-detail-body">
          {historyLoading && <div className="wf-detail-loading">Loading history…</div>}
          {historyError && <div className="wf-detail-error">Error: {historyError}</div>}
          {!historyLoading && !historyError && history.length === 0 && (
            <div className="wf-detail-empty">No history events found.</div>
          )}
          {history.map(ev => {
            const agent = ev.agent ?? (ev.activityType ? agentByActivityType.get(ev.activityType) ?? null : null)
            const expanded = expandedEvents.has(ev.eventId)
            const hasDetail = !!(ev.inputSummary || ev.outputSummary || ev.failureMessage)
            return (
              <div key={ev.eventId} className={`wf-ev wf-ev-${ev.eventType.toLowerCase()}`}>
                <div
                  className="wf-ev-header"
                  onClick={hasDetail ? () => toggleEvent(ev.eventId) : undefined}
                  style={hasDetail ? { cursor: 'pointer' } : undefined}
                >
                  <span className="wf-ev-type">{ev.eventType}</span>
                  {ev.activityType && <span className="wf-ev-activity">{ev.activityType}</span>}
                  {agent && <span className="wf-ev-agent">→ {agent}</span>}
                  {ev.signalName && <span className="wf-ev-signal">{ev.signalName}</span>}
                  {ev.failureMessage && !hasDetail && <span className="wf-ev-failure">{ev.failureMessage}</span>}
                  <span className="wf-ev-time">{new Date(ev.timestamp).toLocaleTimeString()}</span>
                  {hasDetail && <span className={`wf-ev-expand${expanded ? ' open' : ''}`}><Icon name="chevronDown" size={14} /></span>}
                </div>
                {expanded && hasDetail && (
                  <div className="wf-ev-detail">
                    {ev.inputSummary && (
                      <div className="wf-ev-section">
                        <div className="wf-ev-section-label">Input</div>
                        <pre className="wf-ev-payload">{decodeUnicode(ev.inputSummary)}</pre>
                      </div>
                    )}
                    {ev.outputSummary && (
                      <div className="wf-ev-section">
                        <div className="wf-ev-section-label">Output</div>
                        <pre className="wf-ev-payload">{decodeUnicode(ev.outputSummary)}</pre>
                      </div>
                    )}
                    {ev.failureMessage && (
                      <div className="wf-ev-section">
                        <div className="wf-ev-section-label">Failure</div>
                        <pre className="wf-ev-payload">{decodeUnicode(ev.failureMessage)}</pre>
                      </div>
                    )}
                  </div>
                )}
              </div>
            )
          })}
        </div>
      )}
    </Modal>
  )
}
