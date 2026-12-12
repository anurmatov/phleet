import type { ReactNode } from 'react'
import type { ScheduleDetail } from '../types'
import { formatRelativeOrFuture, scheduleInput } from '../schedules'

function Item({ label, children }: { label: string; children: ReactNode }) {
  return (
    <div className="row-detail-item">
      <span className="row-detail-label">{label}</span>
      <div className="row-detail-value">{children}</div>
    </div>
  )
}

function When({ iso }: { iso: string }) {
  return <>{formatRelativeOrFuture(iso)} · {new Date(iso).toLocaleString()}</>
}

/** An expanded schedule: its metadata, then its instruction as text and any other input as JSON. */
export default function ScheduleDetailPanel({ detail }: { detail: ScheduleDetail }) {
  const { instruction, targetAgent, rest } = scheduleInput(detail.input)
  const nextRuns = detail.nextRunTimes?.length ? detail.nextRunTimes : detail.nextRunTime ? [detail.nextRunTime] : []
  const runs = detail.numActions === undefined ? null
    : detail.limitedActions ? `${detail.numActions} · ${detail.remainingActions ?? 0} remaining`
    : `${detail.numActions}`

  return (
    <>
      {detail.owner && <Item label="owner">{detail.owner}</Item>}
      {targetAgent && <Item label="target agent">{targetAgent}</Item>}
      {detail.taskQueue && <Item label="task queue"><span className="mono">{detail.taskQueue}</span></Item>}
      {detail.timeZone && <Item label="time zone">{detail.timeZone}</Item>}
      {detail.overlapPolicy && <Item label="overlap">{detail.overlapPolicy}</Item>}
      {runs !== null && <Item label="runs">{runs}</Item>}
      {nextRuns.length > 0 && <Item label="next runs">{nextRuns.map(t => <div key={t}><When iso={t} /></div>)}</Item>}
      {detail.lastRunTime && <Item label="last run"><When iso={detail.lastRunTime} /></Item>}
      {detail.lastRunWorkflowId && <Item label="last workflow"><span className="mono">{detail.lastRunWorkflowId}</span></Item>}
      {instruction && <Item label="instruction"><div className="sched-instruction">{instruction}</div></Item>}
      {rest !== null && <Item label="input"><pre className="sched-input">{JSON.stringify(rest, null, 2)}</pre></Item>}
      {detail.inputError && <Item label="input">{detail.inputError}</Item>}
    </>
  )
}
