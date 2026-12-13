import { useState, useEffect, useRef, useCallback } from 'react'
import type { AnyStep, StepPath, StepType, ViewMode, ValidationError, WorkflowMeta } from './editorTypes.ts'
import type { WorkflowTypeInfo } from '../../types.ts'
import {
  cloneStepWithNewIds,
  deserializeStep,
  ensureIds,
  getStepAtPath,
  insertStepAtPath,
  removeStepAtPath,
  serializeStep,
  wrapStepInContainer,
} from './treeUtils.ts'
import { makeEmptyRoot, makeStep } from './stepDefaults.ts'
import { saveBlocker, UNAPPLIED_JSON_MESSAGE, validateTree } from './validation.ts'
import { apiGet, apiSend, errorMessage } from '../../utils'
import StepPalette from './StepPalette.tsx'
import WorkflowFlowCanvas from './WorkflowFlowCanvas.tsx'
import StepConfigPanel from './StepConfigPanel.tsx'
import JsonPreview from './JsonPreview.tsx'
import { ToolIcon } from './StepIcons.tsx'
import Icon from '../Icon.tsx'

const MAX_UNDO = 50

interface WorkflowDefinitionEditorProps {
  /** Definition name to edit, or null for new definition */
  defName: string | null
  onBack: () => void
  onSaved: () => void
  workflowTypes?: WorkflowTypeInfo[]
  namespaces?: string[]
}

export default function WorkflowDefinitionEditor({
  defName,
  onBack,
  onSaved,
  workflowTypes = [],
  namespaces = [],
}: WorkflowDefinitionEditorProps) {
  const isNew = defName === null
  const [root, setRoot] = useState<AnyStep>(() => ensureIds(makeEmptyRoot()))
  const [undoStack, setUndoStack] = useState<AnyStep[]>([])
  const [redoStack, setRedoStack] = useState<AnyStep[]>([])
  const [meta, setMeta] = useState<WorkflowMeta>({
    name: defName ?? '',
    namespace: namespaces[0] ?? 'fleet',
    taskQueue: namespaces[0] ?? 'fleet',
    description: '',
    version: 0,
    versions: [],
  })
  const [newName, setNewName] = useState('')
  const [selectedPath, setSelectedPath] = useState<StepPath>([])
  const [viewMode, setViewMode] = useState<ViewMode>('visual')
  const [paletteOpen, setPaletteOpen] = useState(true)
  const [inspectorOpen, setInspectorOpen] = useState(true)
  const [errors, setErrors] = useState<ValidationError[]>([])
  const [isDirty, setIsDirty] = useState(false)
  const [jsonDraftDirty, setJsonDraftDirty] = useState(false)
  const [loading, setLoading] = useState(!isNew)
  const [loadError, setLoadError] = useState<string | null>(null)
  const [saveState, setSaveState] = useState<'idle' | 'saving' | 'success' | 'error'>('idle')
  const [saveMsg, setSaveMsg] = useState('')
  const [historyOpen, setHistoryOpen] = useState(false)
  const [focusRequest, setFocusRequest] = useState<{ path: StepPath; token: number } | null>(null)
  const [workflowKey, setWorkflowKey] = useState<string>(defName ?? '__new__')
  const valTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null)

  const scheduleValidation = useCallback((tree: AnyStep) => {
    if (valTimerRef.current) clearTimeout(valTimerRef.current)
    valTimerRef.current = setTimeout(() => {
      setErrors(validateTree(tree))
    }, 220)
  }, [])

  useEffect(() => {
    return () => {
      if (valTimerRef.current) clearTimeout(valTimerRef.current)
    }
  }, [])

  useEffect(() => {
    if (isNew) return
    let cancelled = false
    apiGet<{
      name: string
      namespace: string
      taskQueue: string
      description?: string
      version: number
      definition: string
      versions?: Array<{ version: number; definition: string; reason?: string; createdAt?: string }>
    }>(`/api/workflow-definitions/${encodeURIComponent(defName!)}`)
      .then(data => {
        if (cancelled) return
        setMeta({
          name: data.name,
          namespace: data.namespace,
          taskQueue: data.taskQueue,
          description: data.description ?? '',
          version: data.version,
          versions: data.versions ?? [],
        })
        const parsed = deserializeStep(data.definition)
        setRoot(parsed)
        setUndoStack([])
        setRedoStack([])
        setErrors(validateTree(parsed))
        setWorkflowKey(`${data.name}@v${data.version}`)
        setLoading(false)
      })
      .catch(e => {
        if (cancelled) return
        setLoadError(errorMessage(e))
        setLoading(false)
      })
    return () => {
      cancelled = true
    }
  }, [defName, isNew])

  const commitTree = useCallback(
    (nextRoot: AnyStep) => {
      setRoot(prev => {
        setUndoStack(stack => [...stack.slice(-(MAX_UNDO - 1)), prev])
        setRedoStack([])
        return nextRoot
      })
      setIsDirty(true)
      scheduleValidation(nextRoot)
    },
    [scheduleValidation],
  )

  const handleUndo = useCallback(() => {
    setUndoStack(stack => {
      if (stack.length === 0) return stack
      const previous = stack[stack.length - 1]
      setRoot(curr => {
        setRedoStack(r => [...r.slice(-(MAX_UNDO - 1)), curr])
        return previous
      })
      setIsDirty(true)
      scheduleValidation(previous)
      return stack.slice(0, -1)
    })
  }, [scheduleValidation])

  const handleRedo = useCallback(() => {
    setRedoStack(stack => {
      if (stack.length === 0) return stack
      const next = stack[stack.length - 1]
      setRoot(curr => {
        setUndoStack(u => [...u.slice(-(MAX_UNDO - 1)), curr])
        return next
      })
      setIsDirty(true)
      scheduleValidation(next)
      return stack.slice(0, -1)
    })
  }, [scheduleValidation])

  const handleSelectPath = useCallback((path: StepPath) => {
    setSelectedPath(path)
    if (path.length > 0) setInspectorOpen(true)
  }, [])

  const handleAddRootStep = useCallback(
    (type: StepType) => {
      const newStep = ensureIds(makeStep(type))
      // If a container (sequence/loop/parallel) is selected, append inside it; else append to root
      const selected = selectedPath.length > 0 ? getStepAtPath(root, selectedPath) : null
      if (
        selected &&
        (selected.type === 'sequence' ||
          selected.type === 'loop' ||
          (selected.type === 'parallel' && !selected.forEach))
      ) {
        const idx = selected.steps?.length ?? 0
        commitTree(insertStepAtPath(root, selectedPath, idx, newStep))
        handleSelectPath([...selectedPath, idx])
        return
      }
      const idx = root.steps?.length ?? 0
      commitTree(insertStepAtPath(root, [], idx, newStep))
      handleSelectPath([idx])
    },
    [root, selectedPath, commitTree, handleSelectPath],
  )

  const handleDeleteSelected = useCallback(
    (path: StepPath) => {
      if (path.length === 0) return
      commitTree(removeStepAtPath(root, path))
      setSelectedPath(path.slice(0, -1))
    },
    [root, commitTree],
  )

  const handleDuplicateSelected = useCallback(
    (path: StepPath) => {
      if (path.length === 0) return
      const step = getStepAtPath(root, path)
      const last = path[path.length - 1]
      if (!step || typeof last !== 'number') return
      const parentPath = path.slice(0, -1)
      commitTree(insertStepAtPath(root, parentPath, last + 1, cloneStepWithNewIds(step)))
      handleSelectPath([...parentPath, last + 1])
    },
    [root, commitTree, handleSelectPath],
  )

  const handleWrapSelected = useCallback(
    (path: StepPath, container: 'loop' | 'branch' | 'parallel') => {
      const { root: next, containerPath } = wrapStepInContainer(root, path, container)
      commitTree(next)
      handleSelectPath(containerPath)
    },
    [root, commitTree, handleSelectPath],
  )

  const hasBlockingErrors = errors.some(e => e.blocking)

  const handleSave = useCallback(async () => {
    const errs = validateTree(root)
    setErrors(errs)
    const blocked = saveBlocker(jsonDraftDirty, errs)
    if (blocked === 'unapplied-json') {
      setSaveState('error')
      setSaveMsg(UNAPPLIED_JSON_MESSAGE)
      setTimeout(() => setSaveState('idle'), 4000)
      return
    }
    if (blocked) return

    const targetName = isNew ? newName.trim() : meta.name
    if (!targetName) return

    setSaveState('saving')
    const definition = serializeStep(root)
    try {
      if (isNew) {
        await apiSend('/api/workflow-definitions', 'POST', {
          name: targetName,
          namespace: meta.namespace,
          taskQueue: meta.taskQueue,
          description: meta.description || undefined,
          definition,
        })
      } else {
        await apiSend(`/api/workflow-definitions/${encodeURIComponent(targetName)}`, 'PUT', {
          definition,
          description: meta.description || undefined,
          reason: 'Updated via visual editor',
        })
      }
      setSaveState('success')
      setSaveMsg('Saved')
      setIsDirty(false)
      setTimeout(() => {
        setSaveState('idle')
        onSaved()
      }, 900)
    } catch (e: unknown) {
      setSaveState('error')
      setSaveMsg(errorMessage(e))
      setTimeout(() => setSaveState('idle'), 4000)
    }
  }, [root, jsonDraftDirty, isNew, newName, meta, onSaved])

  // Keyboard shortcuts: Cmd/Ctrl+Z undo, Cmd/Ctrl+Shift+Z redo, Cmd/Ctrl+S save, Delete removes selected step
  useEffect(() => {
    function onKeyDown(e: KeyboardEvent) {
      const tag = (e.target as HTMLElement | null)?.tagName
      const inInput = tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT'
      const mod = e.metaKey || e.ctrlKey

      if (mod && e.key.toLowerCase() === 's') {
        e.preventDefault()
        void handleSave()
        return
      }
      if (mod && e.key.toLowerCase() === 'z' && !inInput) {
        e.preventDefault()
        if (e.shiftKey) handleRedo()
        else handleUndo()
        return
      }
      if (!inInput && (e.key === 'Delete' || e.key === 'Backspace') && selectedPath.length > 0) {
        e.preventDefault()
        handleDeleteSelected(selectedPath)
      }
    }
    window.addEventListener('keydown', onKeyDown)
    return () => window.removeEventListener('keydown', onKeyDown)
  }, [handleSave, handleUndo, handleRedo, handleDeleteSelected, selectedPath])

  function handleBack() {
    if (isDirty && !window.confirm('You have unsaved changes. Leave editor?')) return
    onBack()
  }

  function handleErrorPillClick(err: ValidationError) {
    if (!err.path) return
    handleSelectPath(err.path)
    setFocusRequest(prev => ({ path: err.path!, token: (prev?.token ?? 0) + 1 }))
  }

  if (loading) return <div className="wfe-loading">Loading definition…</div>
  if (loadError) {
    return (
      <div className="wfe-load-error">
        <span className="wfe-load-error-icon">⚠</span>
        <span>Failed to load workflow definition: {loadError}</span>
        <button className="wfe-back-btn" onClick={onBack}>← Back</button>
      </div>
    )
  }

  return (
    <div className="wfe-editor">
      {/* Top bar */}
      <div className="wfe-topbar">
        <button className="wfe-back-btn" onClick={handleBack}>← Back</button>
        <div className="wfe-topbar-meta">
          {isNew ? (
            <input
              className="wfe-name-input"
              placeholder="WorkflowName"
              value={newName}
              onChange={e => {
                setNewName(e.target.value)
                setIsDirty(true)
              }}
            />
          ) : (
            <span className="wfe-def-name">{meta.name}</span>
          )}
          <select
            className="wfe-meta-select mono"
            value={meta.namespace}
            onChange={e => {
              const ns = e.target.value
              setMeta(m => ({ ...m, namespace: ns, taskQueue: ns }))
              setIsDirty(true)
            }}
          >
            {namespaces.length === 0
              ? <option value={meta.namespace}>{meta.namespace}</option>
              : namespaces.map(ns => <option key={ns} value={ns}>{ns}</option>)}
          </select>
          <select
            className="wfe-meta-select mono"
            value={meta.taskQueue}
            onChange={e => {
              setMeta(m => ({ ...m, taskQueue: e.target.value }))
              setIsDirty(true)
            }}
          >
            {namespaces.length === 0
              ? <option value={meta.taskQueue}>{meta.taskQueue}</option>
              : namespaces.map(ns => <option key={ns} value={ns}>{ns}</option>)}
          </select>
          {!isNew && <span className="wfe-meta-pill">v{meta.version}</span>}
          {isDirty && <span className="wfe-dirty-dot">● unsaved</span>}
        </div>

        <div className="wfe-topbar-actions">
          {/* Undo / Redo */}
          <div className="wfe-undo-group">
            <button
              type="button"
              className="wfe-icon-tool"
              disabled={undoStack.length === 0}
              onClick={handleUndo}
              title="Undo (⌘Z)"
              aria-label="Undo"
            >
              <ToolIcon name="undo" size={14} />
            </button>
            <button
              type="button"
              className="wfe-icon-tool"
              disabled={redoStack.length === 0}
              onClick={handleRedo}
              title="Redo (⌘⇧Z)"
              aria-label="Redo"
            >
              <ToolIcon name="redo" size={14} />
            </button>
          </div>

          {/* Pane toggles */}
          <div className="wfe-undo-group">
            <button
              type="button"
              className={`wfe-icon-tool${paletteOpen ? ' active' : ''}`}
              onClick={() => setPaletteOpen(o => !o)}
              title={paletteOpen ? 'Hide step palette' : 'Show step palette'}
              aria-label="Toggle step palette"
            >
              <ToolIcon name="panelLeft" size={14} />
            </button>
            <button
              type="button"
              className={`wfe-icon-tool${inspectorOpen ? ' active' : ''}`}
              onClick={() => setInspectorOpen(o => !o)}
              title={inspectorOpen ? 'Hide step inspector' : 'Show step inspector'}
              aria-label="Toggle step inspector"
            >
              <ToolIcon name="panelRight" size={14} />
            </button>
          </div>

          {/* View mode toggle */}
          <div className="wfe-view-toggle">
            {(['visual', 'split', 'json'] as ViewMode[]).map(m => (
              <button
                key={m}
                type="button"
                className={`wfe-view-btn${viewMode === m ? ' active' : ''}`}
                onClick={() => setViewMode(m)}
              >
                {m}
              </button>
            ))}
          </div>

          <button type="button" className="wfe-history-btn" onClick={() => setHistoryOpen(h => !h)}>History</button>
          <button
            type="button"
            className={`wfe-save-btn${saveState === 'success' ? ' success' : saveState === 'error' ? ' error' : ''}`}
            disabled={saveState === 'saving' || hasBlockingErrors || (isNew && !newName.trim())}
            onClick={() => void handleSave()}
          >
            {saveState === 'saving'
              ? '…'
              : saveState === 'success'
                ? saveMsg
                : saveState === 'error'
                  ? saveMsg
                  : isNew
                    ? 'Create'
                    : `Save v${meta.version + 1}`}
          </button>
        </div>
      </div>

      {/* Metadata row: description */}
      <div className="wfe-meta-row">
        <div className="wfe-meta-field wfe-meta-field-grow">
          <label className="wfe-meta-label">Description</label>
          <input
            className="config-input wfe-meta-input"
            placeholder="optional description"
            value={meta.description}
            onChange={e => {
              setMeta(m => ({ ...m, description: e.target.value }))
              setIsDirty(true)
            }}
          />
        </div>
      </div>

      {/* Clickable validation banner */}
      {errors.length > 0 && (
        <div className="wfe-validation-banner">
          {errors.map((err, i) => (
            <button
              key={i}
              type="button"
              className={`wfe-validation-item${err.blocking ? ' blocking' : ' warning'}`}
              onClick={() => handleErrorPillClick(err)}
              title="Click to jump to this step on canvas"
            >
              {err.blocking ? '✕' : '⚠'} [{err.pathStr}] {err.message}
            </button>
          ))}
        </div>
      )}

      {/* Main layout */}
      <div className="wfe-main">
        {/* Palette */}
        {paletteOpen && (
          <div className="wfe-palette-panel">
            <StepPalette onAddStep={handleAddRootStep} />
          </div>
        )}

        {/* Canvas + JSON area */}
        <div className="wfe-center">
          {(viewMode === 'visual' || viewMode === 'split') && (
            <div className="wfe-canvas-area wfe-canvas-flow">
              <WorkflowFlowCanvas
                root={root}
                selectedPath={selectedPath}
                errors={errors}
                onChange={commitTree}
                onSelect={handleSelectPath}
                focusRequest={focusRequest}
                workflowKey={workflowKey}
              />
            </div>
          )}
          {(viewMode === 'json' || viewMode === 'split') && (
            <div className="wfe-json-area">
              <JsonPreview root={root} onApply={commitTree} onDraftDirtyChange={setJsonDraftDirty} />
            </div>
          )}
        </div>

        {/* Step Inspector */}
        {inspectorOpen && (
          <div className="wfe-config-panel-wrap">
            <StepConfigPanel
              root={root}
              selectedPath={selectedPath}
              onChange={commitTree}
              onSelect={handleSelectPath}
              onDelete={handleDeleteSelected}
              onDuplicate={handleDuplicateSelected}
              onWrap={handleWrapSelected}
              workflowTypes={workflowTypes}
            />
          </div>
        )}
      </div>

      {/* History drawer */}
      {historyOpen && (
        <HistoryDrawer
          versions={meta.versions}
          currentVersion={meta.version}
          onClose={() => setHistoryOpen(false)}
          onLoad={defJson => {
            const parsed = deserializeStep(defJson)
            commitTree(parsed)
            setSelectedPath([])
            setWorkflowKey(k => `${k}:loaded:${Date.now()}`)
            setHistoryOpen(false)
          }}
        />
      )}
    </div>
  )
}

// ─── History drawer ───────────────────────────────────────────────────────────

interface HistoryDrawerProps {
  versions: Array<{ version: number; definition: string; reason?: string; createdAt?: string }>
  currentVersion: number
  onClose: () => void
  onLoad: (json: string) => void
}

function HistoryDrawer({ versions, currentVersion, onClose, onLoad }: HistoryDrawerProps) {
  const [viewing, setViewing] = useState<number | null>(null)

  return (
    <div className="wfe-history-drawer">
      <div className="wfe-history-header">
        <span>Version History</span>
        <button className="icon-btn wfe-history-close" onClick={onClose} title="Close" aria-label="Close"><Icon name="close" /></button>
      </div>
      {versions.length === 0 && <div className="wfe-history-empty">No previous versions.</div>}
      {versions.map(v => (
        <div key={v.version} className="wfe-history-item">
          <div className="wfe-history-item-header">
            <span className="wfe-history-ver">v{v.version}{v.version === currentVersion ? ' (current)' : ''}</span>
            <span className="wfe-history-date">{v.createdAt ? new Date(v.createdAt).toLocaleString() : ''}</span>
          </div>
          {v.reason && <div className="wfe-history-reason">{v.reason}</div>}
          <div className="wfe-history-actions">
            <button type="button" className="wfe-btn-sm" onClick={() => setViewing(viewing === v.version ? null : v.version)}>
              {viewing === v.version ? 'Hide' : 'View JSON'}
            </button>
            <button type="button" className="wfe-btn-sm" onClick={() => onLoad(v.definition)}>Load</button>
          </div>
          {viewing === v.version && (
            <pre className="wfe-history-json">{v.definition}</pre>
          )}
        </div>
      ))}
    </div>
  )
}
