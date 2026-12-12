import type { SignalDef, WorkflowSummary } from './types'

export const GO_AUTONOMOUS_SIGNAL = 'go-autonomous'

/**
 * True when a signal represents a human approval/input gate rather than an optional
 * control signal like `go-autonomous`. Falls back to the signal name when reading from
 * an older orchestrator that does not send `isHumanGate`.
 */
export function isHumanGateSignal(sig: SignalDef): boolean {
  return sig.isHumanGate !== undefined ? sig.isHumanGate : sig.name !== GO_AUTONOMOUS_SIGNAL
}

/**
 * Signals currently available to send to a running workflow:
 * - Suppresses `go-autonomous` when `wf.autonomous` is already true.
 * - Optional control signals (`!isHumanGateSignal`) are available on running workflows even
 *   before/without a `phase` search attribute (e.g. `UweDesignToPrWorkflow`).
 * - Human gate signals require a `phase` matching `validPhases` (or any phase when `validPhases` is null).
 */
export function getAvailableSignals(
  wf: WorkflowSummary,
  signalRegistry: Record<string, SignalDef[]>,
): SignalDef[] {
  if (wf.status !== 'Running') return []
  const defs = signalRegistry[wf.workflowType] ?? []
  return defs.filter(sig => {
    if (sig.name === GO_AUTONOMOUS_SIGNAL && wf.autonomous) return false
    if (!isHumanGateSignal(sig)) {
      return !sig.validPhases || (wf.phase != null && sig.validPhases.includes(wf.phase))
    }
    if (!wf.phase) return false
    return !sig.validPhases || sig.validPhases.includes(wf.phase)
  })
}

/** Human approval/input gates currently active on a workflow (excludes optional control signals). */
export function getGateSignals(
  wf: WorkflowSummary,
  signalRegistry: Record<string, SignalDef[]>,
): SignalDef[] {
  return getAvailableSignals(wf, signalRegistry).filter(isHumanGateSignal)
}

/** True when a running workflow is parked on a real human gate and no decision was sent yet. */
export function isAwaitingDecision(
  wf: WorkflowSummary,
  signalRegistry: Record<string, SignalDef[]>,
  sentLabel: string | null,
): boolean {
  return getGateSignals(wf, signalRegistry).length > 0 && sentLabel === null
}

/**
 * Row status CSS class. Highlights amber (`wf-row-signal-waiting`) only when at least one
 * human gate signal is active — never for optional control signals like `go-autonomous`.
 */
export function wfStatusClass(wf: WorkflowSummary, signalDefs: SignalDef[]): string {
  const s = wf.status
  if (s === 'TimedOut' || s === 'Canceled' || s === 'Terminated' || s === 'Completed' || s === 'Failed') return 'wf-row-muted'
  if (s === 'Running' && signalDefs.some(isHumanGateSignal)) return 'wf-row-signal-waiting'
  if (s === 'Running') return 'wf-row-running'
  return ''
}
