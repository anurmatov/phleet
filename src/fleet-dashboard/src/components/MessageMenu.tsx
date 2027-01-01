import { useEffect, useRef, useState } from 'react'
import CopyButton from './CopyButton'
import Icon from './Icon'

/** What else can be done with a message (#996), behind `···`. Only what is given here is offered. */
export default function MessageMenu({ onListen, onForward, text, link, onDelete }: {
  onListen?: () => void
  onForward?: () => void
  /** What Copy text copies. */
  text?: string
  /** What Copy link copies. */
  link?: string
  onDelete?: () => void
}) {
  const [open, setOpen] = useState(false)
  const root = useRef<HTMLSpanElement>(null)
  const button = useRef<HTMLButtonElement>(null)
  const menu = useRef<HTMLSpanElement>(null)
  useEffect(() => {
    if (!open || !root.current || !menu.current) return
    // Below the message, or above it where only that is in view.
    const line = (root.current.closest('.chat-meta') ?? root.current).getBoundingClientRect()
    const view = (root.current.closest('.chat-scroll') ?? document.documentElement).getBoundingClientRect()
    const needed = menu.current.offsetHeight + 8
    menu.current.classList.toggle('chat-more-menu--up', view.bottom - line.bottom < needed && line.top - view.top >= needed)
    menu.current.querySelector('button')?.focus()
    const away = (event: PointerEvent) => {
      if (!root.current?.contains(event.target as Node)) setOpen(false)
    }
    document.addEventListener('pointerdown', away)
    return () => document.removeEventListener('pointerdown', away)
  }, [open])

  const rest = Boolean(onListen || onForward || text || link)
  if (!rest && !onDelete) return null

  const close = () => { setOpen(false); button.current?.focus() }
  // Closed first: a dialog gives the focus back to what had it.
  const then = (act: () => void) => () => { close(); act() }
  return (
    <span className="chat-more" ref={root}
      onKeyDown={event => { if (open && event.key === 'Escape') { event.stopPropagation(); close() } }}
      onBlur={event => { if (event.relatedTarget && !event.currentTarget.contains(event.relatedTarget)) setOpen(false) }}>
      <button type="button" ref={button} className={`copy-btn chat-more-btn${open ? ' chat-more-btn--open' : ''}`}
        title="More actions" aria-label="More actions" aria-expanded={open} onClick={() => setOpen(!open)}>
        <Icon name="more" size={14} />
      </button>
      {open && (
        <span className="menu chat-more-menu" ref={menu} role="group" aria-label="More actions">
          {onListen && <button type="button" className="menu-item" onClick={then(onListen)}><Icon name="speaker" size={16} />Listen</button>}
          {onForward && <button type="button" className="menu-item" onClick={then(onForward)}><Icon name="forward" size={16} />Forward</button>}
          {text && <CopyButton text={text} label="Copy text" inMenu />}
          {link && <CopyButton text={link} label="Copy link" icon="integrations" inMenu />}
          {rest && onDelete && <span className="chat-more-divider" role="separator" />}
          {onDelete && <button type="button" className="menu-item menu-item-danger" onClick={then(onDelete)}><Icon name="trash" size={16} />Delete</button>}
        </span>
      )}
    </span>
  )
}
