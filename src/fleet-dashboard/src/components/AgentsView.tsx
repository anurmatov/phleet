import { useState } from 'react'
import type { AgentState, WorkflowSummary } from '../types'
import type { AgentActions } from '../hooks/useAgentActions'
import { useTick } from '../hooks/useTick'
import type { WorkflowActions } from '../hooks/useWorkflowActions'
import { temporalUiUrl, heartbeatAge } from '../utils'
import AgentCard from './AgentCard'
import Icon from './Icon'
import { AutonomousBadge, PhaseChip, RunElbow, RunOwner, WorkflowRefs, nestedRow, shortWorkflowId } from './WorkflowBits'
import { arrangeRuns, type PlacedRun } from '../workflowTree'
import { isScheduledRun } from '../scheduledRuns'
import WorkflowHistoryPanel from './WorkflowHistoryPanel'
import CommsJournalPanel from './CommsJournalPanel'
import DecisionSent from './DecisionSent'
import PinnedWidgets from './PinnedWidgets'

interface AgentsViewProps {
  sorted: AgentState[]
  /** Per-agent actions and what the page has open (hooks/useAgentActions.ts). */
  actions: AgentActions
  /** The agent whose config dialog is open, if any. */
  configAgent: string | null
  /** The agent whose log viewer is open, if any. */
  logViewer: string | null
  onViewLogs: (agentName: string) => void
  onEditConfig: (agentName: string) => void
  workflowByAgent: Record<string, string>
  workflows: WorkflowSummary[]
  agentByWorkflow: Record<string, string>
  /** Signals, cancel/restart/kill and the history panel (hooks/useWorkflowActions.ts). */
  workflowActions: WorkflowActions
  highlightedEntityId: string | null
  onClearHighlight: () => void
  onNewAgent: () => void
  /** The agents that can be chatted with, by name. */
  chatAgents: ReadonlySet<string>
  onChat: (agentName: string) => void
  /** What is still to be set up, shown under the title while there is anything. */
  banner?: React.ReactNode
  onEditDefinition?: (defName: string) => void
}

export default function AgentsView({
  sorted, actions, configAgent, logViewer, onViewLogs, onEditConfig,
  workflowByAgent, workflows, agentByWorkflow, workflowActions,
  highlightedEntityId, onClearHighlight, onNewAgent, banner, chatAgents, onChat, onEditDefinition,
}: AgentsViewProps) {
  const {
    expandedAgent, taskHistory, historyLoading, expandedTasks, copiedContainer,
    restartStates, restartMsg, reprovisionStates, reprovisionMsg, stopStates, stopMsg, startStates, startMsg,
    cancelStates, cancelMsg, deleteStates, deleteMsg, bgCancelStates,
    toggleExpanded: onExpandAgent,
    restart: onRestart,
    restartConfirm: onRestartConfirm,
    restartCancel: onRestartCancel,
    reprovision: onReprovision,
    reprovisionConfirm: onReprovisionConfirm,
    reprovisionCancel: onReprovisionCancel,
    stop: onStop,
    start: onStart,
    cancel: onCancel,
    cancelConfirm: onCancelConfirm,
    cancelCancel: onCancelCancel,
    deleteClick: onDeleteClick,
    deleteConfirm: onDeleteConfirm,
    deleteCancel: onDeleteCancel,
    bgCancel: onBgCancel,
    toggleTask: onToggleTask,
    copyContainer: onCopyContainer,
  } = actions
  const {
    wfActionMsg, signalStates, signalMsg, signalConfirm,
    menuOpen: wfMenuOpen,
    openDetail: onWfClick,
    confirmAction: onWfAction,
    signalClick: onSignalClick,
    toggleMenu: onToggleMenu,
    getSignalDefs, awaitsDecision, decisionSent, sendAgain, wfActionState, signalKey, wfKey, wfStatusClass, signalConfirmKey,
  } = workflowActions
  // Agent uptimes, heartbeat ages and workflow ages are relative to now: redraw as the clock moves.
  useTick()
  const listed = workflows.filter(w =>
    w.status !== 'Completed' && w.status !== 'Failed' && w.status !== 'Canceled' && w.status !== 'Terminated' && w.status !== 'TimedOut'
  )
  // A run waiting for its start delay is not active yet: only counted here, listed on the Workflows page.
  const now = Date.now()
  const scheduledCount = listed.filter(w => isScheduledRun(w, now)).length
  const activeWorkflows = listed.filter(w => !isScheduledRun(w, now))
  // What waits for a person goes first: it is the reason most visits to this page happen. A run
  // nests under the run it belongs with, so the whole tree it sits in goes first.
  // A run whose decision was already sent from here keeps its phase for a while, and is not waiting.
  const waiting = activeWorkflows.filter(awaitsDecision)
  const orderedWorkflows = [...waiting, ...activeWorkflows.filter(w => !awaitsDecision(w))]
  const trees: PlacedRun<WorkflowSummary>[][] = []
  for (const placed of arrangeRuns(orderedWorkflows)) {
    if (placed.depth === 0 || trees.length === 0) trees.push([placed])
    else trees[trees.length - 1].push(placed)
  }
  const waits = (tree: PlacedRun<WorkflowSummary>[]) => tree.some(p => awaitsDecision(p.run))
  const placedWorkflows = [...trees.filter(waits), ...trees.filter(t => !waits(t))].flat()

  const [showTurnedOff, setShowTurnedOff] = useState(false)
  const provisioned = sorted.filter(a => a.effectiveStatus !== 'not_provisioned')
  const turnedOff = sorted.length - provisioned.length
  const highlightedOff = highlightedEntityId !== null &&
    sorted.some(a => a.agentName === highlightedEntityId && a.effectiveStatus === 'not_provisioned')
  // Keep the search result visible after the card's highlight expires.
  if (highlightedOff && !showTurnedOff) setShowTurnedOff(true)
  const visible = showTurnedOff ? sorted : provisioned

  const working = provisioned.filter(a => a.effectiveStatus !== 'dead' && a.effectiveStatus !== 'stale' && a.currentTask).length
  const offline = provisioned.filter(a => a.effectiveStatus === 'dead').length
  const stale = provisioned.filter(a => a.effectiveStatus === 'stale').length
  const idle = provisioned.length - working - offline - stale

  const header = (
    <div className="view-page-header">
      <h1 className="view-page-title">
        Agents
        {sorted.length > 0 && <span className="section-count">{visible.length}</span>}
      </h1>
      {provisioned.length > 0 && (
        <div className="fleet-summary" aria-label="Fleet summary">
          {working > 0 && <span className="pill pill-ok">{working} working</span>}
          {idle > 0 && <span className="pill">{idle} idle</span>}
          {stale > 0 && <span className="pill pill-warn">{stale} stale</span>}
          {offline > 0 && <span className="pill pill-danger">{offline} offline</span>}
        </div>
      )}
      {turnedOff > 0 && (
        <button type="button" className="btn btn-s" aria-expanded={showTurnedOff} onClick={() => {
          if (highlightedOff) onClearHighlight()
          setShowTurnedOff(!showTurnedOff)
        }}>
          {showTurnedOff ? 'Hide' : 'Show'} turned off ({turnedOff})
        </button>
      )}
      {/* The sidebar carries this on a desktop; a phone has no sidebar on screen. */}
      <button className="btn btn-primary only-phone" onClick={onNewAgent}>
        <Icon name="plus" size={16} />New agent
      </button>
    </div>
  )

  if (sorted.length === 0) {
    return (
      <div className="view-page">
        {header}
        {banner}
        <div className="empty">No agents registered yet. Waiting for heartbeats…</div>
      </div>
    )
  }

  return (
    <div className="view-page">
      {header}
      {banner}
      {/* Pinned widget cards (#771): nothing while none is pinned. */}
      <PinnedWidgets />
      {/* ── Agent list ── */}
      <div className="agent-list">
        {visible.map(agent => (
          <AgentCard
            key={agent.agentName}
            agent={agent}
            expanded={expandedAgent === agent.agentName}
            onExpand={() => onExpandAgent(agent.agentName)}
            taskHistory={taskHistory[agent.agentName] ?? []}
            historyLoading={historyLoading[agent.agentName] ?? false}
            restartState={restartStates[agent.agentName] ?? 'idle'}
            restartMsg={restartMsg[agent.agentName] ?? ''}
            reprovisionState={reprovisionStates[agent.agentName] ?? 'idle'}
            reprovisionMsg={reprovisionMsg[agent.agentName] ?? ''}
            stopState={stopStates[agent.agentName] ?? 'idle'}
            stopMsg={stopMsg[agent.agentName] ?? ''}
            startState={startStates[agent.agentName] ?? 'idle'}
            startMsg={startMsg[agent.agentName] ?? ''}
            cancelState={cancelStates[agent.agentName] ?? 'idle'}
            cancelMsg={cancelMsg[agent.agentName] ?? ''}
            deleteState={deleteStates[agent.agentName] ?? 'idle'}
            deleteMsg={deleteMsg[agent.agentName] ?? ''}
            bgCancelStates={bgCancelStates}
            expandedTasks={expandedTasks}
            copiedContainer={copiedContainer}
            isEditingConfig={configAgent === agent.agentName}
            logViewerOpen={logViewer === agent.agentName}
            workflowByAgent={workflowByAgent}
            workflows={workflows}
            onRestart={() => onRestart(agent.agentName)}
            onRestartConfirm={() => onRestartConfirm(agent.agentName)}
            onRestartCancel={() => onRestartCancel(agent.agentName)}
            onReprovision={() => onReprovision(agent.agentName)}
            onReprovisionConfirm={fresh => onReprovisionConfirm(agent.agentName, fresh)}
            onReprovisionCancel={() => onReprovisionCancel(agent.agentName)}
            onStop={() => onStop(agent.agentName)}
            onStart={() => onStart(agent.agentName)}
            onCancel={() => onCancel(agent.agentName)}
            onCancelConfirm={() => onCancelConfirm(agent.agentName)}
            onCancelCancel={() => onCancelCancel(agent.agentName)}
            onDeleteClick={() => onDeleteClick(agent.agentName)}
            onDeleteConfirm={() => onDeleteConfirm(agent.agentName)}
            onDeleteCancel={() => onDeleteCancel(agent.agentName)}
            onBgCancel={(taskId) => onBgCancel(agent.agentName, taskId)}
            onViewLogs={() => onViewLogs(agent.agentName)}
            onEditConfig={() => onEditConfig(agent.agentName)}
            onChat={chatAgents.has(agent.agentName) ? () => onChat(agent.agentName) : undefined}
            onToggleTask={onToggleTask}
            onCopyContainer={onCopyContainer}
            highlightedEntityId={highlightedEntityId}
            onClearHighlight={onClearHighlight}
          />
        ))}
      </div>

      {/* ── Running workflows ── */}
      <div className="section-header">
        <span className="section-title">Running workflows</span>
        {activeWorkflows.length > 0 && <span className="section-count">{activeWorkflows.length}</span>}
        {waiting.length > 0 && <span className="pill pill-warn">{waiting.length} waiting for you</span>}
        {scheduledCount > 0 && <span className="pill" title="Started with a delay, not fired yet">{scheduledCount} scheduled</span>}
      </div>

      {activeWorkflows.length === 0 ? (
        <div className="wf-empty">No running workflows.</div>
      ) : (
        <div className="wf-table">
          {placedWorkflows.map(({ run: wf, depth, link, elsewhere }) => {
            const url = temporalUiUrl(wf)
            const shortId = shortWorkflowId(wf.workflowId)
            const ws = wfActionState(wf)
            const wfMsg = wfActionMsg[wfKey(wf)] ?? ''
            const sentLabel = decisionSent(wf)
            const sigDefs = sentLabel === null ? getSignalDefs(wf) : []
            const signalState = signalStates[signalKey(wf)]
            const wfClass = wfStatusClass(wf, sigDefs)
            const k = wfKey(wf)
            const menuOpen = wfMenuOpen[k] ?? false
            const nest = nestedRow(depth)

            return (
              <div key={`${wf.namespace}/${wf.workflowId}`} className={`wf-row ${wfClass}${nest.className}`} data-depth={nest['data-depth']} style={nest.style}>
                <RunElbow placed={{ depth, link }} />
                <div className="wf-type wf-type-clickable" onClick={() => onWfClick(wf)} title="Click to view execution history">
                  {wf.workflowType}
                  {wf.title && <span className="wf-initiative" title={wf.title}>{wf.title}</span>}
                </div>
                <div className="wf-meta">
                  <RunOwner elsewhere={elsewhere} />
                  <PhaseChip phase={wf.phase} />
                  <AutonomousBadge autonomous={wf.autonomous} />
                  <span className="pill wf-ns-badge">{wf.namespace}</span>
                  {wf.taskQueue && wf.taskQueue !== wf.namespace && <span className="pill wf-queue">{wf.taskQueue}</span>}
                  {agentByWorkflow[wf.workflowId] && (
                    <span className="pill pill-info wf-agent-badge" title="Executing agent">
                      {agentByWorkflow[wf.workflowId]}
                    </span>
                  )}
                  <WorkflowRefs wf={wf} />
                  <span className="wf-age">{heartbeatAge(wf.startTime)}</span>
                </div>
                <div className="wf-id" title={wf.workflowId}>
                  {url
                    ? <a href={url} target="_blank" rel="noreferrer" className="wf-link">{shortId}</a>
                    : shortId}
                </div>
                <div className="wf-actions">
                  {sigDefs.length > 0 && signalState !== 'pending' && signalState !== 'success' && signalState !== 'error' && (
                    <div className="wf-signal-groups">
                      {sigDefs.map(sig => (
                        <div key={sig.name} className="wf-signal-group">
                          <span className="wf-signal-group-label">{sig.label}:</span>
                          <div className="wf-signal-btns">
                            {sig.buttons.map(btn => {
                              const ck = signalConfirmKey(wf, sig.name, btn.label)
                              const confirming = signalConfirm === ck
                              return (
                                <button
                                  key={`${sig.name}-${btn.label}`}
                                  className={`btn btn-s wf-btn wf-btn-signal ${confirming ? 'btn-danger confirming' : 'btn-primary'}`}
                                  title={confirming ? 'Click again to confirm' : `Send signal: ${sig.name}`}
                                  onClick={() => onSignalClick(wf, sig, btn)}
                                >
                                  {confirming ? `Confirm ${btn.label.toLowerCase()}?` : btn.label}
                                </button>
                              )
                            })}
                          </div>
                        </div>
                      ))}
                    </div>
                  )}
                  {signalState === 'pending' && <span className="wf-action-feedback wf-action-pending">…</span>}
                  {sentLabel !== null && signalState !== 'pending' && <DecisionSent label={sentLabel} onSendAgain={() => sendAgain(wf)} />}
                  {sentLabel === null && signalState === 'success' && <span className="wf-action-feedback wf-action-success">{signalMsg[signalKey(wf)]}</span>}
                  {signalState === 'error' && <span className="wf-action-feedback wf-action-error">{signalMsg[signalKey(wf)]}</span>}

                  {(ws === 'idle' || ws === 'confirming-cancel' || ws === 'confirming-restart' || ws === 'confirming-terminate') && (
                    <div className="wf-secondary-actions">
                      <button
                        className={`icon-btn wf-btn-more${menuOpen ? ' active' : ''}`}
                        title="More actions" aria-label="More actions" aria-expanded={menuOpen}
                        onClick={() => onToggleMenu(k)}
                      >
                        <Icon name={menuOpen ? 'close' : 'more'} />
                      </button>
                      {menuOpen && (
                        <div className="menu wf-more-menu">
                          {(ws === 'idle' || ws === 'confirming-cancel') && (
                            <button
                              className={`menu-item${ws === 'confirming-cancel' ? ' menu-item-danger' : ''}`}
                              onClick={() => onWfAction(wf, 'cancel')}
                            >
                              {ws === 'confirming-cancel' ? 'Confirm cancel?' : 'Cancel'}
                            </button>
                          )}
                          {(ws === 'idle' || ws === 'confirming-restart') && (
                            <button
                              className={`menu-item${ws === 'confirming-restart' ? ' menu-item-danger' : ''}`}
                              onClick={() => onWfAction(wf, 'restart')}
                            >
                              {ws === 'confirming-restart' ? 'Confirm restart?' : 'Restart'}
                            </button>
                          )}
                          {(ws === 'idle' || ws === 'confirming-terminate') && (
                            <button
                              className={`menu-item${ws === 'confirming-terminate' ? ' menu-item-danger' : ''}`}
                              onClick={() => onWfAction(wf, 'terminate')}
                            >
                              {ws === 'confirming-terminate' ? 'Confirm kill?' : 'Kill'}
                            </button>
                          )}
                        </div>
                      )}
                    </div>
                  )}
                  {ws === 'pending' && <span className="wf-action-feedback wf-action-pending">…</span>}
                  {ws === 'success' && <span className="wf-action-feedback wf-action-success">{wfMsg}</span>}
                  {ws === 'error' && <span className="wf-action-feedback wf-action-error">{wfMsg}</span>}
                </div>
              </div>
            )
          })}
        </div>
      )}

      <WorkflowHistoryPanel actions={workflowActions} onEditDefinition={onEditDefinition} />

      {/* How the message journal is doing: worth a glance now and then, never the first thing. */}
      <CommsJournalPanel />
    </div>
  )
}
