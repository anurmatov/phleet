import { useState } from 'react'
import type { AnyStep } from './editorTypes.ts'
import { deserializeStep, serializeStep } from './treeUtils.ts'
import { validateDefinitionJson } from './validation.ts'

interface JsonPreviewProps {
  root: AnyStep
  onApply?: (newRoot: AnyStep) => void
}

export default function JsonPreview({ root, onApply }: JsonPreviewProps) {
  const canonicalJson = serializeStep(root)
  const [edited, setEdited] = useState<{ base: string; text: string } | null>(null)
  const [copied, setCopied] = useState(false)
  const [applyError, setApplyError] = useState<string | null>(null)
  const [appliedFlash, setAppliedFlash] = useState(false)

  const draft = edited && edited.base === canonicalJson ? edited.text : canonicalJson
  const isDirty = draft !== canonicalJson
  const liveErrors = isDirty ? validateDefinitionJson(draft) : []
  const blockingError = liveErrors.find(e => e.blocking)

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
    } catch (e: unknown) {
      setApplyError(e instanceof Error ? e.message : String(e))
    }
  }

  function handleApply() {
    if (!onApply) return
    const errs = validateDefinitionJson(draft)
    const parseErr = errs.find(
      e => e.message.startsWith('JSON parse error') || e.message.startsWith('Root must be'),
    )
    if (parseErr) {
      setApplyError(parseErr.message)
      return
    }
    try {
      const next = deserializeStep(draft)
      setApplyError(null)
      setEdited(null)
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
                }}
              >
                Reset
              </button>
              <button
                type="button"
                className="wfe-json-apply"
                onClick={handleApply}
                disabled={Boolean(blockingError?.message.startsWith('JSON parse error'))}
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
      {(applyError || blockingError) && (
        <div className="wfe-json-error">
          {applyError ?? `${blockingError!.pathStr}: ${blockingError!.message}`}
        </div>
      )}
      <div className="wfe-json-body">
        {onApply ? (
          <textarea
            className="wfe-json-editor"
            value={draft}
            onChange={e => {
              setEdited({ base: canonicalJson, text: e.target.value })
              setApplyError(null)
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
