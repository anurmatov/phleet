import { useState } from 'react'
import { apiSend, errorMessage } from '../utils'
import { ApiError } from '../apiClient'
import { CLOUD_PROVIDERS, credentialProfileError, type CloudProvider, type SetupStatus } from '../setupWizard'
import { profileHealth, providerHealth, syncToAgentsRequest, type ProfileHealth, type ProviderHealth, type ProviderRefreshOutcome } from '../providerHealth'
import { asOfText, quotaAttention, quotaOf, type ProviderQuota } from '../providerQuota'
import CopyButton from './CopyButton'
import QuotaWindowRows from './QuotaWindowRows'
import ProviderRelogin from './ProviderRelogin'

function ProviderBadge({ p }: { p: ProviderHealth }) {
  const [tone, text] = !p.connected ? ['pill-warn', 'Not connected']
    : p.expired ? ['pill-danger', 'Expired']
    : p.refreshError ? ['pill-danger', 'Refresh failed']
    : ['pill-ok', 'Connected']
  return <span className={`pill ${tone} cred-status-badge`}>{text}</span>
}

/**
 * What agents last saw of the subscription's rate limits (#726), each window as what is left (#728).
 * It ages while no agent on the provider works, so its age is always shown.
 */
function QuotaBlock({ q }: { q: ProviderQuota }) {
  const now = Date.now()
  const attention = quotaAttention(q)
  return (
    <div className="cred-quota">
      <div className="cred-last-validated">
        Rate limits{q.plan ? ` (${q.plan})` : ''}:{' '}
        {attention ? <span className={`pill ${attention.tone}`}>{attention.state}</span> : 'OK'}
        {' · '}<time dateTime={q.observedAt}>{asOfText(q, now)}</time>
      </div>
      {q.windows.length > 0 && <QuotaWindowRows quota={q} now={now} />}
    </div>
  )
}

function ProviderCard({ p, quota, onSynced }: { p: ProviderHealth; quota: ProviderQuota | null; onSynced: () => void }) {
  const [state, setState] = useState<'idle' | 'syncing' | 'ok' | 'failed'>('idle')
  const [message, setMessage] = useState('')

  async function sync() {
    setState('syncing')
    setMessage('')
    try {
      await apiSend('/api/workflows/start', 'POST', syncToAgentsRequest(p.id))
      setState('ok')
      setMessage('Check started: if the refresh succeeds, running agents receive the current credentials.')
      // The refresh runs for a few seconds; then its outcome is read again.
      window.setTimeout(onSynced, 5000)
    } catch (e) {
      setState('failed')
      setMessage(errorMessage(e))
    }
  }

  return (
    <div className="cred-card">
      <div className="cred-card-header">
        <span className="cred-card-name">{p.label}</span>
        <ProviderBadge p={p} />
      </div>
      <div className="cred-card-body">
        {p.connected && p.expiresAt && (
          <div className="cred-last-validated">
            Token {p.expired ? 'expired' : 'expires'}: {new Date(p.expiresAt).toLocaleString()}
          </div>
        )}
        {p.lastVerifiedAt && (
          <div className="cred-last-validated">
            Last verified: <time dateTime={p.lastVerifiedAt}>{new Date(p.lastVerifiedAt).toLocaleString()}</time>
          </div>
        )}
        {p.connected && quota && <QuotaBlock q={quota} />}
        {p.refreshError && (
          <div className="cred-test-result failed">
            Last refresh failed{p.refreshFailedAt ? ` (${new Date(p.refreshFailedAt).toLocaleString()})` : ''}: {p.refreshError}
          </div>
        )}
        <div className="cred-provider-command">
          <code>{p.authCommand}</code>
          <CopyButton text={p.authCommand} label={`Copy ${p.authCommand}`} />
        </div>
      </div>
      <div className="cred-card-actions">
        <ProviderRelogin provider={p.id} label={p.label} onChanged={onSynced} onRetry={() => void sync()} />
        {p.connected && (
          <button title="Check the refresh token now and sync credentials to running agents" className="wfd-cancel-btn" disabled={state === 'syncing'} onClick={() => void sync()}>
            {state === 'syncing' ? 'Checking…' : 'Check & sync'}
          </button>
        )}
      </div>
      {message && <div className={`cred-test-result ${state === 'ok' ? 'ok' : 'failed'}`}>{message}</div>}
    </div>
  )
}

function ProfileBadge({ p }: { p: ProfileHealth }) {
  const [tone, text] = !p.connected ? ['pill-warn', 'Not connected']
    : p.expired ? ['pill-danger', 'Expired']
    : p.refreshError ? ['pill-danger', 'Refresh failed']
    : ['pill-ok', 'Connected']
  return <span className={`pill ${tone} cred-status-badge`}>{text}</span>
}

/** A named credential profile (#817): its login, its refresh, its quota, re-login and delete. */
function ProfileCard({ p, quota, onChanged }: { p: ProfileHealth; quota: ProviderQuota | null; onChanged: () => void }) {
  const [confirming, setConfirming] = useState(false)
  const [message, setMessage] = useState('')

  async function remove() {
    if (!confirming) { setConfirming(true); return }
    setConfirming(false)
    setMessage('')
    try {
      await apiSend(`/api/setup/providers/${p.provider}/profiles/${encodeURIComponent(p.profile)}`, 'DELETE')
      onChanged()
    } catch (e) {
      const agents = e instanceof ApiError && e.status === 409
        ? (e.body as { agents?: string[] } | null)?.agents ?? []
        : []
      setMessage(agents.length > 0 ? `Still used by ${agents.join(', ')}. Move them to another login first.` : errorMessage(e))
    }
  }

  return (
    <div className="cred-card" data-profile={`${p.provider}/${p.profile}`}>
      <div className="cred-card-header">
        <span className="cred-card-name">{p.label}</span>
        <ProfileBadge p={p} />
      </div>
      <div className="cred-card-body">
        {p.connected && p.expiresAt && (
          <div className="cred-last-validated">
            Token {p.expired ? 'expired' : 'expires'}: {new Date(p.expiresAt).toLocaleString()}
          </div>
        )}
        {p.connected && quota && <QuotaBlock q={quota} />}
        {p.refreshError && <div className="cred-test-result failed">Last refresh failed: {p.refreshError}</div>}
      </div>
      <div className="cred-card-actions">
        <ProviderRelogin provider={p.provider} profile={p.profile} label={p.label} onChanged={onChanged} onRetry={onChanged} />
        <button type="button" className="wfd-cancel-btn" onClick={() => void remove()} onBlur={() => setConfirming(false)}>
          {confirming ? 'Confirm delete' : 'Delete'}
        </button>
      </div>
      {message && <div className="cred-test-result failed" role="status">{message}</div>}
    </div>
  )
}

/** Adds a named credential profile (#817) through the same sign-in as Re-login. */
function AddLogin({ onChanged }: { onChanged: () => void }) {
  const [provider, setProvider] = useState<CloudProvider>('codex')
  const [profile, setProfile] = useState('')
  const error = profile ? credentialProfileError(profile) : null
  const label = `${CLOUD_PROVIDERS.find(c => c.id === provider)?.label ?? provider} · ${profile}`
  return (
    <div className="cred-add-login">
      <div className="cred-card-header"><span className="cred-card-name">Add login</span></div>
      <div className="cred-card-body">
        <label>Provider{' '}
          <select value={provider} onChange={e => setProvider(e.target.value as CloudProvider)}>
            {CLOUD_PROVIDERS.map(c => <option key={c.id} value={c.id}>{c.label}</option>)}
          </select>
        </label>{' '}
        <label>Profile name{' '}
          <input value={profile} placeholder="work" maxLength={32} onChange={e => setProfile(e.target.value.trim())} />
        </label>
        {error && <div className="cred-test-result failed" role="status">{error}</div>}
      </div>
      <div className="cred-card-actions">
        <ProviderRelogin provider={provider} profile={profile} label={label} buttonText="Add login"
          disabled={!profile || !!error} onChanged={onChanged} onRetry={onChanged} />
      </div>
    </div>
  )
}

/**
 * The AI provider sign-ins (#700): each token's state and its latest refresh, the command that signs
 * in again on the Phleet host, and a live refresh check that syncs credentials to running agents on success.
 */
export default function AiProvidersSection({ status, refresh, quotas = [], onChanged }: {
  status: SetupStatus | null
  refresh: readonly ProviderRefreshOutcome[]
  quotas?: readonly ProviderQuota[]
  onChanged: () => void
}) {
  return (
    <section className="cred-section">
      <div className="cred-section-title">AI Providers</div>
      <div className="cred-cards">
        {providerHealth(status, refresh).map(p =>
          <ProviderCard key={p.id} p={p} quota={quotaOf(quotas, p.id)} onSynced={onChanged} />)}
      </div>
      <div className="cred-section-title">Named logins</div>
      <p className="cred-last-validated">
        A second account per provider, for example a work login. An agent set to a named login never uses the default one.
      </p>
      <div className="cred-cards">
        {profileHealth(status, refresh).map(p =>
          <ProfileCard key={`${p.provider}/${p.profile}`} p={p} quota={quotaOf(quotas, p.provider, p.profile)} onChanged={onChanged} />)}
        <AddLogin onChanged={onChanged} />
      </div>
    </section>
  )
}
