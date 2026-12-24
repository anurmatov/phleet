import { useState } from 'react'
import type { InstructionSummary } from '../types'
import type { CreateAgentState } from '../hooks/useCreateAgent'
import { PROVIDER_OPTIONS } from '../constants'
import { effortOptions, isLocalHarness, switchProvider } from '../localModel'
import { createFormLocalEdits } from '../agentCreate'
import ModelSelector from './ModelSelector'
import LocalModelFields from './LocalModelFields'
import FieldHint from './FieldHint'
import Modal from './Modal'
import InstructionPicker from './InstructionPicker'
import Icon from './Icon'

interface CreateAgentModalProps {
  /** The dialog's form and requests (hooks/useCreateAgent.ts). */
  create: CreateAgentState
  agentNames: string[]
  allInstructions: InstructionSummary[]
}

export default function CreateAgentModal({ create, agentNames, allInstructions }: CreateAgentModalProps) {
  const {
    form: createForm,
    state: createState,
    msg: createMsg,
    copyFrom, copyFromLoading, templateName,
    copy: onCopyFrom,
    change: onFormChange,
    submit: onSubmit,
    close: onClose,
  } = create
  const [shortNameTouched, setShortNameTouched] = useState(false)
  const provider = createForm.provider || 'claude'
  // The same local-model rules and fields as the config dialog, so an agent can be created (or
  // copied) as a local-model agent and not only switched to one afterwards.
  const localEdits = createFormLocalEdits(createForm)
  const hasLocalMode = isLocalHarness(provider)
  const isLocal = hasLocalMode && createForm.localMode

  return (
    <Modal label="New Agent" overlayClassName="config-modal-overlay" className="config-modal create-agent-modal" onClose={onClose}>
        <div className="config-modal-header">
          <span className="config-modal-title">New Agent</span>
          <button className="icon-btn config-modal-close" onClick={onClose} title="Close" aria-label="Close"><Icon name="close" /></button>
        </div>
        <div className="config-modal-body">
          {templateName && (
            <p className="create-agent-template-note">
              Based on <strong>{templateName}</strong> template — customize as needed.
            </p>
          )}
          <div className="config-row">
            <label className="config-label">Copy from existing agent</label>
            <FieldHint>Pre-fills all fields from an existing agent's config — tools, projects, MCP endpoints, networks, and Telegram config are all copied.</FieldHint>
            <select
              className="config-input"
              value={copyFrom}
              onChange={e => onCopyFrom(e.target.value)}
              disabled={copyFromLoading}
            >
              <option value="">— start from defaults —</option>
              {agentNames.map(n => (
                <option key={n} value={n}>{n}</option>
              ))}
            </select>
            {copyFromLoading && <span className="config-feedback" style={{ marginLeft: 8 }}>loading…</span>}
          </div>

          <div className="config-row">
            <label className="config-label">Name <span style={{ color: 'var(--danger)' }}>*</span></label>
            <FieldHint>Unique identifier used as the container name prefix and DB key. Lowercase, no spaces (e.g. <code>anew</code>).</FieldHint>
            <input
              className="config-input"
              value={createForm.name}
              onChange={e => {
                const val = e.target.value
                onFormChange(shortNameTouched ? { name: val } : { name: val, shortName: val })
              }}
              placeholder="e.g. anew"
            />
          </div>
          <div className="config-row">
            <label className="config-label">Short name</label>
            <FieldHint>Used for heartbeat routing and Telegram commands. Defaults to Name — only set this if you need a different routing key.</FieldHint>
            <input
              className="config-input"
              value={createForm.shortName}
              onChange={e => { setShortNameTouched(true); onFormChange({ shortName: e.target.value }) }}
              placeholder="auto-filled from name"
            />
          </div>
          <div className="config-row">
            <label className="config-label">Display Name</label>
            <input className="config-input" value={createForm.displayName} onChange={e => onFormChange({ displayName: e.target.value })} placeholder="e.g. anew (auto-fills from name)" />
          </div>
          <div className="config-row">
            <label className="config-label">Role <span style={{ color: 'var(--danger)' }}>*</span></label>
            <FieldHint>Maps to an instruction file in the roles directory (e.g. <code>developer</code> loads <code>roles/developer/system.md</code>).</FieldHint>
            <input className="config-input" value={createForm.role} onChange={e => onFormChange({ role: e.target.value })} placeholder="e.g. developer" />
          </div>
          <div className="config-row">
            <label className="config-label">Provider</label>
            <select
              className="config-input"
              value={provider}
              onChange={e => onFormChange({
                ...switchProvider(localEdits, e.target.value),
                ...(provider === 'codex' && e.target.value !== 'codex' ? { effort: '' } : {}),
              })}
            >
              {PROVIDER_OPTIONS.map(p => <option key={p.value} value={p.value}>{p.label}</option>)}
            </select>
          </div>
          {hasLocalMode && <LocalModelFields edits={localEdits} onEditsChange={onFormChange} />}
          {!isLocal && (
          <div className="config-row">
            <label className="config-label">
              Model{provider !== 'codex' && <span style={{ color: 'var(--danger)' }}> *</span>}
            </label>
            <ModelSelector
              provider={provider}
              value={createForm.model}
              onChange={model => onFormChange({ model })}
            />
          </div>
          )}
          {provider === 'codex' && (
            <div className="config-row">
              <label className="config-label" htmlFor="create-agent-effort">Reasoning effort</label>
              <FieldHint>Choose a tier supported by the model. Default uses the model's default effort.</FieldHint>
              <select id="create-agent-effort" className="config-input" value={createForm.effort}
                onChange={e => onFormChange({ effort: e.target.value })}>
                {effortOptions(provider, isLocal).map(o => <option key={o.value} value={o.value}>{o.label}</option>)}
              </select>
            </div>
          )}
          <div className="config-row">
            <label className="config-label">Memory (MB)</label>
            <input className="config-input config-input-short" type="number" value={createForm.memoryLimitMb} onChange={e => onFormChange({ memoryLimitMb: e.target.value })} />
          </div>
          {allInstructions.some(i => i.isActive && i.name !== 'base') && (
            <div className="config-row">
              <label className="config-label">Instructions</label>
              <FieldHint>Role instructions to attach at creation. <code>base</code> is auto-attached. Load order is editable after creation via the config panel.</FieldHint>
              <InstructionPicker
                allInstructions={allInstructions}
                selected={createForm.instructions}
                onChange={instructions => onFormChange({ instructions })}
              />
            </div>
          )}
          <p className="create-agent-hint">
            {templateName
              ? <>The container will be <strong>provisioned automatically</strong> after creation. Use <strong>Edit config</strong> on its row to adjust tools and MCP endpoints afterwards.</>
              : <>After creating, use <strong>Edit config</strong> on its row to set up tools, projects, MCP endpoints, and Telegram config. Then press <strong>Reprovision</strong> on the row to start the container.</>
            }
          </p>

          <div className="config-save-row">
            <button
              className="config-save-btn"
              disabled={createState === 'creating'}
              onClick={onSubmit}
            >
              {createState === 'creating' ? '…' : 'Create'}
            </button>
            {(createState === 'success' || createState === 'error') && (
              <span className={`config-feedback config-feedback-${createState}`}>{createMsg}</span>
            )}
            {createState === 'idle' && createMsg && (
              <span className="config-feedback config-feedback-error">{createMsg}</span>
            )}
          </div>
        </div>
    </Modal>
  )
}
