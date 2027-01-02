import { useEffect, useMemo, useRef, useState } from 'react'
import { STEP_TYPES, STEP_META, type StepType } from './editorTypes.ts'
import { StepIcon } from './StepIcons.tsx'

const primary: StepType[] = ['delegate', 'wait_for_signal', 'branch', 'parallel', 'loop', 'child_workflow']
const labels: Partial<Record<StepType, string>> = {
  delegate: 'Run Agent', wait_for_signal: 'Wait for Signal / Approval', child_workflow: 'Sub-workflow',
}

interface AddStepPopoverProps {
  anchor: { x: number; y: number }
  onPick: (type: StepType) => void
  onClose: () => void
}

export default function AddStepPopover({ anchor, onPick, onClose }: AddStepPopoverProps) {
  const [more, setMore] = useState(false)
  const [query, setQuery] = useState('')
  const [activeIdx, setActiveIdx] = useState(0)
  const containerRef = useRef<HTMLDivElement>(null)
  const inputRef = useRef<HTMLInputElement>(null)

  const filteredGroups = useMemo(() => {
    const q = query.trim().toLowerCase()
    if (!q) {
      const types = more ? STEP_TYPES.filter(t => !primary.includes(t)) : primary
      return [{ label: more ? 'More steps' : 'Add step', items: types.map(t => STEP_META[t]) }]
    }
    const score = (m: (typeof STEP_META)[StepType]): number => {
      const label = m.label.toLowerCase()
      const type = m.type.toLowerCase()
      if (label === q || type === q) return 0
      if (label.startsWith(q) || type.startsWith(q)) return 1
      if (label.includes(q) || type.includes(q)) return 2
      return 3
    }
    const matched = STEP_TYPES.map(t => STEP_META[t])
      .filter(
        m =>
          labels[m.type]?.toLowerCase().includes(q) ||
          m.type.toLowerCase().includes(q) ||
          m.label.toLowerCase().includes(q) ||
          m.shortDesc.toLowerCase().includes(q) ||
          m.category.toLowerCase().includes(q),
      )
      .sort((a, b) => score(a) - score(b))
    return matched.length > 0 ? [{ label: 'Matches', items: matched }] : []
  }, [query, more])

  const flatItems = useMemo(
    () => filteredGroups.flatMap(g => g.items),
    [filteredGroups],
  )

  const clampedIdx = flatItems.length === 0 ? 0 : Math.min(activeIdx, flatItems.length - 1)

  useEffect(() => {
    inputRef.current?.focus()
  }, [])

  useEffect(() => {
    function handlePointerDown(e: MouseEvent) {
      if (containerRef.current && !containerRef.current.contains(e.target as Node)) {
        onClose()
      }
    }
    function handleKey(e: KeyboardEvent) {
      if (e.key === 'Escape') {
        e.stopPropagation()
        onClose()
      }
    }
    document.addEventListener('mousedown', handlePointerDown)
    document.addEventListener('keydown', handleKey, true)
    return () => {
      document.removeEventListener('mousedown', handlePointerDown)
      document.removeEventListener('keydown', handleKey, true)
    }
  }, [onClose])

  // Clamp popover inside viewport bounds
  const popW = Math.min(330, window.innerWidth - 24)
  const popH = 420
  const vw = typeof window !== 'undefined' ? window.innerWidth : 1280
  const vh = typeof window !== 'undefined' ? window.innerHeight : 800
  const left = Math.max(12, Math.min(anchor.x - popW / 2, vw - popW - 12))
  const top = Math.max(12, Math.min(anchor.y + 12, vh - popH - 12))

  function handleInputKeyDown(e: React.KeyboardEvent) {
    if (e.key === 'ArrowDown') {
      e.preventDefault()
      if (flatItems.length > 0) setActiveIdx(i => (i + 1) % flatItems.length)
    } else if (e.key === 'ArrowUp') {
      e.preventDefault()
      if (flatItems.length > 0) setActiveIdx(i => (i - 1 + flatItems.length) % flatItems.length)
    } else if (e.key === 'Enter') {
      e.preventDefault()
      const chosen = flatItems[clampedIdx]
      if (chosen) onPick(chosen.type)
    }
  }

  let runningIndex = 0

  return (
    <div
      ref={containerRef}
      className="wff-popover"
      style={{ left, top, width: popW }}
      role="dialog"
      aria-label="Add step"
    >
      <div className="wff-popover-search">
        <input
          ref={inputRef}
          className="wff-popover-input"
          placeholder="Search step types…"
          value={query}
          onChange={e => {
            setQuery(e.target.value)
            setActiveIdx(0)
          }}
          onKeyDown={handleInputKeyDown}
        />
      </div>
      <div className="wff-popover-list">
        {filteredGroups.length === 0 && (
          <div className="wff-popover-empty">No matching step types</div>
        )}
        {filteredGroups.map(group => (
          <div key={group.label} className="wff-popover-group">
            <div className="wff-popover-group-label">{group.label}</div>
            {group.items.map(meta => {
              const idx = runningIndex++
              const isActive = idx === clampedIdx
              return (
                <button
                  key={meta.type}
                  type="button"
                  className={`wff-popover-item${isActive ? ' active' : ''}`}
                  style={{ '--step-color': meta.color } as React.CSSProperties}
                  onMouseEnter={() => setActiveIdx(idx)}
                  onClick={() => onPick(meta.type)}
                >
                  <span className="wff-popover-item-icon">
                    <StepIcon kind={meta.icon} size={15} />
                  </span>
                  <span className="wff-popover-item-text">
                    <span className="wff-popover-item-label">{labels[meta.type] ?? meta.label}</span>
                    <span className="wff-popover-item-desc">{meta.shortDesc}</span>
                  </span>
                </button>
              )
            })}
          </div>
        ))}
      </div>
      {!query.trim() && (
        <button className="wff-popover-more" onClick={() => { setMore(!more); setActiveIdx(0) }}>
          {more ? '← Main steps' : 'More (13) →'}
        </button>
      )}
    </div>
  )
}
