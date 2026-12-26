import { memo, useEffect, useLayoutEffect, useRef, useState } from 'react'
import { stepKey, type ActivityState } from '../activityFeed'
import type { ActivityStreamEntry } from '../types'
import { formatTime } from '../utils'
import { STATUS_PILL } from './ActivityCard'
import AgentMarkdown from './AgentMarkdown'
import Avatar from './Avatar'
import Icon from './Icon'

interface ActivityStreamProps {
  state: ActivityState
  /** Where an agent's picture is, or null for none. */
  avatarOf: (agentName: string) => string | null
  onLoadOlder: () => void
  /** The page shows the newest step: older ones may go. */
  onAtEnd: () => void
  onOpenRun: (entry: ActivityStreamEntry) => void
  onViewLogs: (agentName: string) => void
}

/** The other steps are redrawn with each new one, and Markdown is the only part that costs. */
const Markdown = memo(AgentMarkdown)

/** Three lines of a tool call show; one that has more opens. */
const isLong = (text: string) => text.length > 200 || text.split('\n').length > 3

/** The steps of all cards as they come, newest at the bottom, like a chat. */
export default function ActivityStream({ state, avatarOf, onLoadOlder, onAtEnd, onOpenRun, onViewLogs }: ActivityStreamProps) {
  const { steps } = state
  const scroller = useRef<HTMLDivElement>(null)
  /** Whether the end is in view: then new steps keep it there. */
  const following = useRef(true)
  const [away, setAway] = useState(false)
  const [opened, setOpened] = useState<ReadonlySet<string>>(() => new Set())
  /** The first row and where it was: what older steps push down is scrolled after. */
  const first = useRef<{ row: HTMLElement; top: number } | null>(null)

  const measure = () => {
    const el = scroller.current!
    following.current = el.scrollHeight - el.scrollTop - el.clientHeight < 40
    setAway(!following.current)
  }
  const toEnd = () => {
    const el = scroller.current!
    el.scrollTop = el.scrollHeight
    measure()
  }

  useLayoutEffect(() => {
    const el = scroller.current!
    if (following.current) {
      el.scrollTop = el.scrollHeight
      onAtEnd()
    } else if (first.current?.row.isConnected) el.scrollTop += first.current.row.offsetTop - first.current.top
    const row = el.querySelector<HTMLElement>('[data-step]')
    first.current = row && { row, top: row.offsetTop }
  }, [steps, onAtEnd])

  // One that opens moves the end away without a scroll: what is read in it must stay in view.
  useLayoutEffect(measure, [opened])

  // The same when the window is resized or the agents at work take another line.
  useEffect(() => {
    const el = scroller.current!
    const observer = new ResizeObserver(() => { if (following.current) el.scrollTop = el.scrollHeight })
    observer.observe(el)
    return () => observer.disconnect()
  }, [])

  const toggle = (key: string) => setOpened(held => {
    const next = new Set(held)
    if (!next.delete(key)) next.add(key)
    return next
  })

  return (
    <div className="act-stream-frame">
      {/* A log is read out as it grows, and this one never stops. */}
      <div className="act-stream" ref={scroller} role="log" aria-live="off" aria-label="Live stream" tabIndex={0} onScroll={measure}>
        {state.more && (
          <button type="button" className="btn act-more" disabled={state.loadingMore} onClick={onLoadOlder}>
            {state.loadingMore ? 'Loading…' : 'Load older'}
          </button>
        )}
        {steps.map((step, i) => {
          const key = stepKey(step)
          const time = <time dateTime={step.at} title={new Date(step.at).toLocaleString()}>{formatTime(step.at)}</time>
          if (step.kind === 'phase') {
            return <p key={key} data-step className="act-stream-phase">{time} {step.title ?? 'Workflow'} · {step.text}</p>
          }
          if (step.kind === 'result' && (step.origin === 'chat' || step.origin === 'telegram')) {
            return (
              <p key={key} data-step className="act-stream-private">
                {time}
                <span className="act-stream-private-label">{step.text}</span>
                {step.status !== 'done' && <span className={`pill ${STATUS_PILL[step.status]}`}>{step.status}</span>}
                {step.agent && <button type="button" className="chat-link-btn" onClick={() => onViewLogs(step.agent!)}>Logs</button>}
              </p>
            )
          }
          const name = step.agent ?? 'Workflow'
          // The tools of one turn in a row are said to be the agent's once.
          const named = step.kind === 'result' || steps[i - 1]?.itemId !== step.itemId
          return (
            <article key={key} data-step className="act-stream-step" aria-label={`${name}: ${step.kind}`}>
              {named && <Avatar kind="agent" id={name} name={name} src={avatarOf(name)} size={28} />}
              <div className="act-stream-main">
                {named && (
                  <div className="act-stream-head">
                    <span className="act-who">{name}</span>
                    {step.kind === 'result' && step.status !== 'done' && <span className={`pill ${STATUS_PILL[step.status]}`}>{step.status}</span>}
                    {time}
                  </div>
                )}
                {step.kind === 'tool'
                  ? <Tool step={step} open={opened.has(key)} onToggle={() => toggle(key)} />
                  : (
                    <>
                      <div className="chat-bubble chat-bubble--agent chat-markdown">
                        <Markdown text={step.text} />
                        {step.truncated && <em>(shortened)</em>}
                      </div>
                      <div className="act-stream-links">
                        {step.runId && <button type="button" className="chat-link-btn" onClick={() => onOpenRun(step)}>Run</button>}
                        {step.agent && <button type="button" className="chat-link-btn" onClick={() => onViewLogs(step.agent!)}>Logs</button>}
                      </div>
                    </>
                  )}
              </div>
            </article>
          )
        })}
      </div>
      {away && (
        <button type="button" className="chat-latest" onClick={toEnd}><Icon name="chevronDown" size={16} />Jump to latest</button>
      )}
    </div>
  )
}

function Tool({ step, open, onToggle }: { step: ActivityStreamEntry; open: boolean; onToggle: () => void }) {
  const text = <span className="act-tool-text">{step.text}{step.truncated && <em> (shortened)</em>}</span>
  if (!isLong(step.text)) return <div className="act-tool">{text}</div>
  return (
    <button type="button" className={`act-tool act-tool--expandable${open ? ' is-open' : ''}`} aria-expanded={open} onClick={onToggle}>
      {text}<Icon name={open ? 'chevronUp' : 'chevronDown'} size={14} />
    </button>
  )
}
