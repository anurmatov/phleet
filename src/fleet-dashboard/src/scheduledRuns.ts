// Runs started with a start delay (#750). They are listed on the Schedules page, as one-time
// schedules, until they fire (#853).
//
// Temporal lists such a run as Running from the moment it is started, though its first workflow
// task fires only at its execution time. Until then it is scheduled, not running: shown apart, with
// when it fires instead of how long ago it was started. It counts as running once that time comes.

interface Timed {
  startTime: string
  executionTime?: string | null
}

/**
 * A run whose execution time is after its start time (both the server's clock, so a brand-new run
 * cannot look delayed to a browser whose clock runs behind) and still ahead of `now`.
 */
export function isScheduledRun(wf: Timed, now = Date.now()): boolean {
  if (!wf.executionTime) return false
  const fires = Date.parse(wf.executionTime)
  return fires > Date.parse(wf.startTime) && fires > now
}

/** The scheduled runs among `runs`, soonest first. */
export function scheduledRuns<T extends Timed>(runs: readonly T[], now = Date.now()): T[] {
  return runs
    .filter(wf => isScheduledRun(wf, now))
    .sort((a, b) => Date.parse(a.executionTime!) - Date.parse(b.executionTime!))
}

/** How long until `iso`, compactly: "in 27d", "in 4h", "in 12m", "in 30s". */
export function untilTime(iso: string, now = Date.now()): string {
  const secs = Math.max(0, Math.floor((Date.parse(iso) - now) / 1000))
  if (secs < 60) return `in ${secs}s`
  const mins = Math.floor(secs / 60)
  if (mins < 60) return `in ${mins}m`
  const hours = Math.floor(mins / 60)
  if (hours < 24) return `in ${hours}h`
  return `in ${Math.floor(hours / 24)}d`
}

/**
 * The sidenav counts (#853): Workflows counts the runs that run now, Schedules the recurring
 * schedules and the one-time runs still waiting to fire. Schedules has no count until its list has
 * been read (`recurring` null): the waiting runs alone would understate it.
 */
export function navCounts(workflows: readonly Timed[], recurring: number | null, now = Date.now()) {
  const waiting = workflows.filter(wf => isScheduledRun(wf, now)).length
  return {
    workflows: workflows.length - waiting,
    schedules: recurring === null ? undefined : recurring + waiting,
  }
}
