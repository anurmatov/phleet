import type { WorkingAgent } from '../activityFeed'
import { avatarSrc } from '../avatar'
import { Elapsed } from './ActivityCard'
import Avatar from './Avatar'

/** Every agent at work, above the feed and whatever it is filtered by. Press one to see only what it does. */
export default function WorkingNow({ working, selected, onSelect }: {
  working: WorkingAgent[]
  /** The agent the page is filtered by, or empty. */
  selected: string
  onSelect: (name: string) => void
}) {
  return (
    <section className="act-working" aria-label="Working now">
      <h2 className="act-working-title">Working now</h2>
      {working.length === 0 && <span className="act-note">Nobody is at work.</span>}
      {working.map(({ name, avatarVersion, doing, since }) => {
        const pressed = name.toLowerCase() === selected.toLowerCase()
        return (
          <button key={name} type="button" className={`act-worker${pressed ? ' active' : ''}`} aria-pressed={pressed} title={doing}
            onClick={() => onSelect(pressed ? '' : name)}>
            <span className="avatar-standing">
              <Avatar kind="agent" id={name} name={name} src={avatarSrc({ kind: 'agent', id: name }, avatarVersion)} size={26} />
              <span className="dot dot-green" />
            </span>
            <span className="act-who">{name}</span>
            <span className="act-worker-doing">{doing}</span>
            {since && <span className="act-worker-since"><Elapsed from={since} to={null} /></span>}
          </button>
        )
      })}
    </section>
  )
}
