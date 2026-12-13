import { useMemo, useState } from 'react'
import { STEP_CATEGORIES, STEP_META, type StepType } from './editorTypes.ts'
import { StepIcon } from './StepIcons.tsx'
import { PALETTE_DRAG_MIME } from './WorkflowFlowCanvas.tsx'

interface StepPaletteProps {
  onAddStep: (type: StepType) => void
}

export default function StepPalette({ onAddStep }: StepPaletteProps) {
  const [filter, setFilter] = useState('')

  const groups = useMemo(() => {
    const q = filter.trim().toLowerCase()
    return STEP_CATEGORIES.map(cat => ({
      label: cat.label,
      items: cat.types
        .map(t => STEP_META[t])
        .filter(m =>
          !q ||
          m.label.toLowerCase().includes(q) ||
          m.type.toLowerCase().includes(q) ||
          m.shortDesc.toLowerCase().includes(q),
        ),
    })).filter(g => g.items.length > 0)
  }, [filter])

  return (
    <div className="wfe-palette">
      <div className="wfe-palette-header">
        <span className="wfe-palette-title">Steps</span>
        <span className="wfe-palette-hint">drag or click</span>
      </div>
      <div className="wfe-palette-search">
        <input
          className="config-input wfe-palette-search-input"
          placeholder="Filter steps…"
          value={filter}
          onChange={e => setFilter(e.target.value)}
        />
      </div>
      {groups.length === 0 && (
        <div className="wfe-palette-empty">No steps match</div>
      )}
      {groups.map(cat => (
        <div key={cat.label} className="wfe-palette-group">
          <div className="wfe-palette-group-label">{cat.label}</div>
          {cat.items.map(meta => (
            <div
              key={meta.type}
              className="wfe-palette-item"
              style={{ '--step-color': meta.color } as React.CSSProperties}
              draggable
              onDragStart={e => {
                e.dataTransfer.setData(PALETTE_DRAG_MIME, meta.type)
                e.dataTransfer.effectAllowed = 'copy'
              }}
              onClick={() => onAddStep(meta.type)}
              title={`${meta.label} (${meta.type}) — ${meta.shortDesc}`}
              role="button"
              tabIndex={0}
              onKeyDown={e => {
                if (e.key === 'Enter' || e.key === ' ') {
                  e.preventDefault()
                  onAddStep(meta.type)
                }
              }}
            >
              <span className="wfe-palette-icon">
                <StepIcon kind={meta.icon} size={14} />
              </span>
              <span className="wfe-palette-label">{meta.label}</span>
            </div>
          ))}
        </div>
      ))}
    </div>
  )
}
