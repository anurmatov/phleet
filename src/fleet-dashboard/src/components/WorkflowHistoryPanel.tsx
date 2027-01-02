import { useEffect, useMemo, useState } from 'react'
import type { WorkflowActions } from '../hooks/useWorkflowActions.ts'
import type { WorkflowDefinitionDetail, WorkflowSummary } from '../types.ts'
import { sameRun } from '../workflowTree.ts'
import { apiGet, decodeUnicode } from '../utils'
import InspectorClose from './WorkflowEditor/InspectorClose.tsx'
import Modal from './Modal.tsx'
import Icon from './Icon.tsx'
import { STEP_META, type AnyStep } from './WorkflowEditor/editorTypes.ts'
import { deserializeStep, getStepAtPath, getStepSummary } from './WorkflowEditor/treeUtils.ts'
import { computeExecutionOverlay, definitionChangedSinceRun } from './WorkflowEditor/executionOverlay.ts'
import WorkflowFlowCanvas from './WorkflowEditor/WorkflowFlowCanvas.tsx'
import { formatStartDelay, inputText, previewRunStep, readWorkflowStart, type RunSelection } from './WorkflowEditor/runInspection.ts'
import { StepIcon } from './WorkflowEditor/StepIcons.tsx'
import { useDefinitionExists } from '../hooks/useDefinitionExists.ts'

type DetailTab = 'graph' | 'timeline'

interface WorkflowHistoryPanelProps {
  actions: WorkflowActions
  visibleRuns?: WorkflowSummary[]
  onEditDefinition?: (defName: string) => void
}

/**
 * A workflow's execution history & live UWE graph overlay.
 * For UWE workflows (where GET /api/workflow-definitions/{workflowType} resolves), offers a
 * live n8n-style Graph view overlaid with runtime status alongside the Timeline view.
 * For compiled workflows (no UWE definition), stays cleanly on the Timeline view.
 */
export default function WorkflowHistoryPanel(props: WorkflowHistoryPanelProps) {
  if (!props.actions.selectedWf) return null
  return <WorkflowHistoryPanelOpen {...props} selectedWf={props.actions.selectedWf} />
}

function WorkflowHistoryPanelOpen({
  actions,
  selectedWf,
  visibleRuns,
  onEditDefinition,
}: WorkflowHistoryPanelProps & { selectedWf: WorkflowSummary }) {
  const { history, historyLoading, historyError, expandedEvents, toggleEvent, closeDetail, refreshDetail } = actions
  const [loadedDef, setLoadedDef] = useState<{ workflowType: string; root: AnyStep; updatedAt?: string } | null>(null)
  const [preferredTab, setPreferredTab] = useState<DetailTab | null>(null)
  const [selection, setSelection] = useState<RunSelection | null>(null)

  const wfType = selectedWf.workflowType
  const runKey = `${selectedWf.namespace}/${selectedWf.workflowId}/${selectedWf.runId}`
  const index = visibleRuns?.findIndex(run => sameRun(run, selectedWf)) ?? -1

  function navigate(run: WorkflowSummary) {
    setSelection(null)
    actions.openDetail(run)
  }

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

  const start = useMemo(() => readWorkflowStart(history, selectedWf.startTime), [history, selectedWf.startTime])
  const inspected = selection
  const inspectStart = inspected === 'start'
  const inspectedStep = activeDef && inspected && inspected !== 'start' ? getStepAtPath(activeDef, inspected) : null
  const inspectedExec = inspectedStep?._id ? overlay?.byNodeId.get(inspectedStep._id) : undefined
  // #812: steps that start another workflow show what they pass on and open that workflow's definition.
  // Their history holds none of it, so they keep the input preview after they ran.
  const startsWorkflow = inspectedStep?.type === 'child_workflow' || inspectedStep?.type === 'fire_and_forget'
    || inspectedStep?.type === 'cross_namespace_start'
  const preview = inspectedStep && (startsWorkflow || (inspectedExec?.status ?? 'pending') === 'pending')
    ? previewRunStep(inspectedStep, start.inputs) : inspectedStep
  const targetDefined = useDefinitionExists(startsWorkflow ? preview?.workflowType : undefined)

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
        setSelection(null)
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
          {selectedWf.title && <span className="wf-detail-run-title">{selectedWf.title}</span>}
          <span className="wf-detail-id">{selectedWf.workflowId}</span>
        </span>
        <div className="wf-detail-header-actions">
          {visibleRuns && (
            <div className="wf-run-nav" role="group" aria-label="Run navigation">
              <button type="button" className="icon-btn" aria-label="Previous run" title="Previous run"
                disabled={index <= 0} onClick={() => navigate(visibleRuns[index - 1])}>
                <Icon name="chevronLeft" size={16} />
              </button>
              <span aria-live="polite">{index < 0 ? '—' : index + 1} / {visibleRuns.length}</span>
              <button type="button" className="icon-btn" aria-label="Next run" title="Next run"
                disabled={index < 0 || index + 1 >= visibleRuns.length} onClick={() => navigate(visibleRuns[index + 1])}>
                <Icon name="chevronRight" size={16} />
              </button>
            </div>
          )}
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
                onClick={() => { setSelection(null); setPreferredTab('timeline') }}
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
              setSelection(null)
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
        <div key={runKey} className="wf-detail-graph-wrap">
          <div className="wf-detail-graph-canvas">
            <WorkflowFlowCanvas
              root={activeDef}
              selectedPath={!inspected || inspectStart ? [] : inspected}
              onSelect={setSelection}
              onSelectStart={() => setSelection('start')}
              startSelected={inspectStart}
              runInputs={start.inputs}
              readonly
              execution={overlay}
              workflowKey={`${selectedWf.namespace}/${selectedWf.workflowId}:${selectedWf.workflowType}`}
            />
          </div>
          {inspectStart && <RunInfo onClose={() => setSelection(null)} run={selectedWf} start={start} loading={historyLoading} error={historyError} />}
          {inspectedStep && preview && (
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
                <InspectorClose onClose={() => setSelection(null)} />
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
                  {!startsWorkflow && <div className="wf-insp-summary">{getStepSummary(preview) || inspectedStep.type}</div>}
                  {inspectedStep.target && (
                    <div className="wf-insp-kv"><span>Target</span><code>{preview.target}</code></div>
                  )}
                  {inspectedStep.signalName && (
                    <div className="wf-insp-kv"><span>Signal</span><code>{preview.signalName}</code></div>
                  )}
                  {inspectedStep.phase && (
                    <div className="wf-insp-kv"><span>Phase</span><code>{preview.phase}</code></div>
                  )}
                  {inspectedStep.workflowType && (
                    <div className="wf-insp-kv"><span>Workflow</span><code>{preview.workflowType}</code></div>
                  )}
                  {startsWorkflow && targetDefined && onEditDefinition && (
                    <button
                      type="button"
                      className="btn btn-s btn-quiet wf-insp-open-def"
                      onClick={() => {
                        const name = preview.workflowType!
                        setSelection(null)
                        closeDetail()
                        onEditDefinition(name)
                      }}
                    >
                      Open definition
                    </button>
                  )}
                  {startsWorkflow && preview.namespace && (
                    <div className="wf-insp-kv"><span>Namespace</span><code>{preview.namespace}</code></div>
                  )}
                  {startsWorkflow && preview.taskQueue && (
                    <div className="wf-insp-kv"><span>Task queue</span><code>{preview.taskQueue}</code></div>
                  )}
                  {startsWorkflow && inspectedStep.ignoreFailure && (
                    <div className="wf-insp-kv"><span>Ignore failure</span><code>yes</code></div>
                  )}
                  {startsWorkflow && preview.args && Object.keys(preview.args).length > 0 && (
                    <div className="wf-insp-args">
                      <div className="wf-ev-section-label">Arguments</div>
                      {Object.entries(preview.args).map(([key, value]) => (
                        <div key={key} className="wf-insp-arg">
                          <span>{key}</span>
                          <pre className="wf-ev-payload">{inputText(value)}</pre>
                        </div>
                      ))}
                    </div>
                  )}
                  {inspectedStep.on && (
                    <div className="wf-insp-kv"><span>Switch on</span><code>{preview.on}</code></div>
                  )}
                  {preview.instruction && preview.instruction !== inspectedStep.instruction && (
                    <div>
                      <div className="wf-ev-section-label">Instruction preview</div>
                      <pre className="wf-ev-payload">{preview.instruction}</pre>
                    </div>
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
        <div key={runKey} className="wf-detail-body">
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

export function RunInfo({ run, start, loading, error, onClose }: {
  onClose?: () => void
  run: WorkflowSummary
  start: ReturnType<typeof readWorkflowStart>
  loading: boolean
  error: string | null
}) {
  const rows = [
    ['Status', run.status],
    ['Title', run.title],
    ['Namespace', run.namespace],
    ['Workflow ID', run.workflowId],
    ['Run ID', run.runId],
    ['Started', new Date(start.startedAt).toLocaleString()],
    ['Start delay', start.delaySeconds ? formatStartDelay(start.delaySeconds) : null],
    ['Scheduled run time', start.scheduledAt?.toLocaleString()],
  ]
  return (
    <aside className="wf-detail-inspector" aria-label="Run info">
      <div className="wf-detail-insp-head">
        <div className="wf-detail-insp-name">Run info</div>
        {onClose && <InspectorClose onClose={onClose} />}
      </div>
      <div className="wf-detail-insp-body">
        <dl className="wf-insp-section wf-run-info">
          {rows.map(([label, value]) => value && (
            <div key={label} className="wf-insp-kv"><dt>{label}</dt><dd>{value}</dd></div>
          ))}
        </dl>
        <div className="wf-insp-section">
          <div className="wf-ev-section-label">Workflow inputs</div>
          {start.inputs && Object.keys(start.inputs).length > 0 ? (
            <dl className="wf-run-inputs">
              {Object.entries(start.inputs).map(([key, value]) => (
                <div key={key}><dt>{key}</dt><dd><pre className="wf-ev-payload">{inputText(value)}</pre></dd></div>
              ))}
            </dl>
          ) : start.raw && !start.inputs ? (
            <pre className="wf-ev-payload">{decodeUnicode(start.raw)}</pre>
          ) : (
            <div className="wf-insp-empty">{loading ? 'Loading history…' : error ? `History unavailable: ${error}` : 'No inputs recorded.'}</div>
          )}
        </div>
      </div>
    </aside>
  )
}
