import { useEffect, useRef } from 'react'
import Icon from '../Icon.tsx'

export default function InspectorClose({ onClose }: { onClose: () => void }) {
  const button = useRef<HTMLButtonElement>(null)
  useEffect(() => {
    const trigger = document.activeElement
    const canvas = document.querySelector<HTMLElement>('.wff-canvas-shell')
    button.current?.focus({ preventScroll: true })
    function escape(event: KeyboardEvent) {
      if (event.key !== 'Escape' || document.querySelector('.wff-popover')) return
      event.stopPropagation() // Keep the surrounding history modal open.
      // Programmatic clicks do not blur inputs. Commit pending edits before unmount.
      button.current?.focus({ preventScroll: true })
      button.current?.click()
    }
    document.addEventListener('keydown', escape, true)
    return () => {
      document.removeEventListener('keydown', escape, true)
      const target = trigger instanceof HTMLElement && trigger.isConnected && trigger !== document.body ? trigger : canvas
      target?.focus({ preventScroll: true })
    }
  }, [])

  return (
    <button ref={button} type="button" className="icon-btn" onClick={onClose} aria-label="Close step inspector">
      <Icon name="close" size={15} />
    </button>
  )
}
