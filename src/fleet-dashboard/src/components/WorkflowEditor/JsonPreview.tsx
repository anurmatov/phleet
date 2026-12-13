import { useEffect, useState } from 'react'
import type { AnyStep } from './editorTypes.ts'
import { deserializeStep, serializeStep } from './treeUtils.ts'
import { validateDefinitionJson } from './validation.ts'

interface JsonPreviewProps {
  root: AnyStep
  onApply?: (newRoot: AnyStep) => void
  /** Told whether the text holds edits not yet applied to the canvas (false again on unmount). */
  onDraftDirtyChange?: (dirty: boolean) => void
}

export default function JsonPreview({ root, onApply, onDraftDirtyChange }: JsonPreviewProps) {
  const canonicalJson = serializeStep(root)
  const [edited, setEdited] = useState<{ base: string; text: string } | null>(null)
  const [copied, setCopied] = useState(false)
  const [applyError, setApplyError] = useState<string | null>(null)
  const [appliedFlash, setAppliedFlash] = useState(false)

  const draft = edited && edited.base === canonicalJson ? edited.text : canonicalJson
  const isDirty = draft !== canonicalJson
  const liveErrors = isDirty ? validateDefinitionJson(draft) : []
  // A structural error (bad JSON, wrong field type, not a step) keeps the draft off the canvas.
  const shownError = liveErrors.find(e => e.structural) ?? liveErrors.find(e => e.blocking)

  useEffect(() => {
    onDraftDirtyChange?.(isDirty)
  }, [isDirty, onDraftDirtyChange])
  useEffect(() => () => onDraftDirtyChange?.(false), [onDraftDirtyChange])

  function handleCopy() {
    navigator.clipboard.writeText(draft).then(() => {
      setCopied(true)
      setTimeout(() => setCopied(false), 1500)
    })
  }

  function handleFormat() {
    try {
      const formatted = JSON.stringify(JSON.parse(draft), null, 2)
      setEdited({ base: canonicalJson, text: formatted })
      setApplyError(null)
      onDraftDirtyChange?.(formatted !== canonicalJson)
    } catch (e: unknown) {
      setApplyError(e instanceof Error ? e.message : String(e))
    }
  }

  function handleApply() {
    if (!onApply) return
    const structural = validateDefinitionJson(draft).find(e => e.structural)
    if (structural) {
      setApplyError(`${structural.pathStr}: ${structural.message}`)
      return
    }
    try {
      const next = deserializeStep(draft)
      setApplyError(null)
      setEdited(null)
      onDraftDirtyChange?.(false)
      onApply(next)
      setAppliedFlash(true)
      setTimeout(() => setAppliedFlash(false), 1400)
    } catch (e: unknown) {
      setApplyError(e instanceof Error ? e.message : String(e))
    }
  }

  return (
    <div className="wfe-json-preview">
      <div className="wfe-json-toolbar">
        <span className="wfe-json-label">
          UWE JSON
          {isDirty && <span className="wfe-json-dirty"> · edited</span>}
        </span>
        <div className="wfe-json-actions">
          <button type="button" className="wfe-json-copy" onClick={handleFormat}>Format</button>
          {onApply && isDirty && (
            <>
              <button
                type="button"
                className="wfe-json-copy"
                onClick={() => {
                  setEdited(null)
                  setApplyError(null)
                  onDraftDirtyChange?.(false)
                }}
              >
                Reset
              </button>
              <button
                type="button"
                className="wfe-json-apply"
                onClick={handleApply}
                disabled={Boolean(shownError?.structural)}
              >
                {appliedFlash ? 'Applied!' : 'Apply to canvas'}
              </button>
            </>
          )}
          <button type="button" className="wfe-json-copy" onClick={handleCopy}>
            {copied ? 'Copied!' : 'Copy'}
          </button>
        </div>
      </div>
      {(applyError || shownError) && (
        <div className="wfe-json-error">
          {applyError ?? `${shownError!.pathStr}: ${shownError!.message}`}
        </div>
      )}
      <div className="wfe-json-body">
        {onApply ? (
          <textarea
            className="wfe-json-editor"
            value={draft}
            onChange={e => {
              const nextText = e.target.value
              setEdited({ base: canonicalJson, text: nextText })
              setApplyError(null)
              onDraftDirtyChange?.(nextText !== canonicalJson)
            }}
            spellCheck={false}
            aria-label="Workflow definition JSON"
          />
        ) : (
          <pre className="wfe-json-pre">{canonicalJson}</pre>
        )}
      </div>
    </div>
  )
}
