import { useState, type ChangeEventHandler, type TextareaHTMLAttributes } from 'react'
import AgentMarkdown from './AgentMarkdown'

type Mode = 'edit' | 'preview'

/**
 * A markdown textarea with an Edit / Preview toggle (#810). Edit is the caller's own textarea, every
 * prop passed through. Preview renders the same text through AgentMarkdown, the dashboard's one
 * markdown renderer. The text stays the caller's state, so switching never loses a draft.
 */
export default function MarkdownEditor({ value, onChange, rows, ...textarea }:
  Omit<TextareaHTMLAttributes<HTMLTextAreaElement>, 'value' | 'onChange'> & {
    value: string
    onChange: ChangeEventHandler<HTMLTextAreaElement>
  }) {
  const [mode, setMode] = useState<Mode>('edit')
  return (
    <div className="md-editor">
      <div className="seg md-editor-toggle" role="group" aria-label="Editor mode">
        {(['edit', 'preview'] as const).map(m => (
          <button key={m} type="button" className={`seg-btn${mode === m ? ' active' : ''}`} aria-pressed={mode === m}
            onClick={() => setMode(m)}>
            {m === 'edit' ? 'Edit' : 'Preview'}
          </button>
        ))}
      </div>
      {mode === 'edit' ? (
        <textarea value={value} onChange={onChange} rows={rows} {...textarea} />
      ) : (
        // As tall as the textarea it replaces, so the page does not jump; longer text scrolls inside.
        <div className="md-editor-preview memory-cv-content memory-cv-content--md"
          style={rows ? { height: `calc(${rows} * 1.55 * var(--fs-s) + 26px)` } : undefined}>
          {value.trim()
            ? <AgentMarkdown text={value} copyCode />
            : <p className="md-editor-empty">Nothing to preview.</p>}
        </div>
      )}
    </div>
  )
}
