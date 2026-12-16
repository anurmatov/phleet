import { ConnectGitHubModal } from './GitHubIntegration'
import { useState, useEffect, useRef } from 'react'
import { ApiError, apiFetch, apiGet, apiSend, errorMessage } from '../utils'
import type { AgentState, AgentTemplateSummary } from '../types'
import { coCtoTelegramOffer, coCtoTelegramPatch, findCoCto, type RichTelegramStatus, type TelegramAgentConfig } from '../telegramSetup'
import type { SetupStatus } from '../setupWizard'
import Icon from './Icon'

interface SetupBannerProps {
  status: SetupStatus | null
  agentCount: number
  onConnected: () => void
  onNewAgentFromTemplate: (templateName: string) => void
}

let _toastId = 0

// ── Telegram Modal ────────────────────────────────────────────────────────────

interface TelegramModalProps {
  current?: RichTelegramStatus | null
  onClose: () => void
  onConnected: (toast: string) => void
}

export function ConnectTelegramModal({ current: supplied, onClose, onConnected }: TelegramModalProps) {
  const [status, setStatus] = useState<RichTelegramStatus | null>(null)
  const [loadError, setLoadError] = useState(false)
  useEffect(() => {
    if (supplied) return
    let active = true
    apiGet<{ telegram: RichTelegramStatus }>('/api/credentials/connections')
      .then(data => { if (active) setStatus(data.telegram) })
      .catch(() => { if (active) setLoadError(true) })
    return () => { active = false }
  }, [supplied])

  const current = supplied ?? status
  if (current) return <TelegramSettingsForm onClose={onClose} onConnected={onConnected} current={current} />

  return (
    <div className="config-modal-overlay" onClick={onClose}>
      <div className="config-modal" onClick={e => e.stopPropagation()}>
        <div className="config-modal-header">
          <span className="config-modal-title">{loadError ? 'Could not load Telegram settings' : 'Loading Telegram settings…'}</span>
          <button className="icon-btn config-modal-close" onClick={onClose} aria-label="Close"><Icon name="close" /></button>
        </div>
      </div>
    </div>
  )
}

async function loadCoCto(configuredName: string | null) {
  const agents = await apiGet<AgentState[]>('/api/agents')
  const name = findCoCto(agents, configuredName)
  if (!name) return null
  const path = `/api/agents/${encodeURIComponent(name)}`
  const config = await apiGet<TelegramAgentConfig>(`${path}/config`)
  return { name, path, config }
}

const pairingPath = '/api/setup/telegram/pairing'
type PairingLink = { id: string; botUsername: string; privateUrl: string }
type PairingPoll = { pending: true } | { userId: string; displayName: string; groupUrl: string }
  | { groupChatId: string; title: string }
type PairingAttempt = { controller: AbortController; id?: string }

async function cancelPairing(attempt: PairingAttempt | null) {
  attempt?.controller.abort()
  if (!attempt?.id) return
  try {
    await apiSend(`${pairingPath}/${encodeURIComponent(attempt.id)}`, 'DELETE')
  } catch (error) {
    if (!(error instanceof ApiError && error.status === 404)) throw error
  }
}

function TelegramSettingsForm({ current, onClose, onConnected }: TelegramModalProps & { current: RichTelegramStatus }) {
  const [ctoBotToken, setCtoBotToken] = useState('')
  const [notifierBotToken, setNotifierBotToken] = useState('')
  const [groupChatId, setGroupChatId] = useState(current.groupChatId === '0' ? '' : current.groupChatId ?? '')
  const [userId, setUserId] = useState(current.userId ?? '')
  const [manual, setManual] = useState(current.configured)
  const [confirmUnusedBot, setConfirmUnusedBot] = useState(false)
  const [pairLink, setPairLink] = useState<PairingLink | null>(null)
  const [matchedUser, setMatchedUser] = useState<{ displayName: string; groupUrl: string } | null>(null)
  const [matchedGroup, setMatchedGroup] = useState<string | null>(null)
  const [pairBusy, setPairBusy] = useState(false)
  const [pairError, setPairError] = useState('')
  const pairing = useRef<PairingAttempt | null>(null)
  const [testState, setTestState] = useState<'idle' | 'testing' | 'ok' | 'error'>('idle')
  const [testMsg, setTestMsg] = useState('')
  const [fieldErrors, setFieldErrors] = useState<Record<string, boolean>>({})
  const [saveState, setSaveState] = useState<'idle' | 'saving' | 'error'>('idle')
  const [saveMsg, setSaveMsg] = useState('')
  const [coCto, setCoCto] = useState<Awaited<ReturnType<typeof loadCoCto>>>(null)
  const [wireCoCto, setWireCoCto] = useState(true)
  const [checkingAgent, setCheckingAgent] = useState(true)
  const [agentCheckFailed, setAgentCheckFailed] = useState(false)
  const hasCtoToken = !!(ctoBotToken.trim() || current.maskedCtoBotToken)
  const formBusy = testState === 'testing' || saveState === 'saving'
  const offerWiring = coCto && coCtoTelegramOffer(coCto.config, userId, groupChatId)

  useEffect(() => {
    let active = true
    loadCoCto(current.ctoAgent)
      .then(agent => {
        if (!active || !agent) return
        setCoCto(agent)
      })
      .catch(() => { if (active) setAgentCheckFailed(true) })
      .finally(() => { if (active) setCheckingAgent(false) })
    return () => { active = false }
  }, [current.ctoAgent])

  useEffect(() => () => {
    void cancelPairing(pairing.current).catch(() => { /* server expiry is the fallback */ })
    pairing.current = null
  }, [])

  async function stopPairing() {
    const attempt = pairing.current
    await cancelPairing(attempt)
    if (pairing.current === attempt) pairing.current = null
  }

  function clearLinks() {
    void stopPairing().catch(() => { /* server expiry is the fallback */ })
    setPairBusy(false)
    setPairLink(null)
  }

  function pairingFailed(error: unknown) {
    setPairError(error instanceof ApiError && error.message === 'bot_in_use'
      ? 'This bot is already receiving updates. Use manual setup or a new bot.'
      : error instanceof ApiError && error.message === 'invalid_token'
        ? 'Telegram could not verify this bot token.'
        : 'Could not complete pairing. Try again or enter the IDs manually.')
    clearLinks()
    setManual(true)
  }

  async function beginPairing() {
    if (!confirmUnusedBot || pairBusy || !ctoBotToken.trim()) return
    const attempt: PairingAttempt = { controller: new AbortController() }
    const previous = pairing.current
    pairing.current = attempt
    setPairBusy(true)
    setPairError('')
    setPairLink(null)
    if (matchedUser) setUserId(current.userId ?? '')
    if (matchedGroup !== null) setGroupChatId(current.groupChatId === '0' ? '' : current.groupChatId ?? '')
    setMatchedUser(null)
    setMatchedGroup(null)
    resetFeedback()
    try {
      await cancelPairing(previous)
      if (attempt.controller.signal.aborted) return
      const link = await apiGet<PairingLink>(pairingPath, {
        method: 'POST', signal: attempt.controller.signal, headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ ctoBotToken: ctoBotToken.trim(), confirmUnusedBot }),
      })
      attempt.id = link.id
      if (attempt.controller.signal.aborted) {
        await cancelPairing(attempt)
        return
      }
      setPairLink(link)
    } catch (error) {
      if (!attempt.controller.signal.aborted) pairingFailed(error)
    } finally {
      if (!attempt.controller.signal.aborted) setPairBusy(false)
    }
  }

  async function pollPairing(stage: 'private' | 'group') {
    const attempt = pairing.current
    if (!attempt?.id || pairBusy) return
    const signal = attempt.controller.signal
    setPairBusy(true)
    try {
      while (!signal.aborted) {
        const result = await apiGet<PairingPoll>(`${pairingPath}/${encodeURIComponent(attempt.id)}/poll`, {
          method: 'POST', signal, headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ stage }),
        })
        if (signal.aborted) return
        if ('pending' in result) {
          await new Promise(resolve => setTimeout(resolve, 600))
          continue
        }
        if ('userId' in result) {
          setUserId(result.userId)
          setMatchedUser(result)
        } else {
          setGroupChatId(result.groupChatId)
          setMatchedGroup(result.title)
        }
        resetFeedback()
        return
      }
    } catch (error) {
      if (!signal.aborted) pairingFailed(error)
    } finally {
      if (!signal.aborted) setPairBusy(false)
    }
  }

  function resetFeedback() {
    setTestState('idle')
    setSaveState('idle')
    setTestMsg('')
    setSaveMsg('')
    setFieldErrors({})
  }

  function buildPayload() {
    return {
      ctoBotToken: ctoBotToken.trim() || undefined,
      notifierBotToken: notifierBotToken.trim() || undefined,
      groupChatId: groupChatId.trim(),
      userId: userId.trim(),
    }
  }

  function parseFieldErrors(data: Record<string, unknown>, errDetail: string): Record<string, boolean> {
    const fe: Record<string, boolean> = {}
    if (data.errors && typeof data.errors === 'object') {
      const errs = data.errors as Record<string, unknown>
      if (errs.cto_token_invalid) fe.ctoToken = true
      if (errs.notifier_token_invalid) fe.notifierToken = true
      if (errs.group_chat_invalid) fe.groupChat = true
    } else {
      if (errDetail.includes('cto_token_invalid') || /\bcto\b/i.test(errDetail)) fe.ctoToken = true
      if (errDetail.includes('notifier_token_invalid') || /notifier/i.test(errDetail)) fe.notifierToken = true
      if (errDetail.includes('group_chat_invalid') || /group.?chat/i.test(errDetail)) fe.groupChat = true
    }
    return fe
  }

  async function handleTest() {
    setTestState('testing')
    setTestMsg('')
    setFieldErrors({})
    try {
      const res = await apiFetch('/api/setup/telegram/validate', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(buildPayload()),
      })
      const data = await res.json()
      if (res.ok && data.valid) {
        const parts: string[] = []
        if (data.ctoBot?.username) parts.push(`CTO: @${data.ctoBot.username}`)
        if (data.notifierBot?.username) parts.push(`Notifier: @${data.notifierBot.username}`)
        setTestState('ok')
        setTestMsg(parts.length ? parts.join(', ') : 'Connection OK')
      } else {
        setTestState('error')
        const errDetail = String(data.detail ?? data.error ?? 'Validation failed')
        setTestMsg(errDetail)
        setFieldErrors(parseFieldErrors(data, String(data.error ?? errDetail)))
      }
    } catch (e) {
      setTestState('error')
      setTestMsg(String(e))
    }
  }

  async function handleSave() {
    setSaveState('saving')
    setSaveMsg('')
    let settingsSaved = false
    try {
      await stopPairing()
      await apiSend('/api/setup/telegram/save', 'POST', buildPayload())
      settingsSaved = true
      if (!checkingAgent && wireCoCto && offerWiring && coCto) {
        const agent = await loadCoCto(current.ctoAgent)
        if (!agent || agent.name !== coCto.name) {
          setSaveState('error')
          setSaveMsg('Telegram settings saved, but Co-CTO changed. Reopen Telegram settings and try again.')
          return
        }
        const patch = coCtoTelegramPatch(agent.config, userId, groupChatId)
        if (Object.keys(patch).length) {
          try {
            await apiSend(`${agent.path}/config`, 'PUT', patch)
          } catch (error) {
            // A stored allowlist that could not be applied live is applied by reprovisioning.
            if (!(error instanceof ApiError && error.status === 503 &&
              (error.body as { saved?: boolean } | null)?.saved === true)) throw error
          }
        }
        await apiSend(`${agent.path}/reprovision`, 'POST')
      }
      onConnected('✓ Telegram connected')
      onClose()
    } catch (e) {
      setSaveState('error')
      setSaveMsg(settingsSaved ? `Telegram settings saved, but Co-CTO setup failed: ${errorMessage(e)}` : errorMessage(e))
    }
  }

  const fieldErrorCount = Object.values(fieldErrors).filter(Boolean).length

  return (
    <div className="config-modal-overlay" onClick={onClose}>
      <div className="config-modal" style={{ maxWidth: 480 }} onClick={e => e.stopPropagation()}>
        <div className="config-modal-header">
          <span className="config-modal-title">{current.configured ? 'Update Telegram' : 'Connect Telegram'}</span>
          <button className="icon-btn config-modal-close" onClick={onClose} title="Close" aria-label="Close"><Icon name="close" /></button>
        </div>
        <div className="config-modal-body">

          {/* Intro */}
          <p className="setup-modal-intro">
            Fleet agents talk to you via Telegram. The CTO bot is your main chat; the notifier bot
            is a shared bot used for fleet-wide alerts. Group chat ID scopes agent activity to a
            specific group.
          </p>

          {/* CTO bot token */}
          <div className="config-row">
            <label className="config-label">
              CTO bot token <span style={{ color: 'var(--danger)' }}>*</span>
            </label>
            <input
              className={`config-input${fieldErrors.ctoToken ? ' input--error' : ''}`}
              type="password"
              placeholder={current.maskedCtoBotToken ? `Keep current ${current.maskedCtoBotToken}` : 'Paste your bot token'}
              readOnly={formBusy}
              value={ctoBotToken}
              onChange={e => {
                clearLinks()
                if (matchedUser) setUserId(current.userId ?? '')
                if (matchedGroup !== null) setGroupChatId(current.groupChatId === '0' ? '' : current.groupChatId ?? '')
                setMatchedUser(null)
                setMatchedGroup(null)
                setConfirmUnusedBot(false)
                setPairError('')
                setCtoBotToken(e.target.value)
                resetFeedback()
              }}
            />
            <div className="setup-field-hint">
              <a
                href="https://t.me/BotFather"
                target="_blank"
                rel="noopener noreferrer"
                className="setup-helper-link"
              >→ Create a bot (t.me/BotFather)</a>
              {' '}· paste the HTTP API token from BotFather (format: 123456789:ABC-DEF…)
            </div>
          </div>

          {pairError && <p role="alert">{pairError}</p>}
          {matchedUser && <p>Matched Telegram account: <strong>{matchedUser.displayName}</strong>. Check that this is you before saving.</p>}
          {matchedGroup !== null && <p>Matched group: <strong>{matchedGroup}</strong></p>}
          {!manual && (
            <div className="config-row">
              {!pairLink && (
                <>
                  <label>
                    <input type="checkbox" checked={confirmUnusedBot} disabled={formBusy || pairBusy}
                      onChange={e => setConfirmUnusedBot(e.target.checked)} />
                    {' '}I just created this bot and it is not in use.
                  </label>
                  <button type="button" className="wfd-cancel-btn"
                    disabled={!confirmUnusedBot || !ctoBotToken.trim() || formBusy || pairBusy}
                    onClick={() => void beginPairing()}>Verify bot token</button>
                </>
              )}
              {pairLink && !matchedUser && (
                <a href={pairLink.privateUrl} target="_blank" rel="noopener noreferrer"
                  className="setup-helper-link" onClick={() => void pollPairing('private')}>
                  Open @{pairLink.botUsername} in Telegram and tap Start
                </a>
              )}
              {pairLink && matchedUser && matchedGroup === null && (
                <details>
                  <summary>Pair a group (optional)</summary>
                  <a href={matchedUser.groupUrl} target="_blank" rel="noopener noreferrer"
                    className="setup-helper-link" onClick={() => void pollPairing('group')}>Choose a group in Telegram</a>
                </details>
              )}
              {pairBusy && <p role="status">Waiting for Telegram…</p>}
            </div>
          )}
          <details open={manual} onToggle={e => {
            const open = e.currentTarget.open
            if (open && !manual) clearLinks()
            setManual(open)
          }}>
            <summary>Advanced / manual setup</summary>
            <p>Use manual IDs if the bot is already in use or you are unsure.</p>
            {/* Notifier bot token */}
            <div className="config-row">
              <label className="config-label">
                Notifier bot token{' '}
                <span style={{ color: 'var(--text-2)', fontWeight: 400 }}>(optional)</span>
              </label>
              <input
                className={`config-input${fieldErrors.notifierToken ? ' input--error' : ''}`}
                type="password"
                placeholder={current.maskedNotifierBotToken ? `Keep current ${current.maskedNotifierBotToken}` : 'Defaults to the CTO bot'}
                readOnly={formBusy}
                value={notifierBotToken}
                onChange={e => { setNotifierBotToken(e.target.value); resetFeedback() }}
              />
              <div className="setup-field-hint">
                CTO and Notifier can be the same token — one bot per role is just a convention.
              </div>
            </div>

            {/* Group chat ID */}
            <div className="config-row">
              <label className="config-label">
                Group chat ID{' '}
                <span style={{ color: 'var(--text-2)', fontWeight: 400 }}>(optional)</span>
              </label>
              <input
                className={`config-input${fieldErrors.groupChat ? ' input--error' : ''}`}
                placeholder="-1001234567890"
                readOnly={formBusy}
                value={groupChatId}
                onChange={e => { setGroupChatId(e.target.value); setMatchedGroup(null); resetFeedback() }}
              />
              <div className="setup-field-hint">
                <a
                  href="https://t.me/userinfobot"
                  target="_blank"
                  rel="noopener noreferrer"
                  className="setup-helper-link"
                >→ Get your ID (t.me/userinfobot)</a>
                {' '}· add the bot to a group, forward a message from that group to @userinfobot, or use /getchatid
              </div>
            </div>

            {/* Your Telegram user ID */}
            <div className="config-row">
              <label className="config-label">
                Your Telegram user ID <span style={{ color: 'var(--danger)' }}>*</span>
              </label>
              <input
                className="config-input"
                placeholder="123456789"
                readOnly={formBusy}
                value={userId}
                onChange={e => { setUserId(e.target.value.replace(/\D/g, '')); setMatchedUser(null); resetFeedback() }}
              />
              <div className="setup-field-hint">
                <a
                  href="https://t.me/userinfobot"
                  target="_blank"
                  rel="noopener noreferrer"
                  className="setup-helper-link"
                >→ Get your ID (t.me/userinfobot)</a>
                {' '}· send it any message — it replies with your numeric ID. Agents auto-add this ID so you can DM them immediately.
              </div>
            </div>

          </details>

          {offerWiring && coCto && (
            <label className="setup-modal-footer-note">
              <input type="checkbox" disabled={formBusy} checked={wireCoCto} onChange={e => setWireCoCto(e.target.checked)} />
              {' '}Add Telegram settings to {coCto.name} and reprovision it
            </label>
          )}
          {agentCheckFailed && <div className="setup-modal-footer-note">Could not check Co-CTO configuration. Saving will not change any agent.</div>}

          {/* Test result */}
          {testMsg && (
            <div
              className="config-feedback"
              style={{ color: testState === 'ok' ? 'var(--accent)' : 'var(--danger)', marginBottom: 8 }}
            >
              {testMsg}
            </div>
          )}

          {/* Action row */}
          <div style={{ display: 'flex', gap: 8, marginTop: 4, alignItems: 'center', flexWrap: 'wrap' }}>
            <button
              className="wfd-cancel-btn"
              disabled={!hasCtoToken || formBusy || pairBusy || (!manual && !matchedUser)}
              onClick={handleTest}
            >
              {testState === 'testing' ? 'Testing…' : testState === 'ok' ? 'Re-test' : 'Test connection'}
            </button>
            <button
              className="config-save-btn"
              disabled={!hasCtoToken || checkingAgent || testState !== 'ok' || saveState === 'saving' || pairBusy || (!manual && !matchedUser)}
              onClick={handleSave}
            >
              {saveState === 'saving'
                ? 'Saving…'
                : current.configured ? 'Save changes' : 'Save & connect'}
            </button>
            {testState === 'error' && fieldErrorCount > 0 && (
              <span className="setup-validation-count">
                ✕ validation failed ({fieldErrorCount} error{fieldErrorCount !== 1 ? 's' : ''})
              </span>
            )}
          </div>

          {saveMsg && (
            <div
              className="config-feedback"
              style={{ color: 'var(--danger)', marginTop: 8 }}
            >
              {saveMsg}
            </div>
          )}
        </div>
      </div>
    </div>
  )
}

// ── Banner ────────────────────────────────────────────────────────────────────

export default function SetupBanner({ status, agentCount, onConnected, onNewAgentFromTemplate }: SetupBannerProps) {
  const [telegramOpen, setTelegramOpen] = useState(false)
  const [githubOpen, setGithubOpen] = useState(false)
  const [toasts, setToasts] = useState<Array<{ id: number; text: string }>>([])
  const [templates, setTemplates] = useState<AgentTemplateSummary[]>([])

  useEffect(() => {
    apiGet<unknown>('/api/agent-templates')
      .then(data => setTemplates(Array.isArray(data) ? data as AgentTemplateSummary[] : []))
      .catch(() => setTemplates([]))
  }, [])

  if (!status) return null

  const telegramOk = status.telegram.configured
  const githubOk = status.gitHub.configured
  const chatAvailable = status.chatAvailable === true
  const canProvision = telegramOk || chatAvailable
  const bothConfigured = telegramOk && githubOk

  function addToast(text: string) {
    const id = ++_toastId
    setToasts(prev => [...prev, { id, text }])
    setTimeout(() => setToasts(prev => prev.filter(t => t.id !== id)), 5000)
  }

  function handleModalConnected(toast: string) {
    addToast(toast)
    onConnected()
  }

  // Nothing to set up: say nothing. Credentials has the state of both connections.
  if (bothConfigured && agentCount > 0) {
    return (
      <>
        {toasts.map(t => (
          <div key={t.id} className="setup-toast">{t.text}</div>
        ))}
      </>
    )
  }

  return (
    <>
      <div className="setup-banner">
        {/* Telegram card */}
        {!telegramOk ? (
          <div className="setup-card setup-card--pending">
            <div className="setup-card-icon"><Icon name="chat" size={20} /></div>
            <div className="setup-card-body">
              <div className="setup-card-title">Connect Telegram</div>
              <div className="setup-card-desc">Add your bot token so agents can receive and send messages.</div>
            </div>
            <button className="config-save-btn setup-card-btn" onClick={() => setTelegramOpen(true)}>
              Connect
            </button>
          </div>
        ) : (
          <div className="setup-card setup-card--done">
            <div className="setup-card-icon"><Icon name="check" size={20} /></div>
            <div className="setup-card-body">
              <div className="setup-card-title">Telegram connected</div>
            </div>
            <button className="wfd-cancel-btn setup-card-btn" onClick={() => setTelegramOpen(true)}>
              Update
            </button>
          </div>
        )}

        {/* GitHub card */}
        {!githubOk ? (
          <div className="setup-card setup-card--pending">
            <div className="setup-card-icon"><Icon name="workflows" size={20} /></div>
            <div className="setup-card-body">
              <div className="setup-card-title">Connect GitHub App</div>
              <div className="setup-card-desc">Connect an app, import repositories and give agents access through Projects.</div>
            </div>
            <button className="config-save-btn setup-card-btn" onClick={() => setGithubOpen(true)}>
              Connect
            </button>
          </div>
        ) : (
          <div className="setup-card setup-card--done">
            <div className="setup-card-icon"><Icon name="check" size={20} /></div>
            <div className="setup-card-body">
              <div className="setup-card-title">GitHub connected</div>
            </div>
            <button className="wfd-cancel-btn setup-card-btn" onClick={() => setGithubOpen(true)}>
              Update
            </button>
          </div>
        )}

        {/* First agent nudge + template grid */}
        {agentCount === 0 && (
          <div className="setup-card setup-card--info setup-card--templates">
            <div className="setup-card-body">
              <div className="setup-card-title">Provision your first agent</div>
              <div className="setup-card-desc">Start with a co-cto — your strategic AI partner. It can provision specialists (dev, ops, pm, etc.) on demand.</div>

              {/* Channel prerequisite banner when neither Telegram nor Web Chat is ready */}
              {!canProvision && (
                <div className="setup-prereq-banner setup-prereq-banner--amber">
                  <span>Connect Telegram first to provision agents — agents need Telegram to receive commands.</span>
                  <button
                    className="setup-prereq-link"
                    onClick={() => setTelegramOpen(true)}
                  >Configure Telegram</button>
                </div>
              )}

              {/* GitHub soft warning */}
              {canProvision && !githubOk && (
                <div className="setup-prereq-banner setup-prereq-banner--muted">
                  <span>GitHub not configured — agents will chat but can't touch repos until the App is added.</span>
                  <button
                    className="setup-prereq-link"
                    onClick={() => setGithubOpen(true)}
                  >Configure GitHub</button>
                </div>
              )}

              {templates.length > 0 && (
                <div className="template-card-grid">
                  {templates.map(t => (
                    <button
                      key={t.name}
                      className={`template-card${!canProvision ? ' template-card--disabled' : ''}`}
                      onClick={() => canProvision && onNewAgentFromTemplate(t.name)}
                      disabled={!canProvision}
                    >
                      <div className="template-card-name">{t.displayName}</div>
                      <div className="template-card-desc">{t.description}</div>
                      <div className="template-card-meta">
                        <span className="template-card-model">{t.defaultModel.replace('claude-', '').replace('-4-6', '')}</span>
                        <span className="template-card-counts">{t.toolCount} tools · {t.mcpCount} MCPs</span>
                      </div>
                    </button>
                  ))}
                </div>
              )}
            </div>
          </div>
        )}
      </div>

      {/* Toasts */}
      {toasts.map(t => (
        <div key={t.id} className="setup-toast">{t.text}</div>
      ))}

      {telegramOpen && (
        <ConnectTelegramModal
          onClose={() => setTelegramOpen(false)}
          onConnected={handleModalConnected}
        />
      )}
      {githubOpen && (
        <ConnectGitHubModal
          onClose={() => setGithubOpen(false)}
          onConnected={handleModalConnected}
        />
      )}
    </>
  )
}
