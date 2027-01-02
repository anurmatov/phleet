import { useEffect, useRef, useState } from 'react'
import { PROVIDER_DEFAULT_MODEL, PROVIDER_MODELS } from '../constants'
import { CODEX_LOCAL_SERVERS, localModelSuggestions, v1PathHint } from '../localModel'
import {
  CLOUD_PROVIDERS,
  buildFirstAgentRequest,
  catalogProjectNames,
  defaultWizardProvider,
  firstAgentProjects,
  isCtoTemplate,
  launchFirstAgent,
  pollFirstAgent,
  providerAuthOf,
  validateProviderSelection,
  type CtoTemplateShape,
  type LocalHarness,
  type ProjectNames,
  type SetupStatus,
  type WizardProviderChoice,
  type WizardProviderSelection,
} from '../setupWizard'
import type { AgentState, CodexLocalServer } from '../types'
import { apiFetch, apiGet, errorMessage } from '../utils'
import BrandMark from './BrandMark'
import Icon from './Icon'
import ProviderRelogin from './ProviderRelogin'
import { ConnectTelegramModal } from './SetupBanner'
import { ConnectGitHubModal } from './GitHubIntegration'

interface SetupWizardProps {
  status: SetupStatus | null
  agents: Record<string, AgentState>
  onRefreshStatus: () => void
  onRefreshAgents: () => Promise<unknown>
  onSkip: () => void
  onComplete: (agentName: string, openChat: boolean) => void
}

type Step = 1 | 2 | 3
type BootStage = 'idle' | 'creating' | 'starting' | 'ready' | 'error'

/** The active and archived project names (#791), or null when they cannot be read: the template default then stands. */
const readProjectNames = () => apiGet<unknown>('/api/projects').then(catalogProjectNames, () => null)

export default function SetupWizard({
  status,
  agents,
  onRefreshStatus,
  onRefreshAgents,
  onSkip,
  onComplete,
}: SetupWizardProps) {
  const [step, setStep] = useState<Step>(1)
  const [userPickedProvider, setUserPickedProvider] = useState(false)
  const [selection, setSelection] = useState<WizardProviderSelection>(() => ({
    choice: defaultWizardProvider(status),
    localHarness: 'claude',
    localServer: 'ollama',
    localBaseUrl: '',
    localModelTag: '',
    contextWindow: '',
  }))
  const [copiedCmd, setCopiedCmd] = useState<string | null>(null)
  const [telegramOpen, setTelegramOpen] = useState(false)
  const [githubOpen, setGithubOpen] = useState(false)

  // Step 3 form & launch state
  const [template, setTemplate] = useState<CtoTemplateShape | null>(null)
  const [templateError, setTemplateError] = useState('')
  const [templateAttempt, setTemplateAttempt] = useState(0)
  const [agentName, setAgentName] = useState('cto')
  const [displayName, setDisplayName] = useState('CTO')
  const [model, setModel] = useState(() => PROVIDER_DEFAULT_MODEL['claude'])
  const [bootStage, setBootStage] = useState<BootStage>('idle')
  const [bootError, setBootError] = useState('')
  const [savedWithBootError, setSavedWithBootError] = useState(false)
  const [launchedAgent, setLaunchedAgent] = useState<string | null>(null)
  const [projectNames, setProjectNames] = useState<ProjectNames | null>(null)
  // The one read of this Step 3 visit: the summary shows its answer and Launch awaits it, so both agree.
  const projectsRead = useRef<Promise<ProjectNames | null> | null>(null)
  const copyTimer = useRef<ReturnType<typeof setTimeout> | null>(null)

  // Preload the co-cto template so Step 3 wires up the right tools, MCPs, and instructions.
  useEffect(() => {
    let current = true
    apiGet<CtoTemplateShape>('/api/agent-templates/cto')
      .then(answer => {
        if (!current) return
        if (isCtoTemplate(answer)) setTemplate(answer)
        else setTemplateError('The Co-CTO template is incomplete.')
      })
      .catch(() => { if (current) setTemplateError('Could not load the Co-CTO template.') })
    return () => { current = false }
  }, [templateAttempt])

  // The Co-CTO is assigned the projects imported in Step 2 (#791): read them each time Step 3 opens.
  useEffect(() => {
    if (step !== 3) return
    let current = true
    const read = readProjectNames()
    projectsRead.current = read
    void read.then(names => { if (current) setProjectNames(names) })
    // Leaving Step 3 (Back to import more) forgets them; coming back reads them again.
    return () => { current = false; projectsRead.current = null; setProjectNames(null) }
  }, [step])

  // Poll for newly stored credentials while the user is on Step 1.
  useEffect(() => {
    if (step !== 1) return
    onRefreshStatus()
    const id = setInterval(onRefreshStatus, 2500)
    return () => clearInterval(id)
  }, [step, onRefreshStatus])

  // Auto-select the first newly connected cloud provider unless the user picked one manually.
  useEffect(() => {
    if (userPickedProvider || !status) return
    const preferred = defaultWizardProvider(status)
    setSelection(prev => (prev.choice === preferred ? prev : { ...prev, choice: preferred }))
    if (preferred !== 'local') {
      setModel(PROVIDER_DEFAULT_MODEL[preferred] ?? 'sonnet')
    }
  }, [status, userPickedProvider])

  // Heartbeat changes that are not ready must not restart an in-flight poll.
  const agentStatus = launchedAgent ? agents[launchedAgent]?.effectiveStatus : undefined
  const agentReady = agentStatus === 'idle' || agentStatus === 'busy'
  useEffect(() => {
    if (!launchedAgent || bootStage !== 'starting') return
    if (agentReady) {
      setBootStage('ready')
      return
    }
    return pollFirstAgent(onRefreshAgents)
  }, [launchedAgent, bootStage, agentReady, onRefreshAgents])

  useEffect(() => () => {
    if (copyTimer.current) clearTimeout(copyTimer.current)
  }, [])

  function selectProvider(choice: WizardProviderChoice) {
    setUserPickedProvider(true)
    setSelection(prev => ({ ...prev, choice }))
    if (choice !== 'local') {
      setModel(PROVIDER_DEFAULT_MODEL[choice] ?? 'sonnet')
    }
  }

  function copyCommand(cmd: string) {
    void navigator.clipboard?.writeText(cmd).catch(() => {})
    setCopiedCmd(cmd)
    if (copyTimer.current) clearTimeout(copyTimer.current)
    copyTimer.current = setTimeout(() => setCopiedCmd(null), 1800)
  }

  const providerValidation = validateProviderSelection(selection, status)
  const telegramOk = status?.telegram.configured === true
  // #804: tokens saved, but fleet-telegram is not running (its profile is off).
  const telegramStopped = telegramOk && status?.telegram.serviceRunning === false
  const githubOk = status?.gitHub.configured === true
  const chatAvailable = status?.chatAvailable === true
  const canProceedFromIntegrations = chatAvailable || telegramOk

  const activeProvider = selection.choice === 'local' ? selection.localHarness : selection.choice
  const cloudModels = selection.choice !== 'local' ? (PROVIDER_MODELS[selection.choice] ?? []) : []
  const localUrlHint = v1PathHint(selection.localBaseUrl)
  const suggestions = localModelSuggestions(selection.localHarness)

  async function handleLaunch() {
    // Busy (the form and Launch gone) before waiting for the projects, so one click creates one agent.
    setBootStage('creating')
    setBootError('')
    const names = await (projectsRead.current ?? readProjectNames())
    const built = buildFirstAgentRequest({
      name: agentName,
      displayName,
      model,
      providerSelection: selection,
      template,
      setupStatus: status,
      activeProjects: names?.active,
      archivedProjects: names?.archived,
    })
    if (!built.ok) {
      setBootStage('error')
      setBootError(built.error)
      return
    }
    setLaunchedAgent(built.agentName)

    try {
      const answer = await launchFirstAgent(apiFetch, built)
      if (answer.bootError !== null) {
        setLaunchedAgent(answer.agentName)
        setSavedWithBootError(true)
        setBootStage('error')
        setBootError(answer.bootError)
        void onRefreshAgents()
        return
      }
      setBootStage('starting')
    } catch (e) {
      setBootStage('error')
      setBootError(errorMessage(e))
    }
  }

  return (
    <div className="signin-shell wizard-shell">
      <div className="wizard-card">
        <div className="wizard-header">
          <div className="wizard-brand">
            <BrandMark />
            <span className="wizard-brand-name">phleet</span>
          </div>
          <button type="button" className="wizard-skip-link" onClick={onSkip}>
            Skip to dashboard →
          </button>
        </div>

        <ol className="wizard-stepper" aria-label="Setup steps">
          <li className={`wizard-step${step === 1 ? ' active' : step > 1 ? ' done' : ''}`}>
            <span className="wizard-step-num">{step > 1 ? '✓' : '1'}</span>
            <span>AI Provider</span>
          </li>
          <li className={`wizard-step${step === 2 ? ' active' : step > 2 ? ' done' : ''}`}>
            <span className="wizard-step-num">{step > 2 ? '✓' : '2'}</span>
            <span>Integrations</span>
          </li>
          <li className={`wizard-step${step === 3 ? ' active' : ''}`}>
            <span className="wizard-step-num">3</span>
            <span>First Agent</span>
          </li>
        </ol>

        {step === 1 && (
          <div className="wizard-body">
            <h1 className="wizard-title">Connect an AI provider</h1>
            <p className="wizard-subtitle">
              Sign in here in the browser, or run the sign-in command on the Fleet host. If you
              initialized a custom state directory, pass the same <code>--dir</code> to <code>phleet auth</code>.
              You can also connect a local model server instead.
            </p>

            <div className="wizard-provider-list">
              {CLOUD_PROVIDERS.map(provider => {
                const auth = providerAuthOf(status, provider.id)
                const selected = selection.choice === provider.id
                const ready = auth.connected && !auth.expired
                return (
                  <div
                    key={provider.id}
                    className={`wizard-option${selected ? ' selected' : ''}`}
                    onClick={() => selectProvider(provider.id)}
                  >
                    {/* The button is the heading alone: keys pressed in the controls below are theirs. */}
                    <div
                      className="wizard-option-top"
                      role="button"
                      tabIndex={0}
                      aria-pressed={selected}
                      onKeyDown={e => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); selectProvider(provider.id) } }}
                    >
                      <div>
                        <div className="wizard-option-title">{provider.label}</div>
                        <div className="wizard-option-desc">{provider.subtitle}</div>
                      </div>
                      <span className={`wizard-badge ${ready ? 'wizard-badge--ok' : auth.expired ? 'wizard-badge--warn' : 'wizard-badge--muted'}`}>
                        {ready ? '✓ Connected' : auth.expired ? 'Expired' : 'Not connected'}
                      </span>
                    </div>

                    {!ready && (
                      <div className="wizard-cmd-row" onClick={e => e.stopPropagation()}>
                        <code className="wizard-cmd">{provider.authCommand}</code>
                        <button
                          type="button"
                          className="wfd-cancel-btn wizard-copy-btn"
                          onClick={() => copyCommand(provider.authCommand)}
                        >
                          <Icon name={copiedCmd === provider.authCommand ? 'check' : 'copy'} size={14} />
                          <span>{copiedCmd === provider.authCommand ? 'Copied' : 'Copy'}</span>
                        </button>
                      </div>
                    )}
                    {/* Kept once connected, so the dialog can still report how the sign-in ended. */}
                    <div>
                      <ProviderRelogin provider={provider.id} label={provider.label} buttonText="Browser sign-in"
                        onChanged={onRefreshStatus} onRetry={onRefreshStatus} />
                    </div>
                  </div>
                )
              })}

              <div
                className={`wizard-option${selection.choice === 'local' ? ' selected' : ''}`}
                role="button"
                tabIndex={0}
                aria-pressed={selection.choice === 'local'}
                onClick={() => selectProvider('local')}
                onKeyDown={e => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); selectProvider('local') } }}
              >
                <div className="wizard-option-top">
                  <div>
                    <div className="wizard-option-title">Local model server (Ollama / LM Studio)</div>
                    <div className="wizard-option-desc">Run fully local with no cloud login required</div>
                  </div>
                  <span className="wizard-badge wizard-badge--muted">Self-hosted</span>
                </div>

                {selection.choice === 'local' && (
                  <div className="wizard-local-fields" onClick={e => e.stopPropagation()}>
                    <div className="wizard-field-grid">
                      <div className="config-row">
                        <label className="config-label" htmlFor="wizard-local-harness">Harness</label>
                        <select
                          id="wizard-local-harness"
                          className="config-input"
                          value={selection.localHarness}
                          onChange={e => setSelection(prev => ({ ...prev, localHarness: e.target.value as LocalHarness }))}
                        >
                          <option value="claude">Claude CLI (Anthropic-compatible)</option>
                          <option value="codex">Codex CLI (OpenAI-compatible)</option>
                        </select>
                      </div>
                      {selection.localHarness === 'codex' && (
                        <div className="config-row">
                          <label className="config-label" htmlFor="wizard-local-server">Server</label>
                          <select
                            id="wizard-local-server"
                            className="config-input"
                            value={selection.localServer}
                            onChange={e => setSelection(prev => ({ ...prev, localServer: e.target.value as CodexLocalServer }))}
                          >
                            {CODEX_LOCAL_SERVERS.map(s => (
                              <option key={s} value={s}>{s === 'ollama' ? 'Ollama' : 'LM Studio'}</option>
                            ))}
                          </select>
                        </div>
                      )}
                    </div>

                    <div className="config-row">
                      <label className="config-label" htmlFor="wizard-local-url">Server URL</label>
                      <input
                        id="wizard-local-url"
                        className="config-input"
                        type="url"
                        placeholder="http://host.docker.internal:11434"
                        value={selection.localBaseUrl}
                        onChange={e => setSelection(prev => ({ ...prev, localBaseUrl: e.target.value }))}
                      />
                      {localUrlHint && <div className="wizard-field-hint wizard-field-hint--warn">{localUrlHint}</div>}
                    </div>

                    <div className="wizard-field-grid">
                      <div className="config-row">
                        <label className="config-label" htmlFor="wizard-local-model">Model tag</label>
                        <input
                          id="wizard-local-model"
                          className="config-input"
                          placeholder="qwen3.8:27b"
                          value={selection.localModelTag}
                          onChange={e => setSelection(prev => ({ ...prev, localModelTag: e.target.value }))}
                        />
                      </div>
                      <div className="config-row">
                        <label className="config-label" htmlFor="wizard-local-ctx">Context window (optional)</label>
                        <input
                          id="wizard-local-ctx"
                          className="config-input"
                          inputMode="numeric"
                          placeholder="65536"
                          value={selection.contextWindow}
                          onChange={e => setSelection(prev => ({ ...prev, contextWindow: e.target.value }))}
                        />
                      </div>
                    </div>

                    {suggestions.length > 0 && (
                      <div className="wizard-chips">
                        {suggestions.map(s => (
                          <button
                            key={s.tag}
                            type="button"
                            className={`swf-agent-pill${selection.localModelTag === s.tag ? ' selected' : ''}`}
                            onClick={() => setSelection(prev => ({ ...prev, localModelTag: s.tag }))}
                          >
                            {s.label}
                          </button>
                        ))}
                      </div>
                    )}
                  </div>
                )}
              </div>
            </div>

            {!providerValidation.ok && (
              <div className="wizard-hint">{providerValidation.error}</div>
            )}

            <div className="wizard-footer">
              <span className="wizard-poll-note">Checking credentials automatically…</span>
              <button
                type="button"
                className="config-save-btn"
                disabled={!providerValidation.ok}
                onClick={() => setStep(2)}
              >
                Continue →
              </button>
            </div>
          </div>
        )}

        {step === 2 && (
          <div className="wizard-body">
            <h1 className="wizard-title">Optional integrations</h1>
            <p className="wizard-subtitle">
              {chatAvailable
                ? 'Built-in Web Chat is ready. Connect Telegram or import GitHub repositories now, or skip for now.'
                : 'Connect Telegram so your first agent can receive commands. GitHub is optional. Assign agents to projects to give them repository access.'}
            </p>

            <div className="wizard-provider-list">
              <div className="wizard-integration-card">
                <div className="setup-card-icon"><Icon name="chat" size={20} /></div>
                <div className="setup-card-body">
                  <div className="wizard-option-title">
                    Telegram{' '}
                    <span className={`wizard-badge ${telegramStopped ? 'wizard-badge--warn' : telegramOk ? 'wizard-badge--ok' : chatAvailable ? 'wizard-badge--muted' : 'wizard-badge--warn'}`}>
                      {telegramStopped ? 'Not running' : telegramOk ? '✓ Connected' : chatAvailable ? 'Optional' : 'Required'}
                    </span>
                  </div>
                  <div className="wizard-option-desc">Chat with your agents from Telegram DMs and group chats.</div>
                  {telegramStopped && (
                    <div className="wizard-field-hint wizard-field-hint--warn" role="status">
                      The tokens are saved, but fleet-telegram is not running. Run <code>phleet enable telegram</code>, then <code>phleet up</code>.
                    </div>
                  )}
                </div>
                <button
                  type="button"
                  className={telegramOk ? 'wfd-cancel-btn' : 'config-save-btn'}
                  onClick={() => setTelegramOpen(true)}
                >
                  {telegramOk ? 'Update' : 'Connect'}
                </button>
              </div>

              <div className="wizard-integration-card">
                <div className="setup-card-icon"><Icon name="workflows" size={20} /></div>
                <div className="setup-card-body">
                  <div className="wizard-option-title">
                    GitHub App{' '}
                    <span className={`wizard-badge ${githubOk ? 'wizard-badge--ok' : 'wizard-badge--muted'}`}>
                      {githubOk ? 'Connected' : 'Optional'}
                    </span>
                  </div>
                  <div className="wizard-option-desc">Create or reuse an app, select repositories and choose the default for your lead agent.</div>
                </div>
                <button
                  type="button"
                  className={githubOk ? 'wfd-cancel-btn' : 'config-save-btn'}
                  onClick={() => setGithubOpen(true)}
                >
                  {githubOk ? 'Update' : 'Connect'}
                </button>
              </div>
            </div>

            {!canProceedFromIntegrations && (
              <div className="setup-prereq-banner setup-prereq-banner--amber">
                Web Chat is not enabled on this deployment — connect Telegram to continue.
              </div>
            )}

            <div className="wizard-footer">
              <button type="button" className="wfd-cancel-btn" onClick={() => setStep(1)}>
                ← Back
              </button>
              <div className="wizard-footer-actions">
                {chatAvailable && !telegramOk && !githubOk ? (
                  <button type="button" className="config-save-btn" onClick={() => setStep(3)}>
                    Skip for now →
                  </button>
                ) : (
                  <button
                    type="button"
                    className="config-save-btn"
                    disabled={!canProceedFromIntegrations}
                    onClick={() => setStep(3)}
                  >
                    Continue →
                  </button>
                )}
              </div>
            </div>
          </div>
        )}

        {step === 3 && (
          <div className="wizard-body">
            <h1 className="wizard-title">Launch your first agent</h1>
            <p className="wizard-subtitle">
              Start with a Co-CTO agent — your main partner that can help plan work and spin up specialist agents on demand.
            </p>

            {savedWithBootError && launchedAgent ? (
              <>
                <div className="signin-error" role="alert">{bootError}</div>
                <p className="wizard-hint">The agent is saved. Open the dashboard to reprovision it.</p>
                <button type="button" className="config-save-btn" onClick={() => onComplete(launchedAgent, false)}>
                  Open dashboard →
                </button>
              </>
            ) : bootStage === 'idle' || bootStage === 'error' ? (
              <>
                <div className="wizard-summary-pills">
                  <span className="wizard-badge wizard-badge--ok">
                    Provider: {selection.choice === 'local' ? `Local (${selection.localHarness})` : activeProvider}
                  </span>
                  {chatAvailable && <span className="wizard-badge wizard-badge--ok">Web Chat</span>}
                  {telegramOk && <span className="wizard-badge wizard-badge--ok">Telegram</span>}
                  {githubOk && <span className="wizard-badge wizard-badge--ok">GitHub</span>}
                  <span className="wizard-badge wizard-badge--ok">
                    Projects: {firstAgentProjects(template, projectNames?.active, projectNames?.archived).join(', ') || 'none'}
                  </span>
                </div>

                <div className="wizard-field-grid">
                  <div className="config-row">
                    <label className="config-label" htmlFor="wizard-agent-name">Agent name</label>
                    <input
                      id="wizard-agent-name"
                      className="config-input"
                      value={agentName}
                      onChange={e => setAgentName(e.target.value)}
                      placeholder="cto"
                    />
                  </div>
                  <div className="config-row">
                    <label className="config-label" htmlFor="wizard-agent-display">Display name</label>
                    <input
                      id="wizard-agent-display"
                      className="config-input"
                      value={displayName}
                      onChange={e => setDisplayName(e.target.value)}
                      placeholder="CTO"
                    />
                  </div>
                </div>

                {selection.choice !== 'local' ? (
                  <div className="config-row">
                    <label className="config-label" htmlFor="wizard-agent-model">Model</label>
                    <select
                      id="wizard-agent-model"
                      className="config-input"
                      value={model}
                      onChange={e => setModel(e.target.value)}
                    >
                      {cloudModels.map(m => <option key={m} value={m}>{m}</option>)}
                    </select>
                  </div>
                ) : (
                  <div className="wizard-local-summary">
                    <span>Local model: <code>{selection.localModelTag}</code></span>
                    <span>Server: <code>{selection.localBaseUrl}</code></span>
                  </div>
                )}

                {bootStage === 'error' && bootError && (
                  <div className="signin-error" role="alert">{bootError}</div>
                )}

                {!template && (templateError ? (
                  <div className="signin-error" role="alert">
                    {templateError}{' '}
                    <button type="button" className="wfd-cancel-btn" onClick={() => {
                      setTemplateError('')
                      setTemplateAttempt(attempt => attempt + 1)
                    }}>Retry template</button>
                  </div>
                ) : <p className="wizard-hint">Loading the Co-CTO template…</p>)}

                <div className="wizard-footer">
                  <button type="button" className="wfd-cancel-btn" onClick={() => { setBootStage('idle'); setStep(2) }}>
                    ← Back
                  </button>
                  <button type="button" className="config-save-btn" disabled={!template} onClick={() => void handleLaunch()}>
                    Launch agent
                  </button>
                </div>
              </>
            ) : (
              <div className="wizard-boot">
                <ul className="wizard-boot-steps">
                  <li className="done">
                    <span className="wizard-boot-mark">✓</span>
                    <span>Creating <code>{launchedAgent}</code> configuration</span>
                  </li>
                  <li className={bootStage === 'creating' ? 'active' : 'done'}>
                    <span className="wizard-boot-mark">{bootStage === 'creating' ? '…' : '✓'}</span>
                    <span>Starting container</span>
                  </li>
                  <li className={bootStage === 'ready' ? 'done' : bootStage === 'starting' ? 'active' : ''}>
                    <span className="wizard-boot-mark">{bootStage === 'ready' ? '✓' : bootStage === 'starting' ? '…' : '○'}</span>
                    <span>{bootStage === 'ready' ? 'Online and ready to chat' : 'Waiting for first heartbeat…'}</span>
                  </li>
                </ul>

                <div className="wizard-footer">
                  <span className="wizard-poll-note">
                    {bootStage === 'ready' ? 'Your agent is live.' : 'The first container boot downloads the provider CLI and usually takes 15–60 seconds.'}
                  </span>
                  {launchedAgent && bootStage === 'ready' && (
                    <button
                      type="button"
                      className="config-save-btn"
                      onClick={() => onComplete(launchedAgent, chatAvailable)}
                    >
                      {chatAvailable ? 'Start chatting →' : 'Open dashboard →'}
                    </button>
                  )}
                </div>
              </div>
            )}
          </div>
        )}
      </div>

      {telegramOpen && (
        <ConnectTelegramModal
          onClose={() => setTelegramOpen(false)}
          onConnected={() => onRefreshStatus()}
        />
      )}
      {githubOpen && (
        <ConnectGitHubModal
          onClose={() => setGithubOpen(false)}
          onConnected={() => onRefreshStatus()}
        />
      )}
    </div>
  )
}
