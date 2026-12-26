import { useEffect, useRef, useState } from 'react'
import Icon from './Icon'
import { QUICK_REACTIONS } from '../chatReactions'
import type { Actor, Reaction } from '../chatProtocol'

/** Put an emoji on the message (`on`) or take it off. */
export type OnReact = (eventId: string, emoji: string, on: boolean) => void

const isMe = (actor: Actor, principalId: string) => actor.kind === 'user' && actor.id === principalId

/** Who reacted, the reader first and called "You". */
function who(actors: readonly Actor[], principalId: string): string {
  const others = actors.filter(actor => !isMe(actor, principalId)).map(actor => actor.name)
  return (others.length < actors.length ? ['You', ...others] : others).join(', ')
}

/** The emoji on a message, each with how many put it there; pressing one adds or takes off the reader's own (#878). */
export function ReactionChips({ eventId, reactions, principalId, onReact }: {
  eventId: string
  reactions: readonly Reaction[]
  principalId: string
  /** Absent where reacting is not offered: the chips are then only read. */
  onReact?: OnReact
}) {
  if (reactions.length === 0) return null
  return (
    <div className="chat-reactions" role="group" aria-label="Reactions">
      {reactions.map(({ emoji, actors }) => {
        const mine = actors.some(actor => isMe(actor, principalId))
        const names = who(actors, principalId)
        return (
          <button key={emoji} type="button" className="chat-reaction" aria-pressed={mine} disabled={!onReact}
            title={names} aria-label={`${emoji} ${names}`} onClick={() => onReact?.(eventId, emoji, !mine)}>
            <span aria-hidden="true">{emoji}</span>{actors.length}
          </button>
        )
      })}
    </div>
  )
}

/** The button that offers the usual emoji for a message. One the reader already used is taken off. */
export function ReactionPicker({ eventId, reactions, principalId, onReact }: {
  eventId: string
  reactions: readonly Reaction[]
  principalId: string
  onReact: OnReact
}) {
  const [open, setOpen] = useState(false)
  const root = useRef<HTMLSpanElement>(null)
  const button = useRef<HTMLButtonElement>(null)
  useEffect(() => {
    if (!open) return
    root.current?.querySelector<HTMLButtonElement>('.chat-react-options button')?.focus()
    const away = (event: PointerEvent) => {
      if (!root.current?.contains(event.target as Node)) setOpen(false)
    }
    document.addEventListener('pointerdown', away)
    return () => document.removeEventListener('pointerdown', away)
  }, [open])

  const close = () => { setOpen(false); button.current?.focus() }
  const mine = new Set(reactions.filter(({ actors }) => actors.some(actor => isMe(actor, principalId))).map(({ emoji }) => emoji))
  return (
    <span className="chat-react" ref={root}
      onKeyDown={event => { if (open && event.key === 'Escape') { event.stopPropagation(); close() } }}
      onBlur={event => { if (event.relatedTarget && !event.currentTarget.contains(event.relatedTarget)) setOpen(false) }}>
      <button type="button" ref={button} className={`copy-btn chat-react-btn${open ? ' chat-react-btn--open' : ''}`}
        title="React" aria-label="React" aria-expanded={open} onClick={() => setOpen(!open)}>
        <Icon name="react" size={14} />
      </button>
      {open && (
        <span className="chat-react-options" role="group" aria-label="Choose a reaction">
          {QUICK_REACTIONS.map(emoji => (
            <button key={emoji} type="button" aria-label={emoji} aria-pressed={mine.has(emoji)}
              onClick={() => { onReact(eventId, emoji, !mine.has(emoji)); close() }}>{emoji}</button>
          ))}
        </span>
      )}
    </span>
  )
}
