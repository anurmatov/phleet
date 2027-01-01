import { useEffect, useRef, useState } from 'react'
import { browserClipboard, copyText } from '../clipboard'
import Icon from './Icon'

/**
 * A small button that puts text on the clipboard and says whether it went. It never claims
 * "Copied" for a copy the browser refused.
 */
export default function CopyButton({ text, label, className, icon = 'copy', inMenu = false }: {
  text: string; label: string; className?: string; icon?: 'copy' | 'integrations'
  /** As an item of a menu, which says in words what the small button has as its name. */
  inMenu?: boolean
}) {
  const [state, setState] = useState<'idle' | 'copied' | 'failed'>('idle')
  const timer = useRef<number | null>(null)

  useEffect(() => () => { if (timer.current !== null) window.clearTimeout(timer.current) }, [])

  async function copy() {
    const went = await copyText(text, browserClipboard())
    setState(went ? 'copied' : 'failed')
    if (timer.current !== null) window.clearTimeout(timer.current)
    timer.current = window.setTimeout(() => setState('idle'), 1800)
  }

  const said = state === 'copied' ? 'Copied' : state === 'failed' ? 'Could not copy' : label
  const shown = state === 'copied' ? 'check' : state === 'failed' ? 'warning' : icon
  if (inMenu) {
    return (
      <button type="button" className="menu-item" onClick={() => void copy()} aria-label={label}>
        <Icon name={shown} size={16} /><span role="status">{said}</span>
      </button>
    )
  }
  return (
    <button type="button" className={`copy-btn${state !== 'idle' ? ` copy-btn--${state}` : ''}${className ? ` ${className}` : ''}`}
      onClick={() => void copy()} title={said} aria-label={label}>
      <Icon name={shown} size={14} />
      <span className="copy-btn-said" role="status">{state === 'idle' ? '' : said}</span>
    </button>
  )
}
