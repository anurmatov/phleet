import { useCallback, useEffect, useMemo, useRef, useState, type FormEvent } from 'react'
import { apiFetch, heartbeatAge } from '../utils'
import { avatarPath, avatarSrc } from '../avatar'
import {
  TELEGRAM_USER_ID_PROBLEM, USER_NOTES_MAX_LENGTH, buildWebInviteUrl, deviceTitle, parseTelegramUserId, readDevices,
  readUsers, userWriteProblem, type DeviceRow, type UserSummary,
} from '../session'
import { readChatAgents, type ChatAgent } from '../chatProtocol'
import {
  DEVICE_NAME_MAX_LENGTH, PHLEET_CONSOLE_APP_STORE_URL, copyPhoneSetupCode, emptyPhoneSetupForm, phoneSetupCode,
  phoneSetupFormProblem, phoneSetupProblemMessage, type PhoneSetupForm,
} from '../phoneSetup'
import { qrMatrix } from '../qrMatrix'
import { useTick } from '../hooks/useTick'
import Avatar, { AvatarControls } from './Avatar'
import Icon from './Icon'
import QrCode from './QrCode'

const VISIBLE_SECONDS = 120

export const SHARED_CONTEXT_WARNING =
  'Assigned members share this agent\u2019s conversation context, memory, and tool permissions. ' +
  'Assign only agents whose tools and workspace are safe for this user, or use a dedicated agent for isolation.'

type PanelState =
  | { kind: 'edit'; user: UserSummary; displayName: string; allowedAgents: string[]; notes: string; telegramId: string }
  | { kind: 'web-invite'; requestId: number; user: UserSummary; url: string | null; error: string; busy: boolean }
  | { kind: 'ios-invite'; requestId: number; user: UserSummary; form: PhoneSetupForm; code: string | null; error: string; busy: boolean }
  | { kind: 'devices'; requestId: number; user: UserSummary; devices: DeviceRow[] | null; error: string; confirming: string | null }

/**
 * Owner-only Users page (authenticated mode only): edit the owner's own profile, create, edit, and
 * revoke member users, manage their agent allowlists and devices, and issue one-time QR + link
 * invites for Web and iOS.
 */
export default function UsersView({ onToast }: { onToast?: (message: string, ok: boolean) => void }) {
  useTick()
  const [users, setUsers] = useState<UserSummary[] | null>(null)
  const [agents, setAgents] = useState<ChatAgent[]>([])
  const [listError, setListError] = useState('')
  const [adding, setAdding] = useState(false)
  const [newName, setNewName] = useState('')
  const [newAgents, setNewAgents] = useState<string[]>([])
  const [newNotes, setNewNotes] = useState('')
  const [newTelegramId, setNewTelegramId] = useState('')
  const [createError, setCreateError] = useState('')
  const [creating, setCreating] = useState(false)
  const [confirmRevoke, setConfirmRevoke] = useState<string | null>(null)
  const [panel, setPanel] = useState<PanelState | null>(null)
  const panelRequestRef = useRef(0)
  const [savingEdit, setSavingEdit] = useState(false)
  const [editError, setEditError] = useState('')
  const [copyResult, setCopyResult] = useState<{ value: string; allowed: boolean } | null>(null)

  const load = useCallback(async () => {
    try {
      const [usersResp, agentsResp] = await Promise.all([
        apiFetch('/api/auth/users'),
        apiFetch('/api/chat/agents'),
      ])
      if (!usersResp.ok) {
        setListError(usersResp.status === 403
          ? 'Multi-user access requires ORCHESTRATOR_AUTH_TOKEN and an owner session.'
          : `Users could not be read (HTTP ${usersResp.status}).`)
        return
      }
      setUsers(readUsers(await usersResp.json()))
      setListError('')
      let agentsBody: unknown = null
      try { agentsBody = await agentsResp.json() } catch { /* ignore */ }
      const parsedAgents = readChatAgents(agentsResp.status, agentsBody)
      if (parsedAgents.status === 'ok') setAgents(parsedAgents.agents)
    } catch {
      setListError('Users could not be read.')
    }
  }, [])

  useEffect(() => { void load() }, [load])

  // Auto-hide one-time Web invite URLs and iOS setup codes after two minutes on screen.
  const shownSecret = panel?.kind === 'web-invite'
    ? panel.url
    : panel?.kind === 'ios-invite'
      ? panel.code
      : null

  useEffect(() => {
    if (!shownSecret) return
    const timer = window.setTimeout(() => {
      setPanel(current => {
        if (!current) return null
        if (current.kind === 'web-invite') return { ...current, url: null }
        if (current.kind === 'ios-invite') return { ...current, code: null }
        return current
      })
    }, VISIBLE_SECONDS * 1000)
    return () => window.clearTimeout(timer)
  }, [shownSecret])

  const qrData = useMemo(() => (shownSecret ? qrMatrix(shownSecret) : null), [shownSecret])
  const copied = copyResult === null || copyResult.value !== shownSecret
    ? 'no'
    : copyResult.allowed ? 'yes' : 'refused'

  async function copySecret(value: string) {
    const allowed = await copyPhoneSetupCode(value, navigator.clipboard)
    setCopyResult({ value, allowed })
  }

  function toggleAgent(selected: string[], name: string): string[] {
    return selected.includes(name) ? selected.filter(a => a !== name) : [...selected, name]
  }

  async function createMember(event: FormEvent) {
    event.preventDefault()
    if (creating || !newName.trim()) return
    const telegramUserId = parseTelegramUserId(newTelegramId)
    if (telegramUserId === undefined) return setCreateError(TELEGRAM_USER_ID_PROBLEM)
    setCreating(true)
    setCreateError('')
    try {
      const response = await apiFetch('/api/auth/users', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ displayName: newName.trim(), agents: newAgents, notes: newNotes, telegramUserId }),
      })
      if (!response.ok) {
        setCreateError(await userWriteProblem(response, 'Could not create member'))
        return
      }
      setNewName('')
      setNewAgents([])
      setNewNotes('')
      setNewTelegramId('')
      setAdding(false)
      onToast?.('Member added.', true)
      await load()
    } catch {
      setCreateError('The orchestrator did not answer.')
    } finally {
      setCreating(false)
    }
  }

  async function saveEdit(event: FormEvent) {
    event.preventDefault()
    if (!panel || panel.kind !== 'edit' || savingEdit || !panel.displayName.trim()) return
    const telegramUserId = parseTelegramUserId(panel.telegramId)
    if (telegramUserId === undefined) return setEditError(TELEGRAM_USER_ID_PROBLEM)
    setSavingEdit(true)
    setEditError('')
    try {
      const response = await apiFetch(`/api/auth/users/${encodeURIComponent(panel.user.userId)}`, {
        method: 'PATCH',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          displayName: panel.displayName.trim(), notes: panel.notes, telegramUserId,
          // The owner has every agent, so there is no list of theirs to send.
          ...(panel.user.role === 'member' ? { agents: panel.allowedAgents } : {}),
        }),
      })
      if (!response.ok) {
        setEditError(await userWriteProblem(response, `Could not update ${panel.user.displayName}`))
        return
      }
      setPanel(null)
      onToast?.(panel.user.role === 'owner' ? 'Your profile was updated.' : 'Member updated.', true)
      await load()
    } catch {
      setEditError('The orchestrator did not answer.')
    } finally {
      setSavingEdit(false)
    }
  }

  async function revokeUser(user: UserSummary) {
    setConfirmRevoke(null)
    try {
      const response = await apiFetch(`/api/auth/users/${encodeURIComponent(user.userId)}/revoke`, { method: 'POST' })
      if (!response.ok && response.status !== 404) {
        onToast?.(`${user.displayName} could not be revoked (HTTP ${response.status}).`, false)
        return
      }
      if (panel && panel.user.userId === user.userId) {
        panelRequestRef.current++
        setPanel(null)
      }
      onToast?.(`${user.displayName} was revoked.`, true)
      await load()
    } catch {
      onToast?.(`${user.displayName} could not be revoked.`, false)
    }
  }

  function openEdit(user: UserSummary) {
    setEditError('')
    panelRequestRef.current++
    setPanel({
      kind: 'edit', user, displayName: user.displayName, allowedAgents: [...(user.allowedAgents ?? [])],
      notes: user.notes, telegramId: user.telegramUserId === null ? '' : String(user.telegramUserId),
    })
  }

  function closePanel() {
    panelRequestRef.current++
    setPanel(null)
  }

  async function openWebInvite(user: UserSummary) {
    const requestId = ++panelRequestRef.current
    setPanel({ kind: 'web-invite', requestId, user, url: null, error: '', busy: true })
    try {
      const response = await apiFetch(`/api/auth/users/${encodeURIComponent(user.userId)}/browser-codes`, { method: 'POST' })
      if (panelRequestRef.current !== requestId) return
      if (!response.ok) {
        const msg = response.status === 409
          ? 'This member has been revoked and cannot be invited.'
          : `Could not issue browser invite (HTTP ${response.status}).`
        setPanel(current =>
          current && current.kind === 'web-invite' && current.requestId === requestId && current.user.userId === user.userId
            ? { ...current, url: null, error: msg, busy: false }
            : current)
        return
      }
      const issued = await response.json() as { code?: string }
      if (panelRequestRef.current !== requestId) return
      if (!issued.code) {
        setPanel(current =>
          current && current.kind === 'web-invite' && current.requestId === requestId && current.user.userId === user.userId
            ? { ...current, url: null, error: 'The orchestrator did not issue a code.', busy: false }
            : current)
        return
      }
      const url = buildWebInviteUrl(window.location.origin, issued.code)
      setPanel(current =>
        current && current.kind === 'web-invite' && current.requestId === requestId && current.user.userId === user.userId
          ? { ...current, url, error: '', busy: false }
          : current)
    } catch {
      if (panelRequestRef.current !== requestId) return
      setPanel(current =>
        current && current.kind === 'web-invite' && current.requestId === requestId && current.user.userId === user.userId
          ? { ...current, url: null, error: 'The orchestrator did not answer.', busy: false }
          : current)
    }
  }

  function openIosInvite(user: UserSummary) {
    const requestId = ++panelRequestRef.current
    setPanel({
      kind: 'ios-invite',
      requestId,
      user,
      form: emptyPhoneSetupForm(window.location.origin),
      code: null,
      error: '',
      busy: false,
    })
  }

  async function issueIosInvite() {
    if (!panel || panel.kind !== 'ios-invite' || panel.busy) return
    const problem = phoneSetupFormProblem(panel.form)
    if (problem) {
      setPanel({ ...panel, error: phoneSetupProblemMessage(problem), code: null })
      return
    }
    const targetUserId = panel.user.userId
    const formSnapshot = panel.form
    const requestId = ++panelRequestRef.current
    setPanel({ ...panel, requestId, busy: true, error: '' })
    try {
      const response = await apiFetch(`/api/auth/users/${encodeURIComponent(targetUserId)}/enrollments`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ deviceName: formSnapshot.deviceName.trim() }),
      })
      if (panelRequestRef.current !== requestId) return
      if (!response.ok) {
        const msg = response.status === 409
          ? 'Could not issue code: this user is revoked or at the device limit.'
          : `The orchestrator did not issue a code (HTTP ${response.status}).`
        setPanel(current =>
          current && current.kind === 'ios-invite' && current.requestId === requestId && current.user.userId === targetUserId
            ? { ...current, busy: false, error: msg }
            : current)
        return
      }
      const issued = await response.json() as { enrollmentCode?: string }
      if (panelRequestRef.current !== requestId) return
      const built = phoneSetupCode(formSnapshot, issued.enrollmentCode ?? '')
      if ('problem' in built) {
        setPanel(current =>
          current && current.kind === 'ios-invite' && current.requestId === requestId && current.user.userId === targetUserId
            ? { ...current, busy: false, error: phoneSetupProblemMessage(built.problem) }
            : current)
        return
      }
      setPanel(current =>
        current && current.kind === 'ios-invite' && current.requestId === requestId && current.user.userId === targetUserId
          ? { ...current, busy: false, code: built.code, error: '' }
          : current)
    } catch {
      if (panelRequestRef.current !== requestId) return
      setPanel(current =>
        current && current.kind === 'ios-invite' && current.requestId === requestId && current.user.userId === targetUserId
          ? { ...current, busy: false, error: 'The orchestrator did not answer.' }
          : current)
    }
  }

  async function openDevices(user: UserSummary) {
    const requestId = ++panelRequestRef.current
    setPanel({ kind: 'devices', requestId, user, devices: null, error: '', confirming: null })
    try {
      const response = await apiFetch(`/api/auth/users/${encodeURIComponent(user.userId)}/devices`)
      if (panelRequestRef.current !== requestId) return
      if (!response.ok) {
        setPanel(current =>
          current && current.kind === 'devices' && current.requestId === requestId && current.user.userId === user.userId
            ? { ...current, devices: null, error: `Devices could not be read (HTTP ${response.status}).` }
            : current)
        return
      }
      const rows = readDevices(await response.json())
      if (panelRequestRef.current !== requestId) return
      setPanel(current =>
        current && current.kind === 'devices' && current.requestId === requestId && current.user.userId === user.userId
          ? { ...current, devices: rows, error: '' }
          : current)
    } catch {
      if (panelRequestRef.current !== requestId) return
      setPanel(current =>
        current && current.kind === 'devices' && current.requestId === requestId && current.user.userId === user.userId
          ? { ...current, devices: null, error: 'Devices could not be read.' }
          : current)
    }
  }

  async function revokeMemberDevice(user: UserSummary, device: DeviceRow) {
    try {
      const response = await apiFetch(
        `/api/auth/users/${encodeURIComponent(user.userId)}/devices/${encodeURIComponent(device.deviceId)}/revoke`,
        { method: 'POST' },
      )
      if (!response.ok && response.status !== 404) {
        onToast?.(`${deviceTitle(device)} could not be revoked (HTTP ${response.status}).`, false)
        return
      }
      onToast?.(`${deviceTitle(device)} was revoked.`, true)
      await Promise.all([openDevices(user), load()])
    } catch {
      onToast?.(`${deviceTitle(device)} could not be revoked.`, false)
    }
  }

  const activeUsers = (users?.filter(u => !u.revokedAt) ?? [])
    .sort((a, b) => Number(b.role === 'owner') - Number(a.role === 'owner'))
  const revokedUsers = users?.filter(u => u.revokedAt) ?? []

  return (
    <div className="page-pad">
      <div className="page-head">
        <div>
          <h1 className="page-title">Users</h1>
          <p className="page-sub">
            Manage who can sign in to this fleet. Members have chat-only access to explicitly assigned agents.
          </p>
        </div>
        {!adding && (
          <button className="config-save-btn" onClick={() => { setAdding(true); setCreateError(''); closePanel() }}>
            <Icon name="plus" size={16} />Add member
          </button>
        )}
      </div>

      {listError && <p className="cred-note cred-note-error" role="alert">{listError}</p>}

      {adding && (
        <section className="cred-section">
          <div className="cred-section-header">
            <div className="cred-section-title">New member</div>
          </div>
          <form onSubmit={createMember}>
            <div className="config-row">
              <label className="config-label" htmlFor="new-member-name">Display name</label>
              <input id="new-member-name" className="config-input" value={newName} maxLength={128}
                onChange={e => setNewName(e.target.value)} autoComplete="off" autoFocus />
            </div>
            <ProfileFields id="new-member" notes={newNotes} telegramId={newTelegramId}
              onNotes={setNewNotes} onTelegramId={setNewTelegramId} />
            <div className="config-row">
              <div className="config-label">Assigned chat agents</div>
              <AgentCheckboxes agents={agents} selected={newAgents}
                onToggle={name => setNewAgents(cur => toggleAgent(cur, name))} />
              <p className="users-warning" role="note">{SHARED_CONTEXT_WARNING}</p>
            </div>
            {createError && <p className="cred-note cred-note-error" role="alert">{createError}</p>}
            <div className="config-actions">
              <button className="config-save-btn" type="submit" disabled={creating || !newName.trim()}>
                {creating ? 'Adding…' : 'Add member'}
              </button>
              <button className="wfd-cancel-btn" type="button" onClick={() => setAdding(false)}>Cancel</button>
            </div>
          </form>
        </section>
      )}

      {users !== null && (
        <section className="cred-section">
          <div className="device-list">
            {[...activeUsers, ...revokedUsers].map(user => (
              <div key={user.userId} className={`device-row${user.revokedAt ? ' device-row--revoked' : ''}`}>
                <Avatar kind="user" id={user.userId} name={user.displayName} src={avatarSrc({ kind: 'user', id: user.userId }, user.avatarVersion)} size={36} />
                <div className="device-row-main">
                  <div className="device-row-name">
                    {user.displayName}
                    <span className={`pill device-badge${user.role === 'owner' ? ' pill-ok' : ''}`}>{user.role}</span>
                    {user.revokedAt && <span className="pill device-badge">revoked</span>}
                  </div>
                  <div className="device-row-meta">
                    {user.role === 'owner'
                      ? `All agents · ${user.activeDeviceCount} active device${user.activeDeviceCount === 1 ? '' : 's'}`
                      : `${user.allowedAgents && user.allowedAgents.length > 0 ? user.allowedAgents.join(', ') : 'No agents assigned'} · ${user.activeDeviceCount} active device${user.activeDeviceCount === 1 ? '' : 's'}`}
                    {user.telegramUserId !== null ? ` · Telegram ${user.telegramUserId}` : ''}
                    {user.revokedAt ? ` · revoked ${heartbeatAge(user.revokedAt)}` : ''}
                  </div>
                  {user.notes && <div className="device-row-meta">{user.notes}</div>}
                </div>
                {!user.revokedAt && (
                  <AvatarControls path={avatarPath({ kind: 'user', id: user.userId })} name={user.displayName} version={user.avatarVersion}
                    onChanged={avatarVersion => setUsers(held => held?.map(u => (u.userId === user.userId ? { ...u, avatarVersion } : u)) ?? null)} />
                )}
                {user.role === 'owner' && (
                  <div className="users-row-actions">
                    <button className="cred-action-btn" onClick={() => openEdit(user)}>Edit</button>
                  </div>
                )}
                {user.role === 'member' && !user.revokedAt && (
                  <div className="users-row-actions">
                    <button className="cred-action-btn" onClick={() => openEdit(user)}>Edit</button>
                    <button className="cred-action-btn" onClick={() => void openWebInvite(user)}>Web invite</button>
                    <button className="cred-action-btn" onClick={() => openIosInvite(user)}>iOS setup</button>
                    <button className="cred-action-btn" onClick={() => void openDevices(user)}>Devices</button>
                    {confirmRevoke === user.userId ? (
                      <>
                        <button className="cred-action-btn cred-action-btn--danger" onClick={() => void revokeUser(user)}>
                          Confirm revoke
                        </button>
                        <button className="cred-action-btn" onClick={() => setConfirmRevoke(null)}>Cancel</button>
                      </>
                    ) : (
                      <button className="cred-action-btn" onClick={() => setConfirmRevoke(user.userId)}>Revoke</button>
                    )}
                  </div>
                )}
                {user.role === 'member' && user.revokedAt && (
                  <div className="users-row-actions">
                    <button className="cred-action-btn" onClick={() => void openDevices(user)}>Devices</button>
                  </div>
                )}
              </div>
            ))}
          </div>
        </section>
      )}

      {panel?.kind === 'edit' && (
        <section className="cred-section">
          <div className="cred-section-header">
            <div className="cred-section-title">Edit {panel.user.displayName}</div>
            <button className="wfd-cancel-btn" onClick={closePanel}>Close</button>
          </div>
          <form onSubmit={saveEdit}>
            <div className="config-row">
              <label className="config-label" htmlFor="edit-member-name">Display name</label>
              <input id="edit-member-name" className="config-input" value={panel.displayName} maxLength={128}
                onChange={e => setPanel({ ...panel, displayName: e.target.value })} autoComplete="off" />
            </div>
            <ProfileFields id="edit-member" notes={panel.notes} telegramId={panel.telegramId}
              onNotes={notes => setPanel({ ...panel, notes })}
              onTelegramId={telegramId => setPanel({ ...panel, telegramId })} />
            {panel.user.role === 'member' && (
              <div className="config-row">
                <div className="config-label">Assigned chat agents</div>
                <AgentCheckboxes agents={agents} selected={panel.allowedAgents}
                  onToggle={name => setPanel({ ...panel, allowedAgents: toggleAgent(panel.allowedAgents, name) })} />
                <p className="users-warning" role="note">{SHARED_CONTEXT_WARNING}</p>
              </div>
            )}
            {editError && <p className="cred-note cred-note-error" role="alert">{editError}</p>}
            <div className="config-actions">
              <button className="config-save-btn" type="submit" disabled={savingEdit || !panel.displayName.trim()}>
                {savingEdit ? 'Saving…' : 'Save changes'}
              </button>
              <button className="wfd-cancel-btn" type="button" onClick={closePanel}>Cancel</button>
            </div>
          </form>
        </section>
      )}

      {panel?.kind === 'web-invite' && (
        <section className="cred-section">
          <div className="cred-section-header">
            <div className="cred-section-title">Web sign-in invite for {panel.user.displayName}</div>
            <button className="wfd-cancel-btn" onClick={closePanel}>Close</button>
          </div>
          {panel.busy && <p className="cred-note" role="status">Issuing one-time sign-in link…</p>}
          {panel.error && <p className="cred-note cred-note-error" role="alert">{panel.error}</p>}
          {!panel.busy && !panel.error && panel.url === null && (
            <div className="config-actions">
              <p className="cred-note">The invite was hidden after two minutes.</p>
              <button className="config-save-btn" onClick={() => void openWebInvite(panel.user)}>Issue new invite</button>
            </div>
          )}
          {panel.url && qrData && (
            <div className="phone-setup-result">
              <QrCode matrix={qrData} label={`Web sign-in QR code for ${panel.user.displayName}`} />
              <p className="cred-note" role="status">
                Scan with a camera or share the link below. Single-use, valid for 2 minutes; hides automatically.
              </p>
              <input className="config-input users-invite-url" readOnly value={panel.url}
                aria-label="One-time web sign-in link" onFocus={e => e.currentTarget.select()} />
              <div className="config-actions">
                <button className="config-save-btn" onClick={() => void copySecret(panel.url!)}>
                  <Icon name="copy" size={16} />Copy link
                </button>
                <button className="wfd-cancel-btn" onClick={() => void openWebInvite(panel.user)}>Regenerate</button>
              </div>
              {copied !== 'no' && (
                <p className="cred-note" role="status">
                  {copied === 'yes' ? 'Copied one-time invite link.' : 'Clipboard copy was blocked; scan the QR code or copy the link field.'}
                </p>
              )}
            </div>
          )}
        </section>
      )}

      {panel?.kind === 'ios-invite' && (
        <section className="cred-section">
          <div className="cred-section-header">
            <div className="cred-section-title">iOS app setup for {panel.user.displayName}</div>
            <button className="wfd-cancel-btn" onClick={closePanel}>Close</button>
          </div>
          <div className="phone-setup">
            <div className="config-row">
              <label className="config-label" htmlFor="member-ios-name">Name for the phone (optional)</label>
              <input id="member-ios-name" className="config-input" value={panel.form.deviceName}
                maxLength={DEVICE_NAME_MAX_LENGTH}
                onChange={e => {
                  const requestId = ++panelRequestRef.current
                  setPanel({ ...panel, requestId, form: { ...panel.form, deviceName: e.target.value }, code: null, error: '', busy: false })
                }}
                autoComplete="off" />
            </div>
            <div className="config-row">
              <label className="config-label" htmlFor="member-ios-origin">Address the phone will use</label>
              <input id="member-ios-origin" className="config-input" value={panel.form.origin}
                onChange={e => {
                  const requestId = ++panelRequestRef.current
                  setPanel({ ...panel, requestId, form: { ...panel.form, origin: e.target.value }, code: null, error: '', busy: false })
                }}
                autoComplete="off" spellCheck={false} />
            </div>
            <p className="cred-note">
              Remote phones connect directly over your Tailscale HTTPS address or Cloudflare Tunnel with no open router ports.{' '}
              <a href={PHLEET_CONSOLE_APP_STORE_URL} target="_blank" rel="noopener noreferrer">Get Phleet Console on the App Store</a>.
            </p>
            <div className="wfd-form-row wfd-form-row-inline">
              <div>
                <label className="config-label" htmlFor="member-ios-client-id">Access client ID (optional)</label>
                <input id="member-ios-client-id" className="config-input" value={panel.form.accessClientId}
                  onChange={e => {
                    const requestId = ++panelRequestRef.current
                    setPanel({ ...panel, requestId, form: { ...panel.form, accessClientId: e.target.value }, code: null, error: '', busy: false })
                  }}
                  autoComplete="off" spellCheck={false} />
              </div>
              <div>
                <label className="config-label" htmlFor="member-ios-client-secret">Access client secret (optional)</label>
                <input id="member-ios-client-secret" className="config-input" type="password" value={panel.form.accessClientSecret}
                  onChange={e => {
                    const requestId = ++panelRequestRef.current
                    setPanel({ ...panel, requestId, form: { ...panel.form, accessClientSecret: e.target.value }, code: null, error: '', busy: false })
                  }}
                  autoComplete="off" spellCheck={false} />
              </div>
            </div>
            {panel.error && <p className="cred-note cred-note-error" role="alert">{panel.error}</p>}
            <div className="config-actions phone-setup-actions">
              {panel.code === null
                ? <button className="config-save-btn" onClick={() => void issueIosInvite()} disabled={panel.busy}>
                    {panel.busy ? 'Asking…' : 'Show iOS QR code'}
                  </button>
                : <button className="config-save-btn" onClick={() => setPanel({ ...panel, code: null })}>Hide code</button>}
              <button className="wfd-cancel-btn" onClick={closePanel}>Close</button>
            </div>
            {panel.code && qrData && (
              <div className="phone-setup-result">
                <QrCode matrix={qrData} label={`iOS setup QR code for ${panel.user.displayName}`} />
                <p className="cred-note" role="status">
                  Scan with the Phleet iOS app. Connects one device for {panel.user.displayName}, valid for 15 minutes; hides after two.
                </p>
                <button className="wfd-cancel-btn" onClick={() => void copySecret(panel.code!)}>
                  <Icon name="copy" size={16} />Copy setup code
                </button>
                {copied !== 'no' && (
                  <p className="cred-note" role="status">
                    {copied === 'yes' ? 'Copied. Paste it on the iOS app setup screen.' : 'Clipboard copy was blocked; scan the QR code instead.'}
                  </p>
                )}
              </div>
            )}
          </div>
        </section>
      )}

      {panel?.kind === 'devices' && (
        <section className="cred-section">
          <div className="cred-section-header">
            <div className="cred-section-title">Devices for {panel.user.displayName}</div>
            <button className="wfd-cancel-btn" onClick={closePanel}>Close</button>
          </div>
          {panel.error && <p className="cred-note cred-note-error" role="alert">{panel.error}</p>}
          {panel.devices === null && !panel.error && <p className="cred-note">Loading devices…</p>}
          {panel.devices && (
            <div className="device-list">
              {panel.devices.length === 0 && <p className="cred-note">No devices enrolled yet.</p>}
              {panel.devices.map(device => (
                <div key={device.deviceId} className={`device-row${device.revokedAt ? ' device-row--revoked' : ''}`}>
                  <div className="device-row-main">
                    <div className="device-row-name">
                      {deviceTitle(device)}
                      <span className="pill device-badge">{device.kind}</span>
                      {device.revokedAt && <span className="pill device-badge">revoked</span>}
                    </div>
                    <div className="device-row-meta">
                      {device.revokedAt
                        ? `revoked ${heartbeatAge(device.revokedAt)}`
                        : device.lastSeenAt ? `last seen ${heartbeatAge(device.lastSeenAt)}` : 'not used yet'}
                    </div>
                  </div>
                  {!device.revokedAt && (panel.confirming === device.deviceId ? (
                    <>
                      <button className="cred-action-btn cred-action-btn--danger"
                        onClick={() => void revokeMemberDevice(panel.user, device)}>Confirm revoke</button>
                      <button className="cred-action-btn"
                        onClick={() => setPanel({ ...panel, confirming: null })}>Cancel</button>
                    </>
                  ) : (
                    <button className="cred-action-btn"
                      onClick={() => setPanel({ ...panel, confirming: device.deviceId })}>Revoke</button>
                  ))}
                </div>
              ))}
            </div>
          )}
        </section>
      )}
    </div>
  )
}

function ProfileFields({ id, notes, telegramId, onNotes, onTelegramId }: {
  id: string
  notes: string
  telegramId: string
  onNotes: (notes: string) => void
  onTelegramId: (telegramId: string) => void
}) {
  return (
    <>
      <div className="config-row">
        <label className="config-label" htmlFor={`${id}-notes`}>Notes for the agents (optional)</label>
        <textarea id={`${id}-notes`} className="config-textarea" value={notes} maxLength={USER_NOTES_MAX_LENGTH} rows={2}
          onChange={e => onNotes(e.target.value)} />
        <p className="cred-note">Only you can read these here. The agents this person may use read them too, from their next start.</p>
      </div>
      <div className="config-row">
        <label className="config-label" htmlFor={`${id}-telegram`}>Telegram user ID (optional)</label>
        <input id={`${id}-telegram`} className="config-input" value={telegramId} inputMode="numeric"
          onChange={e => onTelegramId(e.target.value)} autoComplete="off" />
        <p className="cred-note">Lets those agents recognize this person on Telegram too. It gives no access to a bot.</p>
      </div>
    </>
  )
}

function AgentCheckboxes({ agents, selected, onToggle }: {
  agents: ChatAgent[]
  selected: string[]
  onToggle: (agentName: string) => void
}) {
  if (agents.length === 0) {
    return <p className="cred-note">No chat-enabled agents are configured yet.</p>
  }
  return (
    <div className="users-agent-checks">
      {agents.map(agent => (
        <label key={agent.agentName} className="users-agent-check">
          <input
            type="checkbox"
            checked={selected.includes(agent.agentName)}
            onChange={() => onToggle(agent.agentName)}
          />
          <span>{agent.displayName}</span>
          {agent.displayName !== agent.agentName && <span className="device-row-meta">({agent.agentName})</span>}
        </label>
      ))}
    </div>
  )
}
