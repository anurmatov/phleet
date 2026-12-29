import { useEffect, useState, type ReactNode } from 'react'
import type {
  AgentConfig, ConfigEdits, ConfigSaveState, InstructionSummary, OutputStyleSummary,
  ProjectContextSummary, PromptSizeLimits,
} from '../types'
import { CLAUDE_PERMISSION_MODES, CODEX_SANDBOX_MODES, PROVIDER_OPTIONS } from '../constants'
import { harnessExtraPlaceholder } from '../effectiveHarness'
import { crossChatDisabledReason, editedTools } from '../journalCrossChat'
import { effortChoices, effortOptions, isLocalHarness, switchProvider } from '../localModel'
import { isMcpHeaderFault } from '../mcpHeaders'
import { apiGet } from '../utils'
import { credentialProfilesOf, type CloudProvider, type SetupStatus } from '../setupWizard'
import ModelSelector from './ModelSelector'
import FieldHint from './FieldHint'
import Modal from './Modal'
import LocalModelFields from './LocalModelFields'
import type { useSkills } from '../hooks/useSkills'
import AgentSkillsPanel from './AgentSkillsPanel'
import InstructionPicker from './InstructionPicker'
import ProjectAssignmentTable from './ProjectAssignmentTable'
import EffectiveHarnessView from './EffectiveHarnessView'
import ToolsEditor from './ToolsEditor'
import { CONFIG_SECTIONS, DEFAULT_SECTION, sectionCustomizedCount, visibleFields, type SectionId } from './AgentConfigSections'
import Icon from './Icon'

interface AgentConfigModalProps {
  agentName: string
  configData: AgentConfig | null
  configEdits: ConfigEdits | null
  configSaveState: ConfigSaveState
  configSaveMsg: string
  configLoading: boolean
  configReprovisionConfirm: boolean
  allInstructions: InstructionSummary[]
  skillCatalog: ReturnType<typeof useSkills>
  outputStyles: OutputStyleSummary[]
  /** Which projects exist, with their canonical-context size — the rows of the project assignment table. */
  projectContexts: ProjectContextSummary[]
  /** The soft limits for the Size columns; null when they could not be read. */
  promptSizeLimits: PromptSizeLimits | null
  projectAccess: string[] | null
  projectAccessLoading: boolean
  onEditsChange: (patch: Partial<ConfigEdits>) => void
  onSave: (andReprovision: boolean) => void
  /** Saves what the last Save asked for, without the local model server check (#755). */
  onSaveAnyway?: () => void
  onReprovisionConfirmToggle: () => void
  onProjectAccessAdd: (project: string) => void
  onProjectAccessRemove: (project: string) => void
  onProjectAccessToggleWildcard: (enable: boolean) => void
  onClose: () => void
}

export function JournalToggle({ checked, disabled, onChange }: {
  checked: boolean; disabled: boolean; onChange: (checked: boolean) => void
}) {
  return <div className="config-field">
    <label className="config-field config-field-checkbox">
      <input type="checkbox" checked={checked} disabled={!checked && disabled} onChange={e => onChange(e.target.checked)} />
      <span className="config-label">Journal human Telegram messages</span>
    </label>
    <FieldHint>{disabled
      ? 'Comms journal not enabled — see docs/comms-deployment.md'
      : <>Records this agent&apos;s DMs and allowed groups in Comms. Needs <code>FLEET_COMMS_JOURNAL_KEY</code>.</>}</FieldHint>
  </div>
}

/** Chat (#530): whether a signed-in person can talk to this agent from the dashboard and the app. */
export function ChatToggle({ checked, onChange }: { checked: boolean; onChange: (checked: boolean) => void }) {
  return <div className="config-field">
    <label className="config-field config-field-checkbox">
      <input type="checkbox" checked={checked} onChange={e => onChange(e.target.checked)} />
      <span className="config-label">Chat</span>
    </label>
    <FieldHint>Lets you chat with this agent from the dashboard&apos;s Chat view and the phone app. On by default. Applies only where the chat service (Fleet.Comms) runs; takes effect on reprovision.</FieldHint>
  </div>
}

export function CrossChatToggle({ checked, reason, onChange }: {
  checked: boolean; reason: string | null; onChange: (checked: boolean) => void
}) {
  return <div className="config-field">
    <label className="config-field config-field-checkbox">
      <input type="checkbox" checked={checked} disabled={!checked && reason !== null} onChange={e => onChange(e.target.checked)} />
      <span className="config-label">Cross-chat attachments</span>
    </label>
    <FieldHint>{reason && <>{reason} </>}Lets this agent send the requester, in their private chat, a file from a group both are in. Needs journal capture and the send_attachment grant. Off takes effect immediately; on takes effect on reprovision.</FieldHint>
  </div>
}


/** One section's panel. Hidden ones stay mounted, so edits in them are never lost. */
function SectionPanel({ id, hidden, empty, children }: {
  id: SectionId; hidden: boolean; empty: boolean; children: ReactNode
}) {
  return <section className="config-section-panel" data-section={id} role="tabpanel" hidden={hidden}>
    {empty ? <div className="config-hint-text">No settings for this provider</div> : children}
  </section>
}

export default function AgentConfigModal({
  agentName,
  configData,
  configEdits,
  configSaveState,
  configSaveMsg,
  configLoading,
  configReprovisionConfirm,
  allInstructions,
  skillCatalog,
  outputStyles,
  projectContexts,
  promptSizeLimits,
  projectAccess,
  projectAccessLoading,
  onEditsChange,
  onSave,
  onSaveAnyway,
  onReprovisionConfirmToggle,
  onProjectAccessAdd,
  onProjectAccessRemove,
  onProjectAccessToggleWildcard,
  onClose,
}: AgentConfigModalProps) {
  const [section, setSection] = useState<SectionId>(DEFAULT_SECTION)
  const [newProject, setNewProject] = useState('')
  const [journalDisabled, setJournalDisabled] = useState(false)
  // Bumped after each successful save, so the effective settings follow the saved config.
  const [saveCount, setSaveCount] = useState(0)
  useEffect(() => {
    let active = true
    apiGet<{ status?: string }>('/api/comms/journal/status')
      .then(status => { if (active) setJournalDisabled(status.status === 'disabled') })
      .catch(() => { /* The server guard still applies when status cannot be loaded. */ })
    return () => { active = false }
  }, [])
  useEffect(() => { if (configSaveState === 'success') setSaveCount(n => n + 1) }, [configSaveState])
  // #817: the named logins on the Credentials page, for the credential profile choice.
  const [setupStatus, setSetupStatus] = useState<SetupStatus | null>(null)
  useEffect(() => {
    let active = true
    apiGet<SetupStatus>('/api/setup/status')
      .then(status => { if (active) setSetupStatus(status) })
      .catch(() => { /* The choice then lists only the stored value; the server still validates. */ })
    return () => { active = false }
  }, [])

  // A refused harnessExtra names the field, the line and the reason (#460); show it at the field too.
  const harnessExtraError = configSaveState === 'error' && configSaveMsg.includes('harnessExtra') ? configSaveMsg : null
  useEffect(() => { if (harnessExtraError) setSection('advanced') }, [harnessExtraError])
  // A refused header mapping (#593) names its fixed code; show it beside the endpoints too.
  const mcpHeaderError = configSaveState === 'error' && isMcpHeaderFault(configSaveMsg) ? configSaveMsg : null
  useEffect(() => { if (mcpHeaderError) setSection('tools') }, [mcpHeaderError])

  // The row behind the current selection, when there is one — the link and the description below
  // the select both describe the style the operator is actually about to assign.
  const selectedStyle = outputStyles.find(s => s.name === configEdits?.outputStyle) ?? null

  const provider = configEdits?.provider ?? configData?.provider ?? 'claude'
  const isClaude = provider === 'claude'
  const isCodex = provider === 'codex'
  const hasLocalMode = isLocalHarness(provider)
  const isLocal = hasLocalMode && (configEdits?.localMode ?? false)

  // One section shows at a time; the others stay mounted and hidden, so switching never touches the
  // shared configEdits and the save sends exactly what the unsectioned dialog sent (#460 Part 2).
  const panel = (id: SectionId) => {
    const s = CONFIG_SECTIONS.find(x => x.id === id)!
    return { id, hidden: section !== id, empty: visibleFields(s, provider).length === 0 }
  }

  return (
    <Modal label={`Config — ${agentName}`} overlayClassName="config-modal-overlay" className="config-modal config-modal-sectioned" onClose={onClose}>
        <div className="config-modal-header">
          <span className="config-modal-title">Config — {agentName}</span>
          <button className="icon-btn instructions-modal-close" onClick={onClose} title="Close" aria-label="Close"><Icon name="close" /></button>
        </div>
        {configLoading && <div className="config-modal-body"><div className="config-loading">Loading…</div></div>}
        {!configLoading && configData && configEdits && (
          <>
            <div className="config-modal-columns">
              <nav className="config-section-nav" role="tablist" aria-label="Config sections">
                {CONFIG_SECTIONS.map(s => {
                  const customized = sectionCustomizedCount(s, configEdits as unknown as Record<string, unknown>)
                  return (
                    <button key={s.id} type="button" role="tab" aria-selected={section === s.id}
                      className={`config-section-tab${section === s.id ? ' active' : ''}`} onClick={() => setSection(s.id)}>
                      {s.label}
                      {customized > 0 && <span className="config-section-count" title={`${customized} customized`}>{customized}</span>}
                    </button>
                  )
                })}
              </nav>
              <div className="config-modal-body config-section-panels">
                <SectionPanel {...panel('general')}>
                  <label className="config-field config-field-checkbox">
                    <input type="checkbox" checked={configEdits.isEnabled} onChange={e => onEditsChange({ isEnabled: e.target.checked })} />
                    <span className="config-label">Enabled</span>
                  </label>
                  <div className="config-field">
                    <label className="config-label">Short Name</label>
                    <FieldHint>Short alias shown in group chat references (e.g. <code>Acto</code>). Used as the display handle in Telegram group messages.</FieldHint>
                    <input className="config-input config-input-short" value={configEdits.shortName} onChange={e => onEditsChange({ shortName: e.target.value })} placeholder="e.g. my-agent" />
                  </div>
                  <ChatToggle checked={configEdits.chatEnabled} onChange={chatEnabled => onEditsChange({ chatEnabled })} />
                </SectionPanel>
                <SectionPanel {...panel('model')}>
                  <div className="config-field">
                    <label className="config-label">Provider</label>
                    <select
                      className="config-input"
                      value={provider}
                      onChange={e => onEditsChange(switchProvider({ ...configEdits, provider }, e.target.value))}
                    >
                      {PROVIDER_OPTIONS.map(p => <option key={p.value} value={p.value}>{p.label}</option>)}
                    </select>
                  </div>
                  {hasLocalMode && (
                    <LocalModelFields edits={{ ...configEdits, provider }} onEditsChange={onEditsChange} />
                  )}
                  {!isLocal && (
                    <div className="config-field">
                      <label className="config-label" htmlFor="credential-profile">Login</label>
                      <FieldHint>Which subscription login this agent uses: the provider's default, or a named login added under Credentials → AI Providers. A named login never falls back to the default. <strong>Needs a reprovision.</strong></FieldHint>
                      <select
                        id="credential-profile"
                        className="config-input"
                        value={configEdits.credentialProfile}
                        onChange={e => onEditsChange({ credentialProfile: e.target.value })}
                      >
                        <option value="">Default</option>
                        {credentialProfilesOf(setupStatus, provider as CloudProvider).map(p => (
                          <option key={p.profile} value={p.profile}>{p.profile}{p.connected ? '' : ' (not connected)'}</option>
                        ))}
                        {configEdits.credentialProfile !== ''
                          && !credentialProfilesOf(setupStatus, provider as CloudProvider).some(p => p.profile === configEdits.credentialProfile) && (
                          <option value={configEdits.credentialProfile}>{configEdits.credentialProfile} (not found)</option>
                        )}
                      </select>
                    </div>
                  )}
                  {!isLocal && (
                  <div className="config-field">
                    <label className="config-label">Model</label>
                    <FieldHint>The aliases are the listed choices: Claude resolves <code>opus</code>, <code>sonnet</code> and <code>haiku</code> itself; a Codex alias runs the model id shown in Effective settings. Any other id, such as a dated or <code>zai/</code> model, goes through <strong>custom…</strong>; a stored one opens there, unchanged. Codex <code>zai/</code> models need <code>ZAI_CODING_PLAN_API_KEY</code> in Env Refs; subscriber-only use.</FieldHint>
                    <ModelSelector
                      provider={provider}
                      value={configEdits.model}
                      onChange={model => onEditsChange({ model })}
                    />
                  </div>
                  )}
                  {hasLocalMode && (
                  <div className="config-field">
                    <label className="config-label">Effort <span className="config-provider-badge">Claude + Codex</span></label>
                    <FieldHint>Reasoning effort level. <code>low</code> = faster/cheaper; <code>max</code> = deepest reasoning on models that support it. Affects latency and cost. Codex also takes none/minimal; local Claude models use off/low/medium/xhigh.</FieldHint>
                    {(() => {
                      // #349: each harness and mode owns its vocabulary. A stored value invalid for the
                      // current mode still renders (with a marker) — nothing is auto-cleared, and
                      // Save surfaces the server fault.
                      const choices = effortChoices(provider, isLocal)
                      const current = configEdits.effort ?? ''
                      return (
                        <select className="config-input" value={current} onChange={e => onEditsChange({ effort: e.target.value })}>
                          {effortOptions(provider, isLocal).map(o => <option key={o.value} value={o.value}>{o.label}</option>)}
                          {!choices.includes(current) && <option value={current}>{current} (not valid in this mode)</option>}
                        </select>
                      )
                    })()}
                  </div>
                  )}
                  {isCodex && (
                  <div className="config-field">
                    <label className="config-label">Sandbox Mode <span className="config-provider-badge">Codex only</span></label>
                    <FieldHint>Controls file system access. <code>danger-full-access</code> = unrestricted; <code>workspace-write</code> = writes limited to workspace; <code>read-only</code> = no writes.</FieldHint>
                    <select className="config-input" value={configEdits.codexSandboxMode ?? ''} onChange={e => onEditsChange({ codexSandboxMode: e.target.value })}>
                      <option value="">default (danger-full-access)</option>
                      {CODEX_SANDBOX_MODES.map(m => <option key={m} value={m}>{m}</option>)}
                    </select>
                  </div>
                  )}
                  {isClaude && (
                  <div className="config-field">
                    <label className="config-label">Auto Memory <span className="config-provider-badge">Claude only</span></label>
                    <FieldHint>Enables Claude's built-in auto-memory feature. When off, suppresses Claude's internal memory. Fleet's own fleet-memory MCP is a separate system.</FieldHint>
                    <input type="checkbox" checked={configEdits.autoMemoryEnabled} onChange={e => onEditsChange({ autoMemoryEnabled: e.target.checked })} />
                  </div>
                  )}
                  {(isClaude || isCodex || provider === 'gemini') && <EffectiveHarnessView agentName={agentName} refreshKey={saveCount} />}
                </SectionPanel>
                <SectionPanel {...panel('instructions')}>
                  <div className="config-section-label">Instructions</div>
                  <div className="config-field">
                    <FieldHint>Role instructions composed into this agent's system prompt. Checked items are included; load order controls concatenation sequence. Size is the current version in UTF-8 bytes. <code>base</code> is auto-attached and excluded here.</FieldHint>
                    <InstructionPicker
                      allInstructions={allInstructions}
                      selected={configEdits.instructions}
                      sizeLimit={promptSizeLimits ? promptSizeLimits.instruction.limitBytes : undefined}
                      onChange={instructions => onEditsChange({ instructions })}
                    />
                  </div>
                  <div className="config-field">
                    <label className="config-label">
                      Output Style
                      {/* Opens in a new tab on purpose: reading what you are about to impose on every
                          message this agent sends should not cost the unsaved edits in this modal. */}
                      <a
                        className="setup-helper-link"
                        // Naming the style in the hash is what makes "read <name>" land on that style
                        // open rather than on a list with it collapsed.
                        href={selectedStyle
                          ? `#output-styles/${encodeURIComponent(selectedStyle.name)}`
                          : '#output-styles'}
                        target="_blank"
                        rel="noreferrer"
                        title="Open the Output Styles page to read or edit the style body"
                      >
                        {selectedStyle
                          ? `read "${selectedStyle.name}" ↗`
                          : 'browse styles ↗'}
                      </a>
                    </label>
                    <FieldHint>Chat tone and register. Claude resolves it as a style file; Codex and Gemini get the same text inlined into their prompt. <strong>Needs a reprovision, not a restart</strong> — the value lands in the generated <code>settings.json</code> at provision time.</FieldHint>
                    {selectedStyle?.description && (
                      <FieldHint>{selectedStyle.description}</FieldHint>
                    )}
                    <select
                      value={configEdits.outputStyle}
                      onChange={e => onEditsChange({ outputStyle: e.target.value })}
                      className="config-input"
                    >
                      <option value="">none</option>
                      {outputStyles.map(s => (
                        <option key={s.name} value={s.name}>{s.name}</option>
                      ))}
                      {configEdits.outputStyle !== '' && !outputStyles.some(s => s.name === configEdits.outputStyle) && (
                        <option value={configEdits.outputStyle}>{configEdits.outputStyle} (not found)</option>
                      )}
                    </select>
                  </div>
                </SectionPanel>
                <SectionPanel {...panel('projects')}>
                  <div className="config-field">
                    <label className="config-label">Projects</label>
                    <FieldHint>Saving updates access to project memory and connected GitHub repositories. Size is the current context in UTF-8 bytes. <strong>Reprovision to update instructions.</strong></FieldHint>
                    <ProjectAssignmentTable
                      contexts={projectContexts}
                      value={configEdits}
                      sizeLimit={promptSizeLimits ? promptSizeLimits.projectContext.limitBytes : undefined}
                      onChange={({ projects }) => onEditsChange({ projects })}
                    />
                  </div>
                  <div className="config-section-label">Memory Project Access</div>
                  <div className="config-field">
                    <FieldHint>These grants apply only to memory. A wildcard (*) grants access to all project memory. GitHub access requires project membership.</FieldHint>
                    {projectAccessLoading && <div className="config-loading">Loading…</div>}
                    {!projectAccessLoading && projectAccess !== null && (
                      <>
                        {projectAccess.length === 0 && (
                          <div className="config-hint-text">No project access configured.</div>
                        )}
                        {projectAccess.map(p => (
                          <div key={p} className="config-related-row">
                            <span className="config-project-chip">{p === '*' ? '* (wildcard — all projects)' : p}</span>
                            <button className="config-remove-btn" onClick={() => p === '*' ? onProjectAccessToggleWildcard(false) : onProjectAccessRemove(p)}>✕</button>
                          </div>
                        ))}
                        <div className="config-related-row">
                          <input
                            className="config-input config-input-sm"
                            value={newProject}
                            onChange={e => setNewProject(e.target.value)}
                            onKeyDown={e => { if (e.key === 'Enter' && newProject.trim()) { onProjectAccessAdd(newProject.trim()); setNewProject('') } }}
                            placeholder="project name"
                          />
                          <button
                            className="config-add-btn"
                            onClick={() => { if (newProject.trim()) { onProjectAccessAdd(newProject.trim()); setNewProject('') } }}
                          >+ add</button>
                          {!projectAccess.includes('*') && (
                            <button className="config-add-btn" onClick={() => onProjectAccessToggleWildcard(true)}>set wildcard (*)</button>
                          )}
                        </div>
                      </>
                    )}
                  </div>
                </SectionPanel>
                <SectionPanel {...panel('skills')}>
                  {section === 'skills' && <AgentSkillsPanel key={agentName} agent={agentName} catalog={skillCatalog} />}
                </SectionPanel>
                <SectionPanel {...panel('tools')}>
                  <ToolsEditor
                    agentName={agentName}
                    active={section === 'tools'}
                    refreshKey={saveCount}
                    configEdits={configEdits}
                    savedEndpointNames={configData.mcpEndpoints.map(e => e.mcpName)}
                    headersSupported={isClaude || isCodex}
                    mcpHeaderError={mcpHeaderError}
                    onEditsChange={onEditsChange}
                  />
                </SectionPanel>
                <SectionPanel {...panel('telegram')}>
                  <div className="config-section-label">Telegram Users</div>
                  <div className="config-field">
                    <FieldHint>Numeric Telegram user IDs allowed to send tasks to this agent (e.g. <code>123456789</code>). Find your ID via <code>@userinfobot</code>. Comma-separated.</FieldHint>
                    <input className="config-input" value={configEdits.telegramUsers} onChange={e => onEditsChange({ telegramUsers: e.target.value })} placeholder="comma-separated user IDs" />
                  </div>
                  <div className="config-section-label">Telegram Groups</div>
                  <div className="config-field">
                    <FieldHint>Numeric Telegram group IDs where this agent listens (typically negative, e.g. <code>-1001234567890</code>). Comma-separated.</FieldHint>
                    <input className="config-input" value={configEdits.telegramGroups} onChange={e => onEditsChange({ telegramGroups: e.target.value })} placeholder="comma-separated group IDs" />
                  </div>
                  <div className="config-field">
                    <label className="config-label">Group Listen Mode</label>
                    <FieldHint><code>all</code> = respond to every message; <code>mention</code> = respond only when mentioned; <code>off</code> = ignore group messages entirely.</FieldHint>
                    <input className="config-input config-input-short" value={configEdits.groupListenMode} onChange={e => onEditsChange({ groupListenMode: e.target.value })} placeholder="mention" />
                  </div>
                  <div className="config-field">
                    <label className="config-label">Group Debounce (s)</label>
                    <FieldHint>Seconds to wait after the last message before responding in a group. Prevents reacting to mid-sentence message splits.</FieldHint>
                    <input className="config-input config-input-short" type="number" min={0} value={configEdits.groupDebounceSeconds} onChange={e => onEditsChange({ groupDebounceSeconds: e.target.value })} />
                  </div>
                  <div className="config-field">
                    <label className="config-label">Proactive Interval (min)</label>
                    <FieldHint>How often (in minutes) the agent self-initiates a check-in task. <code>0</code> = disabled.</FieldHint>
                    <input className="config-input config-input-short" type="number" min={0} value={configEdits.proactiveIntervalMinutes} onChange={e => onEditsChange({ proactiveIntervalMinutes: e.target.value })} />
                  </div>
                  <div className="config-field">
                    <label className="config-field config-field-checkbox">
                      <input type="checkbox" checked={configEdits.showStats} onChange={e => onEditsChange({ showStats: e.target.checked })} />
                      <span className="config-label">Show Stats</span>
                    </label>
                    <FieldHint>Append token/time stats to each Telegram response.</FieldHint>
                  </div>
                  <div className="config-field">
                    <label className="config-field config-field-checkbox">
                      <input type="checkbox" checked={configEdits.prefixMessages} onChange={e => onEditsChange({ prefixMessages: e.target.checked })} />
                      <span className="config-label">Prefix Messages</span>
                    </label>
                    <FieldHint>Prepend the agent's short name to each Telegram message (e.g. <code>[Agent]:</code>).</FieldHint>
                  </div>
                  <div className="config-field">
                    <label className="config-label">Formatting Mode</label>
                    <FieldHint>PlainText: no formatting. LegacyHtml: Markdown-like syntax → Telegram HTML. Rich: sendRichMessage with LegacyHtml → PlainText fallback.</FieldHint>
                    <select
                      value={configEdits.formattingMode}
                      onChange={e => onEditsChange({ formattingMode: parseInt(e.target.value, 10) })}
                      className="config-input"
                    >
                      <option value={0}>PlainText</option>
                      <option value={1}>LegacyHtml</option>
                      <option value={2}>Rich</option>
                    </select>
                  </div>
                  <div className="config-field">
                    <label className="config-field config-field-checkbox">
                      <input type="checkbox" checked={configEdits.suppressToolMessages} onChange={e => onEditsChange({ suppressToolMessages: e.target.checked })} />
                      <span className="config-label">Suppress Tool Messages</span>
                    </label>
                    <FieldHint>Hide intermediate tool-use progress messages from Telegram — only post the final response. Use for agents serving non-technical users.</FieldHint>
                  </div>
                  <div className="config-field">
                    <label className="config-field config-field-checkbox">
                      <input type="checkbox" checked={configEdits.telegramSendOnly} onChange={e => onEditsChange({ telegramSendOnly: e.target.checked })} />
                      <span className="config-label">Telegram Send-Only (no polling)</span>
                    </label>
                    <FieldHint>If checked, the agent sends Telegram messages but does not poll for incoming messages. Useful for notification-only agents.</FieldHint>
                  </div>
                  <JournalToggle checked={configEdits.journalEnabled} disabled={journalDisabled}
                    onChange={journalEnabled => onEditsChange({ journalEnabled })} />
                  <CrossChatToggle checked={configEdits.journalCrossChatEnabled}
                    reason={crossChatDisabledReason(configEdits.journalEnabled,
                      editedTools(configEdits.tools, configData?.tools ?? []))}
                    onChange={journalCrossChatEnabled => onEditsChange({ journalCrossChatEnabled })} />
                  <div className="config-section-label">Chat Requests</div>
                  <div className="config-field">
                    <label className="config-field config-field-checkbox">
                      <input type="checkbox" checked={configEdits.canReceiveChatRequests} onChange={e => onEditsChange({ canReceiveChatRequests: e.target.checked })} />
                      <span className="config-label">Accept Chat Requests</span>
                    </label>
                    <FieldHint>When enabled, messages from users not on the allowlist are forwarded to the CTO agent for access-request review instead of being silently dropped.</FieldHint>
                  </div>
                  <div className="config-field">
                    <label className="config-label">Request Received Message</label>
                    <FieldHint>Reply sent to a user after their access request is forwarded. Leave blank to send no reply. Max 500 characters.</FieldHint>
                    <textarea
                      className="config-textarea"
                      value={configEdits.requestReceivedMessage}
                      onChange={e => onEditsChange({ requestReceivedMessage: e.target.value })}
                      placeholder="e.g. Your request has been forwarded for review."
                      rows={3}
                      maxLength={500}
                    />
                  </div>
                </SectionPanel>
                <SectionPanel {...panel('advanced')}>
                  <div className="config-field">
                    <label className="config-label">Image</label>
                    <FieldHint>Docker image for the agent container. Leave blank to use the provisioning default (<code>fleet:agent</code>).</FieldHint>
                    <input className="config-input" value={configEdits.image} onChange={e => onEditsChange({ image: e.target.value })} placeholder="e.g. fleet:agent (leave blank for default)" />
                  </div>
                  <div className="config-field">
                    <label className="config-label">Memory (MB)</label>
                    <input className="config-input config-input-short" type="number" min={128} value={configEdits.memoryLimitMb} onChange={e => onEditsChange({ memoryLimitMb: e.target.value })} />
                  </div>
                  <div className="config-field">
                    <label className="config-label">Work Dir</label>
                    <FieldHint>Working directory inside the container. Defaults to <code>/workspace</code>.</FieldHint>
                    <input className="config-input" value={configEdits.workDir} onChange={e => onEditsChange({ workDir: e.target.value })} placeholder="/workspace" />
                  </div>
                  {isClaude && (
                  <div className="config-field">
                    <label className="config-label">Permission Mode <span className="config-provider-badge">Claude only</span></label>
                    <FieldHint>Controls which file operations Claude can perform without prompting. <code>acceptEdits</code> = auto-accept file edits; <code>bypassPermissions</code> = all operations auto-approved; <code>default</code> = ask for each.</FieldHint>
                    <select className="config-input" value={configEdits.permissionMode} onChange={e => onEditsChange({ permissionMode: e.target.value })}>
                      {CLAUDE_PERMISSION_MODES.map(m => <option key={m} value={m}>{m}</option>)}
                    </select>
                  </div>
                  )}
                  {isClaude && (
                  <div className="config-field">
                    <label className="config-label">Max Turns <span className="config-provider-badge">Claude only</span></label>
                    <FieldHint>Maximum conversation turns before Claude stops. Prevents runaway tasks.</FieldHint>
                    <input className="config-input config-input-short" type="number" min={1} value={configEdits.maxTurns} onChange={e => onEditsChange({ maxTurns: e.target.value })} />
                  </div>
                  )}
                  <div className="config-field">
                    <label className="config-label">Warmup Timeout (s)</label>
                    <FieldHint>Seconds the startup warmup ping may run before giving up (10–600). Default <code>60</code>; slow local-model cold starts may need <code>180</code>. Takes effect on the next reprovision.</FieldHint>
                    <input className="config-input config-input-short" type="number" min={10} max={600} step={1} value={configEdits.warmupTimeoutSeconds} onChange={e => onEditsChange({ warmupTimeoutSeconds: e.target.value })} />
                  </div>
                  {isClaude && (
                  <div className="config-field">
                    <label className="config-label">JSON Schema <span className="config-provider-badge">Claude only</span></label>
                    <FieldHint>JSON schema passed via <code>--json-schema</code> flag. Forces Claude to return structured output matching the schema. Leave blank to disable.</FieldHint>
                    <textarea className="config-textarea" value={configEdits.jsonSchema} onChange={e => onEditsChange({ jsonSchema: e.target.value })} placeholder='JSON schema for --json-schema flag (leave blank to disable)' rows={3} />
                  </div>
                  )}
                  {isClaude && (
                  <div className="config-field">
                    <label className="config-label">Agents JSON <span className="config-provider-badge">Claude only</span></label>
                    <FieldHint>JSON config passed via <code>--agents</code> flag to enable Claude's built-in subagent capabilities. Leave blank to disable.</FieldHint>
                    <textarea className="config-textarea" value={configEdits.agentsJson} onChange={e => onEditsChange({ agentsJson: e.target.value })} placeholder='JSON for --agents flag (leave blank to disable)' rows={3} />
                  </div>
                  )}
                  <div className="config-section-label">Networks</div>
                  <div className="config-field">
                    <FieldHint>Docker networks the container joins. Agents must share a network to reach each other and internal services (e.g. <code>fleet-net</code>).</FieldHint>
                    <input className="config-input" value={configEdits.networks} onChange={e => onEditsChange({ networks: e.target.value })} placeholder="comma-separated network names" />
                  </div>
                  <div className="config-section-label">Env Refs</div>
                  <div className="config-field">
                    <FieldHint>Enter <code>.env</code> key names only. Manage GitHub access through Projects.</FieldHint>
                    <input className="config-input" value={configEdits.envRefs} onChange={e => onEditsChange({ envRefs: e.target.value })} placeholder="comma-separated env key names" />
                  </div>
                  <div className="config-field">
                    <label className="config-field config-field-checkbox">
                      <input type="checkbox" checked={configEdits.mountDockerSock} onChange={e => onEditsChange({ mountDockerSock: e.target.checked })} />
                      <span className="config-label">Mount Docker socket</span>
                    </label>
                    <FieldHint>Grants the agent access to the host Docker daemon — required for agents that manage containers. Leave off unless the agent needs Docker access (grants host-root).</FieldHint>
                  </div>
                  <div className="config-field">
                    <label className="config-field config-field-checkbox">
                      <input type="checkbox" checked={configEdits.manageAllSchedules ?? false} onChange={e => onEditsChange({ manageAllSchedules: e.target.checked })} />
                      <span className="config-label">Manage all Temporal schedules</span>
                    </label>
                    <FieldHint>Lifts the owner and self-target restrictions on Temporal schedules. Existing tool permissions still apply. Changes take effect on the next schedule call after saving; no reprovision required.</FieldHint>
                  </div>
                  <div className="config-field">
                    <label className="config-field config-field-checkbox">
                      <input type="checkbox" checked={configEdits.allowWorkflowWrite ?? false} onChange={e => onEditsChange({ allowWorkflowWrite: e.target.checked })} />
                      <span className="config-label">Allow GitHub workflow changes (opt-in)</span>
                    </label>
                    <FieldHint>Lets this agent push changes to <code>.github/workflows/</code> when the GitHub App grants Workflows. Off by default: a pushed workflow change can run before review. Only the operator can turn it on; applies on save, no reprovision required.</FieldHint>
                  </div>
                  <div className="config-field">
                    <label className="config-field config-field-checkbox">
                      <input type="checkbox" checked={configEdits.allowCrossChatSearch ?? false} onChange={e => onEditsChange({ allowCrossChatSearch: e.target.checked })} />
                      <span className="config-label">Allow search across all chats (opt-in)</span>
                    </label>
                    <FieldHint>Lets this agent search and read every first-party chat and room, other agents’ and other people’s included. Needs the <code>search_chat_messages</code> and <code>get_chat_message</code> tools. Off by default: the agent reads only its own chats. Only the operator can turn it on; applies on save, no reprovision required.</FieldHint>
                  </div>
                  <div className="config-field">
                    <label className="config-field config-field-checkbox">
                      <input type="checkbox" checked={configEdits.allowCrossChatDelete ?? false} onChange={e => onEditsChange({ allowCrossChatDelete: e.target.checked })} />
                      <span className="config-label">Allow deleting messages in all chats (opt-in)</span>
                    </label>
                    <FieldHint>Lets this agent delete any message in any first-party chat or room, for good. Needs the <code>delete_chat_message</code> tool, which does nothing while this is off. Only the operator can turn it on; applies on save, no reprovision required.</FieldHint>
                  </div>
                  {(isClaude || isCodex || provider === 'gemini') && (
                  <div className="config-field">
                    <label className="config-label">Extra harness settings</label>
                    <FieldHint>Extra provider parameters passed straight through (one per line). Codex: <code>key = value</code>. Claude / Gemini: <code>--flag [value]</code>, <code>NAME=value</code> (Claude also supports <code>!--flag</code> to remove a default flag). <strong>Takes effect on reprovision.</strong></FieldHint>
                    <textarea className="config-textarea config-textarea-mono" value={configEdits.harnessExtra} onChange={e => onEditsChange({ harnessExtra: e.target.value })} placeholder={harnessExtraPlaceholder(provider)} rows={4} spellCheck={false} />
                    {harnessExtraError && <div className="config-feedback config-feedback-error">{harnessExtraError}</div>}
                  </div>
                  )}
                </SectionPanel>
              </div>
            </div>
            <div className="config-modal-footer">
                <div className="config-actions">
                  <button className="config-save-btn" disabled={configSaveState === 'saving'} onClick={() => onSave(false)}>
                    {configSaveState === 'saving' ? '…' : 'Save'}
                  </button>
                  <button
                    className={`config-save-reprovision-btn${configReprovisionConfirm ? ' confirming' : ''}`}
                    disabled={configSaveState === 'saving'}
                    onClick={() => { if (configReprovisionConfirm) { onSave(true) } else { onReprovisionConfirmToggle() } }}
                  >
                    {configReprovisionConfirm ? 'confirm reprovision?' : 'Save & Reprovision'}
                  </button>
                  {(configSaveState === 'success' || configSaveState === 'error') && (
                    <span className={`config-feedback config-feedback-${configSaveState}`}>{configSaveMsg}</span>
                  )}
                  {configSaveState === 'unverified' && (
                    <>
                      <span className="config-feedback config-feedback-error" role="alert">Not saved: {configSaveMsg}</span>
                      {onSaveAnyway && (
                        <button className="config-save-btn" title="The server may be asleep or set up later" onClick={onSaveAnyway}>
                          Save anyway
                        </button>
                      )}
                    </>
                  )}
                </div>
            </div>
          </>
        )}
        {!configLoading && configSaveState === 'error' && !configData && (
          <div className="config-modal-body"><div className="config-feedback config-feedback-error">{configSaveMsg}</div></div>
        )}
    </Modal>
  )
}
