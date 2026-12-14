import { useState } from 'react'
import type { CodexLocalServer } from '../types'
import { checkLocalModel } from '../localModelCheck'
import { CONTEXT_WINDOW_MAX, CONTEXT_WINDOW_MIN } from '../contextWindow'
import {
  LEGACY_CODEX_NOTICE, applySuggestion, describeLocalModelCheck, localModelCheckBody,
  localModelSuggestions, localModelTag, setLocalServer, setLocalTag,
  showLegacyCodexNotice, suggestionNotes, switchRunsOn, v1PathHint,
} from '../localModel'
import type { LocalModelEdits, LocalModelPatch } from '../localModel'
import FieldHint from './FieldHint'

const SERVER_LABELS: Record<CodexLocalServer, string> = { ollama: 'Ollama', lmstudio: 'LM Studio' }

interface LocalModelFieldsProps {
  /** Config edits with the provider resolved; only claude and codex render this. */
  edits: LocalModelEdits
  onEditsChange: (patch: LocalModelPatch) => void
}

export default function LocalModelFields({ edits, onEditsChange }: LocalModelFieldsProps) {
  const isCodex = edits.provider === 'codex'
  const localMode = edits.localMode
  const tag = localModelTag(edits.provider, edits.model)
  const v1Hint = v1PathHint(edits.localBaseUrl)
  const { effortNote, contextHint } = suggestionNotes(edits)
  // #755: Test asks the server now; its answer shows only while the URL and model are what was tested.
  const checkBody = localModelCheckBody(edits)
  const checkKey = checkBody ? `${checkBody.provider}|${checkBody.localBaseUrl}|${checkBody.model}` : ''
  const [testing, setTesting] = useState(false)
  const [tested, setTested] = useState<{ key: string; ok: boolean; text: string } | null>(null)

  async function onTest() {
    if (!checkBody) return
    setTesting(true)
    const result = await checkLocalModel(checkBody)
    setTesting(false)
    setTested(result
      ? { key: checkKey, ok: result.status === 'ok', text: describeLocalModelCheck(result) }
      : { key: checkKey, ok: false, text: 'The check could not run (see the URL and tag rules); Save says why.' })
  }

  return (
    <>
      <div className="config-field">
        <label className="config-label">Runs on</label>
        <div className="model-pills">
          {([false, true] as const).map(local => (
            <button
              key={String(local)}
              type="button"
              className={`model-pill${localMode === local ? ' active' : ''}`}
              aria-pressed={localMode === local}
              onClick={() => onEditsChange(switchRunsOn(edits, local))}
            >
              {local ? 'Local server' : 'Cloud'}
            </button>
          ))}
        </div>
      </div>
      {localMode && (
        <>
          <div className="config-field">
            <label className="config-label">Server URL</label>
            <FieldHint>Origin only; Fleet adds the API path.</FieldHint>
            <input
              className="config-input"
              value={edits.localBaseUrl}
              onChange={e => onEditsChange({ localBaseUrl: e.target.value })}
              placeholder="http://<server-address>:11434"
            />
            {v1Hint && <div className="size-warning-notice">⚠ {v1Hint}</div>}
            {showLegacyCodexNotice(edits) && <div className="size-warning-notice">{LEGACY_CODEX_NOTICE}</div>}
          </div>
          {isCodex && (
            <div className="config-field">
              <label className="config-label">Server</label>
              <select
                className="config-input"
                value={edits.localServer}
                onChange={e => onEditsChange(setLocalServer(edits, e.target.value as CodexLocalServer))}
              >
                {(Object.keys(SERVER_LABELS) as CodexLocalServer[]).map(s => (
                  <option key={s} value={s}>{SERVER_LABELS[s]}</option>
                ))}
              </select>
            </div>
          )}
          <div className="config-field">
            <label className="config-label">Model tag</label>
            <div className="model-selector">
              <input
                className="config-input"
                value={tag}
                onChange={e => onEditsChange(setLocalTag(edits, e.target.value))}
                placeholder="the server's model tag"
              />
              <div className="model-pills">
                {localModelSuggestions(edits.provider).map(s => (
                  <button
                    key={s.tag}
                    type="button"
                    className={`model-pill${tag.trim() === s.tag ? ' active' : ''}`}
                    title={s.tag}
                    onClick={() => onEditsChange(applySuggestion(edits, s))}
                  >
                    {s.label}
                  </button>
                ))}
              </div>
              {effortNote && <div className="model-selector-note">{effortNote}</div>}
            </div>
          </div>
          <div className="config-field">
            <button type="button" className="btn btn-s" disabled={!checkBody || testing} onClick={() => void onTest()}>
              {testing ? 'Testing…' : 'Test server'}
            </button>
            <FieldHint>Asks the server whether it answers and has this model. Save asks too when either changes.</FieldHint>
            {tested && tested.key === checkKey && (
              <div className={`config-feedback config-feedback-${tested.ok ? 'success' : 'error'}`} role="status">{tested.text}</div>
            )}
          </div>
          <div className="config-field">
            <label className="config-label">Context window (tokens)</label>
            <FieldHint>
              Your server's context size (e.g. num_ctx / --ctx). Takes effect on reprovision.
            </FieldHint>
            {contextHint && <FieldHint>{contextHint}</FieldHint>}
            <input
              className="config-input config-input-short"
              type="number"
              min={CONTEXT_WINDOW_MIN}
              max={CONTEXT_WINDOW_MAX}
              step={1}
              value={edits.contextWindow}
              onChange={e => onEditsChange({ contextWindow: e.target.value })}
              placeholder="e.g. 131072"
            />
            {edits.contextWindow.trim() === '' && (
              <div className="size-warning-notice">⚠ Not set: the agent may not compact before the server rejects the prompt.</div>
            )}
          </div>
        </>
      )}
    </>
  )
}
