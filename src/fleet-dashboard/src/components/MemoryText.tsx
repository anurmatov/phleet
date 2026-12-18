import { createContext, useContext, useEffect, useId, useRef, useState, type CSSProperties } from 'react'
import { createPortal } from 'react-dom'
import { useMemoryIdCache } from '../context/MemoryIdCacheContext'
import MemoryContentView from './MemoryContentView'
import Icon from './Icon'
import Modal from './Modal'

const referencePattern = /\[\[([0-9a-f]{8}(?:-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})?)\]\]|\b([0-9a-f]{8}(?:-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})?)\b/gi

interface Reference {
  text: string
  ids: string[]
}

const OpenReference = createContext<((ids: string[]) => void) | null>(null)
type Preview = NonNullable<Awaited<ReturnType<ReturnType<typeof useMemoryIdCache>['getPreview']>>>

function MemoryChip({ reference, onOpen }: { reference: Reference; onOpen: (ids: string[]) => void }) {
  const { getPreview } = useMemoryIdCache()
  const tooltipId = useId()
  const anchor = useRef<HTMLButtonElement>(null)
  const tooltip = useRef<HTMLDivElement>(null)
  const [hovered, setHovered] = useState(false)
  const [focused, setFocused] = useState(false)
  const [dismissed, setDismissed] = useState(false)
  const [preview, setPreview] = useState<{ id: string; data: Preview; position: CSSProperties } | null>(null)
  const id = reference.ids.length === 1 ? reference.ids[0] : null
  const active = id !== null && (hovered || focused) && !dismissed

  useEffect(() => {
    if (!active || !id) return
    let cancelled = false
    const timer = window.setTimeout(() => {
      void getPreview(id).then(data => {
        if (cancelled || !data || !anchor.current) return
        const rect = anchor.current.getBoundingClientRect()
        const width = Math.min(288, window.innerWidth - 16)
        const left = Math.max(8, Math.min(rect.left, window.innerWidth - width - 8))
        const vertical = window.innerHeight - rect.bottom >= 160
          ? { top: rect.bottom + 6 }
          : { bottom: window.innerHeight - rect.top + 6 }
        setPreview({ id, data, position: { width, left, ...vertical } })
      })
    }, 225)
    function dismiss() { setDismissed(true); setPreview(null) }
    function escape(e: KeyboardEvent) {
      if (e.key === 'Escape') {
        if (tooltip.current || anchor.current === document.activeElement) {
          e.preventDefault()
          e.stopPropagation()
        }
        dismiss()
      }
    }
    window.addEventListener('keydown', escape, true)
    window.addEventListener('scroll', dismiss, true)
    window.addEventListener('resize', dismiss)
    return () => {
      cancelled = true
      window.clearTimeout(timer)
      window.removeEventListener('keydown', escape, true)
      window.removeEventListener('scroll', dismiss, true)
      window.removeEventListener('resize', dismiss)
    }
  }, [active, getPreview, id])

  const shown = active && preview?.id === id ? preview : null
  return (
    <>
      <button ref={anchor} type="button" className="memory-ref-link" aria-haspopup="dialog"
        aria-describedby={shown ? tooltipId : undefined}
        onMouseEnter={() => { setHovered(true); setDismissed(false) }}
        onMouseLeave={() => { setHovered(false); setDismissed(true); setPreview(null) }}
        onFocus={() => { setFocused(true); setDismissed(false) }}
        onBlur={() => { setFocused(false); setDismissed(true); setPreview(null) }}
        onClick={event => {
          event.stopPropagation()
          setPreview(null)
          setDismissed(true)
          onOpen(reference.ids)
        }}>{reference.text}</button>
      {shown && createPortal(
        <div ref={tooltip} className="memory-ref-preview" id={tooltipId} role="tooltip" style={shown.position}>
          <strong>{shown.data.title}</strong>
          <div className="memory-ref-preview-meta">
            {shown.data.project && <span className="memory-cv-chip">{shown.data.project}</span>}
            <span className="memory-cv-chip">{shown.data.type}</span>
          </div>
          {shown.data.snippet && <div className="memory-ref-snippet">{shown.data.snippet}</div>}
        </div>, document.body)}
    </>
  )
}

export default function MemoryText({ children }: { children: string }) {
  const { ids } = useMemoryIdCache()
  const parentOpen = useContext(OpenReference)
  const closeButton = useRef<HTMLButtonElement>(null)
  const [openId, setOpenId] = useState<string | null>(null)
  const [candidates, setCandidates] = useState<string[] | null>(null)

  function open(matches: string[]) {
    closeButton.current?.focus({ preventScroll: true })
    if (matches.length === 1) {
      setOpenId(matches[0])
      setCandidates(null)
    } else {
      setCandidates(matches)
    }
  }

  if (!ids.size) return <>{children}</>
  const segments = []
  let last = 0
  for (const match of children.matchAll(referencePattern)) {
    const id = (match[1] ?? match[2]).toLowerCase()
    const matches = id.length === 8 ? [...ids].filter(value => value.startsWith(id)) : ids.has(id) ? [id] : []
    if (!matches.length) continue
    segments.push(children.slice(last, match.index))
    segments.push(<MemoryChip key={match.index} reference={{ text: match[0], ids: matches }} onOpen={parentOpen ?? open} />)
    last = match.index + match[0].length
  }
  segments.push(children.slice(last))

  function close() {
    if (candidates) {
      closeButton.current?.focus({ preventScroll: true })
      setCandidates(null)
    } else setOpenId(null)
  }

  return (
    <>
      {segments}
      {(openId || candidates) && createPortal(
        <Modal label={candidates ? 'Choose a memory' : 'Memory'} overlayClassName="memory-modal-overlay"
          className={candidates ? 'memory-picker' : 'memory-modal'} onClose={close}>
          <button ref={closeButton} type="button" className="icon-btn memory-modal-close"
            onClick={close} title="Close" aria-label="Close"><Icon name="close" /></button>
          {openId && (
            // Keep the draft and editor mode mounted while the picker is visible.
            <div style={{ display: candidates ? 'none' : 'contents' }}>
              <OpenReference.Provider value={open}>
                <MemoryContentView key={openId} id={openId} onDeleted={close} />
              </OpenReference.Provider>
            </div>
          )}
          {candidates && (
            <>
              <div className="memory-picker-title">Multiple memories match this ID:</div>
              {candidates.map(id => (
                <button type="button" key={id} className="memory-picker-item" onClick={() => open([id])}>{id}</button>
              ))}
              <button type="button" className="memory-cv-btn" onClick={close}>Cancel</button>
            </>
          )}
        </Modal>, document.body)}
    </>
  )
}
