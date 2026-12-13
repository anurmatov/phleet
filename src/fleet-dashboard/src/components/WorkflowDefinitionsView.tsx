import { useState, useRef } from 'react'
import type { WorkflowDefinitionsState } from '../hooks/useWorkflowDefinitions'
import { useTick } from '../hooks/useTick'
import { relativeTime } from '../utils'
import { definitionVersions, type ComparedVersion } from '../versionHistory'
import FieldHint from './FieldHint'
import Icon from './Icon'
import VersionCompare, { CompareButton, openFromRow } from './VersionCompare'
import { validateDefinitionJson } from './WorkflowEditor/validation'

// A namespace keeps one colour across the list, taken from the theme so it reads in both.
const NS_COLOR_PALETTE = ['var(--info)', 'var(--purple)', 'var(--accent)', 'var(--warn)', 'var(--danger)']

function nsColor(namespace: string, namespaces: string[]): string {
  const idx = namespaces.indexOf(namespace)
  if (idx === -1) return 'var(--text-3)'
  return NS_COLOR_PALETTE[idx % NS_COLOR_PALETTE.length]
}

/** A version's date in the comparison: the day and the minute, in the reader's own time. */
function formatWhen(iso: string): string {
  const date = new Date(iso)
  return Number.isNaN(date.getTime()) ? iso : date.toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' })
}

function validateDefinition(json: string) {
  return validateDefinitionJson(json).map(e => ({
    message: e.pathStr && !e.message.startsWith('JSON parse error') && !e.message.startsWith('Root must be')
      ? `${e.pathStr}: ${e.message}`
      : e.message,
    blocking: e.blocking,
  }))
}

interface WorkflowDefinitionsViewProps {
  /** The page's state and requests (hooks/useWorkflowDefinitions.ts). */
  state: WorkflowDefinitionsState
  namespaces: string[]
}

export default function WorkflowDefinitionsView({ state, namespaces }: WorkflowDefinitionsViewProps) {
  const {
    definitions, loading,
    expanded: expandedDef,
    details: defDetails,
    detailLoading: defDetailLoading,
    edits: defEdits,
    reasons: defReasons,
    saveState: defSaveState,
    saveMsg: defSaveMsg,
    selectedVersion: defSelectedVersion,
    rollbackConfirm: defRollbackConfirm,
    toggleConfirm: defToggleConfirm,
    toggleState: defToggleState,
    toggleMsg: defToggleMsg,
    nsFilter,
    search: searchQuery,
    showNew: showNewForm,
    newForm,
    newState: newFormState,
    newMsg: newFormMsg,
    toggleExpand: onToggleExpand,
    setEdit: onSetEdit,
    setReason: onSetReason,
    save: onSave,
    selectVersion: onSelectVersion,
    rollbackClick: onRollbackClick,
    toggleActive: onToggleActive,
    toggleConfirmClick: onToggleConfirmClick,
    setNsFilter: onNsFilter,
    setSearch: onSearch,
    setShowNew: onShowNewForm,
    changeNewForm: onNewFormChange,
    create: onNewFormSubmit,
    load: onRefresh,
  } = state
  // The rows show ages ("3m ago"): redraw as the clock moves.
  useTick()
  const [validatedEdits, setValidatedEdits] = useState<Record<string, string>>({})
  const validationTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null)
  const [debouncedNewFormDef, setDebouncedNewFormDef] = useState('')
  const newFormTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null)

  const filtered = definitions.filter(d => {
    if (nsFilter !== 'all' && d.namespace !== nsFilter) return false
    if (searchQuery && !d.name.toLowerCase().includes(searchQuery.toLowerCase())) return false
    return true
  })
  const activeCount = definitions.filter(d => d.isActive).length
  const inactiveCount = definitions.length - activeCount

  const defaultTaskQueue = (ns: string) => ns

  return (
    <div className="view-page">
      <div className="view-page-header">
        <h1 className="view-page-title">
          Definitions
          {definitions.length > 0 && (
            <span className="section-count">{activeCount} active · {inactiveCount} inactive</span>
          )}
        </h1>
        <div style={{ display: 'flex', gap: 8 }}>
          <button className="icon-btn completed-refresh-btn" onClick={onRefresh} disabled={loading} title="Refresh definitions" aria-label="Refresh definitions"><Icon name="refresh" /></button>
          <button className="btn view-page-action" onClick={() => state.openEditor(null)}><Icon name="workflows" size={16} />Visual editor</button>
          <button className={`btn view-page-action${showNewForm ? '' : ' btn-primary'}`} onClick={() => onShowNewForm(!showNewForm)}>
            {showNewForm ? 'Cancel' : <><Icon name="plus" size={16} />New from JSON</>}
          </button>
        </div>
      </div>

      {/* Namespace filter + search */}
      <div className="wfd-toolbar">
        <div className="wfd-ns-pills">
          {['all', ...namespaces].map(ns => (
            <button
              key={ns}
              className={`wfd-ns-pill${nsFilter === ns ? ' active' : ''}`}
              onClick={() => onNsFilter(ns)}
            >{ns}</button>
          ))}
        </div>
        <input
          className="config-input wfd-search"
          placeholder="Search definitions…"
          value={searchQuery}
          onChange={e => onSearch(e.target.value)}
        />
      </div>

      {/* New definition inline form */}
      {showNewForm && (
        <div className="wfd-new-form">
          <div className="wfd-new-form-title">New Workflow Definition</div>
          <div className="wfd-new-form-fields">
            <div className="wfd-form-row">
              <label className="config-label">Name <span className="wfd-required">*</span></label>
              <FieldHint>Workflow type name as registered in Temporal (e.g. <code>MyCustomWorkflow</code>). Must be unique per namespace. PascalCase by convention.</FieldHint>
              <input
                className="config-input"
                placeholder="e.g. MyWorkflow"
                value={newForm.name}
                onChange={e => onNewFormChange('name', e.target.value)}
              />
              {newForm.name && !/^[a-zA-Z0-9_-]+$/.test(newForm.name) && (
                <div className="wfd-field-error">No spaces or special characters except - _</div>
              )}
            </div>
            <div className="wfd-form-row wfd-form-row-inline">
              <div>
                <label className="config-label">Namespace <span className="wfd-required">*</span></label>
                <FieldHint>Temporal namespace this workflow runs in (e.g. <code>fleet</code>). Determines which worker picks it up.</FieldHint>
                <select
                  className="config-input"
                  value={newForm.namespace}
                  onChange={e => {
                    onNewFormChange('namespace', e.target.value)
                    onNewFormChange('taskQueue', defaultTaskQueue(e.target.value))
                  }}
                >
                  <option value="">— select —</option>
                  {namespaces.map(ns => <option key={ns} value={ns}>{ns}</option>)}
                </select>
              </div>
              <div>
                <label className="config-label">Task Queue <span className="wfd-required">*</span></label>
                <FieldHint>Temporal task queue name. By convention, matches namespace (e.g. <code>fleet</code> → <code>fleet</code>).</FieldHint>
                <select
                  className="config-input"
                  value={newForm.taskQueue}
                  onChange={e => onNewFormChange('taskQueue', e.target.value)}
                >
                  <option value="">— select —</option>
                  {namespaces.map(ns => <option key={ns} value={ns}>{ns}</option>)}
                </select>
              </div>
            </div>
            <div className="wfd-form-row">
              <label className="config-label">Description</label>
              <FieldHint>Optional human-readable summary shown in the workflow type picker when starting a workflow.</FieldHint>
              <input
                className="config-input"
                placeholder="optional"
                value={newForm.description}
                onChange={e => onNewFormChange('description', e.target.value)}
              />
            </div>
            <div className="wfd-form-row">
              <label className="config-label">Definition JSON <span className="wfd-required">*</span></label>
              <FieldHint>UWE step tree JSON. The root must be a step object with a <code>type</code> field (e.g. <code>sequence</code>, <code>parallel</code>, <code>delegate</code>).</FieldHint>
              <textarea
                className="instr-editor"
                rows={8}
                spellCheck={false}
                placeholder={'{\n  "type": "sequence",\n  "steps": []\n}'}
                value={newForm.definition}
                onChange={e => {
                  onNewFormChange('definition', e.target.value)
                  if (newFormTimerRef.current) clearTimeout(newFormTimerRef.current)
                  newFormTimerRef.current = setTimeout(() => setDebouncedNewFormDef(e.target.value), 500)
                }}
              />
              <NewDefValidation json={debouncedNewFormDef} />
            </div>
          </div>
          <div className="wfd-new-form-actions">
            <button
              className="config-save-btn"
              disabled={
                newFormState === 'saving' ||
                !newForm.name || !/^[a-zA-Z0-9_-]+$/.test(newForm.name) ||
                !newForm.namespace || !newForm.taskQueue ||
                !newForm.definition ||
                validateDefinition(newForm.definition).some(e => e.blocking)
              }
              onClick={onNewFormSubmit}
            >
              {newFormState === 'saving' ? '…' : 'Create'}
            </button>
            <button className="wfd-cancel-btn" onClick={() => onShowNewForm(false)}>Cancel</button>
            {(newFormState === 'success' || newFormState === 'error') && (
              <span className={`config-feedback config-feedback-${newFormState}`}>{newFormMsg}</span>
            )}
          </div>
        </div>
      )}

      {loading && <div className="view-empty">Loading…</div>}
      {!loading && filtered.length === 0 && (
        <div className="view-empty">
          {definitions.length === 0 ? 'No workflow definitions found.' : 'No results match filters.'}
        </div>
      )}

      <div className="instructions-list">
        {filtered.map(def => {
          const isOpen = expandedDef === def.name
          const detail = defDetails[def.name]
          const detailLoading = defDetailLoading[def.name] ?? false
          const editContent = defEdits[def.name] ?? ''
          const reason = defReasons[def.name] ?? ''
          const saveState = defSaveState[def.name] ?? 'idle'
          const saveMsg = defSaveMsg[def.name] ?? ''
          const selVer = defSelectedVersion[def.name] ?? null
          const rbKey = defRollbackConfirm[def.name] ?? null
          const toggleConfirming = defToggleConfirm[def.name] ?? false
          const toggleState = defToggleState[def.name] ?? 'idle'
          const toggleMsg = defToggleMsg[def.name] ?? ''

          const currentDef = detail?.definition ?? ''
          // Each version with the date, author and reason of the write that made it: what the
          // history rows print and what the comparison's header prints, from the one reading.
          const described = isOpen && detail ? definitionVersions(detail) : []
          const describedAs = (version: number) => described.find(v => v.number === version)

          const validatedContent = validatedEdits[def.name] ?? editContent
          const validationErrors = validatedContent ? validateDefinition(validatedContent) : []
          const hasBlockingErrors = editContent ? validateDefinition(editContent).some(e => e.blocking) : false
          const isDirty = editContent !== currentDef

          return (
            <div
              key={def.name}
              className={`instr-row${!def.isActive ? ' wfd-row-inactive' : ''}`}
            >
              <div className="instr-header" onClick={() => onToggleExpand(def.name)}>
                <span className="instr-name">{def.name}</span>
                <span className="instr-meta">
                  <span
                    className="wfd-ns-badge"
                    style={{ color: nsColor(def.namespace, namespaces) }}
                  >{def.namespace}</span>
                  <span className="instr-version">v{def.version}</span>
                  <span className={`wfd-active-badge${def.isActive ? ' active' : ' inactive'}`}>
                    {def.isActive ? 'active' : 'inactive'}
                  </span>
                  <span className="instr-total">{def.taskQueue}</span>
                  <span className="instr-total">{relativeTime(def.updatedAt)}</span>
                </span>
                <div className="wfd-row-actions" onClick={e => e.stopPropagation()}>
                  <button className="cred-action-btn wfe-row-edit-btn" onClick={() => state.openEditor(def.name)}>Edit</button>
                  {toggleState === 'idle' || toggleState === 'pending' ? (
                    <button
                      className={`wfd-toggle-btn${toggleConfirming ? ' confirming' : ''}`}
                      disabled={toggleState === 'pending'}
                      onClick={() => {
                        if (toggleConfirming) {
                          onToggleActive(def.name, !def.isActive)
                        } else {
                          onToggleConfirmClick(def.name)
                        }
                      }}
                    >
                      {toggleState === 'pending'
                        ? '…'
                        : toggleConfirming
                          ? `confirm ${def.isActive ? 'disable' : 'enable'}?`
                          : def.isActive ? 'disable' : 'enable'}
                    </button>
                  ) : (
                    <span className={`config-feedback config-feedback-${toggleState}`}>{toggleMsg}</span>
                  )}
                </div>
                <span className={`history-toggle${isOpen ? ' open' : ''}`}><Icon name="chevronDown" size={18} /></span>
              </div>

              {isOpen && (
                <div className="instr-detail">
                  {detailLoading && <div className="config-loading">Loading…</div>}
                  {!detailLoading && detail && (
                    <div className="instr-body">
                      {/* Left: JSON editor */}
                      <div className="instr-editor-col">
                        <div className="config-label" style={{ marginBottom: 4 }}>
                          Definition JSON (v{detail.version})
                        </div>
                        <textarea
                          className="instr-editor"
                          value={editContent}
                          onChange={e => {
                            onSetEdit(def.name, e.target.value)
                            if (validationTimerRef.current) clearTimeout(validationTimerRef.current)
                            validationTimerRef.current = setTimeout(() => {
                              setValidatedEdits(prev => ({ ...prev, [def.name]: e.target.value }))
                            }, 500)
                          }}
                          rows={20}
                          spellCheck={false}
                        />
                        {/* Validation bar */}
                        {editContent && validationErrors.length > 0 && (
                          <div className="wfd-validation-bar">
                            {validationErrors.map((err, i) => (
                              <div key={i} className={`wfd-validation-item${err.blocking ? ' blocking' : ' warning'}`}>
                                {err.blocking ? '✕' : '⚠'} {err.message}
                              </div>
                            ))}
                          </div>
                        )}
                        <div className="instr-save-row">
                          <div style={{ flex: 1, minWidth: 0 }}>
                            <FieldHint>Short note explaining this version. Shown in version history.</FieldHint>
                            <input
                              className="config-input instr-reason-input"
                              placeholder="reason (optional)"
                              value={reason}
                              onChange={e => onSetReason(def.name, e.target.value)}
                              style={{ width: '100%' }}
                            />
                          </div>
                          <button
                            className="config-save-btn"
                            disabled={saveState === 'saving' || !isDirty || hasBlockingErrors}
                            onClick={() => onSave(def.name)}
                          >
                            {saveState === 'saving' ? '…' : `Save v${detail.version + 1}`}
                          </button>
                          {(saveState === 'success' || saveState === 'error') && (
                            <span className={`config-feedback config-feedback-${saveState}`}>{saveMsg}</span>
                          )}
                        </div>
                      </div>

                      {/* Right: Version history */}
                      <div className="instr-history-col">
                        <div className="config-label" style={{ marginBottom: 4 }}>Version history</div>
                        <div className="instr-version-list">
                          {detail.versions.length === 0 && (
                            <div className="wfd-no-versions">No previous versions.</div>
                          )}
                          {/* Current version entry */}
                          <div
                            className="instr-version-item current"
                            onClick={e => openFromRow(e, () => onSelectVersion(def.name, detail.version))}
                          >
                            <div className="instr-version-header">
                              <span className="instr-version-num">v{detail.version}</span>
                              <span className="instr-current-badge">current</span>
                              <CompareButton version={detail.version} onOpen={() => onSelectVersion(def.name, detail.version)} />
                            </div>
                            <VersionFacts version={describedAs(detail.version)} />
                          </div>
                          {detail.versions.map(v => {
                            const isRbConfirming = rbKey === `${def.name}:${v.version}`
                            return (
                              <div
                                key={v.version}
                                className="instr-version-item"
                                onClick={e => openFromRow(e, () => onSelectVersion(def.name, v.version))}
                              >
                                <div className="instr-version-header">
                                  <span className="instr-version-num">v{v.version}</span>
                                  <CompareButton version={v.version} onOpen={() => onSelectVersion(def.name, v.version)} />
                                  <button
                                    className={`instr-rollback-btn${isRbConfirming ? ' confirming' : ''}`}
                                    disabled={saveState === 'saving'}
                                    onClick={e => { e.stopPropagation(); onRollbackClick(def.name, v.version) }}
                                    title={isRbConfirming ? 'Click again to confirm' : `Rollback to v${v.version}`}
                                  >
                                    {isRbConfirming
                                      ? `confirm rollback to v${v.version}?`
                                      : 'rollback'}
                                  </button>
                                </div>
                                <VersionFacts version={describedAs(v.version)} />
                              </div>
                            )
                          })}
                        </div>

                        {selVer !== null && (
                          <VersionCompare
                            name={def.name}
                            versions={described.map(v => ({ ...v, when: v.when ? formatWhen(v.when) : null }))}
                            current={detail.version}
                            chosen={selVer}
                            format="json"
                            onClose={() => onSelectVersion(def.name, null)}
                          />
                        )}
                      </div>
                    </div>
                  )}
                </div>
              )}
            </div>
          )
        })}
      </div>
    </div>
  )
}

/**
 * Under a history row's number: when that version was written, by whom and why. The age is shown
 * and the date itself is its tooltip, the same date the comparison's header prints. What is not
 * known of a version is left out, not filled in.
 */
function VersionFacts({ version }: { version: ComparedVersion | undefined }) {
  if (!version) return null
  return (
    <>
      {(version.when || version.by) && (
        <div className="instr-version-meta">
          {version.when && <span title={formatWhen(version.when)}>{relativeTime(version.when)}</span>}
          {version.by && <span>{version.by}</span>}
        </div>
      )}
      {version.reason && <div className="instr-version-reason">{version.reason}</div>}
    </>
  )
}

function NewDefValidation({ json }: { json: string }) {
  if (!json) return null
  const errors = validateDefinition(json)
  if (errors.length === 0) return <div className="wfd-validation-ok">✓ Valid</div>
  return (
    <div className="wfd-validation-bar">
      {errors.map((err, i) => (
        <div key={i} className={`wfd-validation-item${err.blocking ? ' blocking' : ' warning'}`}>
          {err.blocking ? '✕' : '⚠'} {err.message}
        </div>
      ))}
    </div>
  )
}

