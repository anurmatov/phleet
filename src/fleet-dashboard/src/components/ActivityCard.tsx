import type { ReactNode } from 'react'
import { isActive, type ActivityDetail } from '../activityFeed'
import { formatElapsed } from '../chatTranscript'
import { useTick } from '../hooks/useTick'
import type { ActivityItem, ActivityStep } from '../types'
import { formatTime } from '../utils'
import Icon from './Icon'

export const STATUS_PILL: Record<ActivityItem['status'], string> = {
  running: 'pill-info', waiting: 'pill-warn', done: 'pill-ok', failed: 'pill-danger', canceled: '', unknown: 'pill-warn', idle: '',
}

/** What stands in for a title that is not kept. */
const ORIGIN_TITLE: Record<ActivityItem['origin'], string> = {
  workflow: 'Workflow task', relay: 'Request from an agent', telegram: 'Telegram message', chat: 'Chat message',
  consultation: 'Consultation', check_in: 'Check-in',
}

interface ActivityCardProps {
  card: ActivityItem
  /** Every open card's steps, by card id: a run's card holds the cards of its turns. */
  details: ReadonlyMap<number, ActivityDetail>
  onToggle: (id: number) => void
  onOpenRun: (card: ActivityItem) => void
  onViewLogs: (agentName: string) => void
}

/** A line that opens to what is behind it: a card of the fleet's activity, or a turn's in a chat. */
export function CardFrame({ label, open, onToggle, head, action, children }: {
  label: string
  open: boolean
  /** Absent while there is nothing to open. */
  onToggle?: () => void
  head: ReactNode
  /** A button beside the line. */
  action?: ReactNode
  children: ReactNode
}) {
  return (
    <article className={`act-card${open ? ' is-open' : ''}`} aria-label={label}>
      <button type="button" className="act-head" aria-expanded={open} disabled={!onToggle} onClick={onToggle}>
        <Icon name={open ? 'chevronDown' : 'chevronRight'} size={16} />
        {head}
      </button>
      {action}
      {open && <div className="act-body">{children}</div>}
    </article>
  )
}

/** One agent turn or workflow run: a line that opens to its steps. */
export default function ActivityCard({ card, details, onToggle, onOpenRun, onViewLogs }: ActivityCardProps) {
  const detail = details.get(card.id)
  const active = isActive(card)
  const who = card.kind === 'run' ? 'Workflow'
    : card.origin === 'relay' && card.sender ? `${card.sender} → ${card.agent}`
    : (card.origin === 'chat' || card.origin === 'telegram') && card.sender ? `${card.agent} → ${card.sender}`
    : card.agent

  return (
    <CardFrame label={`${who}: ${card.status}`} open={Boolean(detail)} onToggle={() => onToggle(card.id)} head={
      <>
        <span className="act-main">
          <span className="act-who">{who}</span>
          <span className="act-title">{card.title ?? ORIGIN_TITLE[card.origin]}</span>
          {active && card.lastStep && <span className="act-last">{card.lastStep}</span>}
        </span>
        <span className={`pill act-status ${STATUS_PILL[card.status]}`}>{card.status}</span>
        <span className="act-meta">
          <time dateTime={card.startedAt} title={new Date(card.startedAt).toLocaleString()}>{formatTime(card.startedAt)}</time>
          <span>{card.stepCount === 1 ? '1 step' : `${card.stepCount} steps`}</span>
          <Elapsed from={card.startedAt} to={card.endedAt} />
        </span>
      </>
    }>
      {detail && (
        <>
          <div className="act-links">
            {card.runId && (
              <button type="button" className="btn btn-s" onClick={() => onOpenRun(card)}><Icon name="workflows" size={14} />Run</button>
            )}
            {card.agent && (
              <button type="button" className="btn btn-s" onClick={() => onViewLogs(card.agent!)}><Icon name="logs" size={14} />Logs</button>
            )}
          </div>
          {detail.error && <p className="act-note act-error" role="alert">{detail.error}</p>}
          {detail.steps.length > 0 && <ol className="act-steps">{detail.steps.map(step => (
            <Step key={step.seq} kind={step.kind} at={step.at}>{step.text}{step.truncated && <em> (shortened)</em>}</Step>
          ))}</ol>}
          {detail.loading && <p className="act-note">Loading steps…</p>}
          {/* A card that is ahead of its steps is about to get them. */}
          {!detail.loading && !detail.error && detail.rev >= card.rev && <Missing card={card} steps={detail.steps} />}
          {detail.turns.length > 0 && (
            <section className="act-turns" aria-label="Agent turns of this run">
              {detail.turns.map(turn => (
                <ActivityCard key={turn.id} card={turn} details={details} onToggle={onToggle} onOpenRun={onOpenRun} onViewLogs={onViewLogs} />
              ))}
            </section>
          )}
        </>
      )}
    </CardFrame>
  )
}

/** One step, with its time. `id` is what a link to it scrolls to. */
export function Step({ kind, at, id, children }: { kind: ActivityStep['kind']; at: string | null; id?: string; children: ReactNode }) {
  return (
    <li className={`act-step act-step-${kind}`} id={id}>
      <time dateTime={at ?? undefined}>{at && formatTime(at)}</time>
      <span className="act-step-kind">{kind}</span>
      <div className="act-step-text">{children}</div>
    </li>
  )
}

/** The card counts every step. A step without a row had text that is not kept, or did not arrive. */
function Missing({ card, steps }: { card: ActivityItem; steps: ActivityStep[] }) {
  const missing = card.stepCount - steps.filter(step => step.kind !== 'request' && step.kind !== 'result').length
  if (missing > 0) return <p className="act-note">{missing === 1 ? '1 step is' : `${missing} steps are`} counted but not kept.</p>
  return steps.length === 0 ? <p className="act-note">No steps yet.</p> : null
}

/** How long it took, or has taken so far while `to` is null. */
export function Elapsed({ from, to }: { from: string; to: string | null }) {
  return to ? <span>{elapsed(from, Date.parse(to))}</span> : <Running from={from} />
}

function Running({ from }: { from: string }) {
  useTick(1000)
  return <span>{elapsed(from, Date.now())}</span>
}

const elapsed = (from: string, to: number) => formatElapsed(to - Date.parse(from))
