import { useState } from 'react'
import { apiSend, errorMessage } from '../utils'
import type { SetupStatus } from '../setupWizard'
import { providerHealth, syncToAgentsRequest, type ProviderHealth, type ProviderRefreshOutcome } from '../providerHealth'
import { asOfText, quotaAttention, quotaOf, windowLabel, windowText, type ProviderQuota } from '../providerQuota'
import CopyButton from './CopyButton'

function ProviderBadge({ p }: { p: ProviderHealth }) {
  const [tone, text] = !p.connected ? ['pill-warn', 'Not connected']
    : p.expired ? ['pill-danger', 'Expired']
    : p.refreshError ? ['pill-danger', 'Refresh failed']
    : ['pill-ok', 'Connected']
  return <span className={`pill ${tone} cred-status-badge`}>{text}</span>
}

/**
 * What agents last saw of the subscription's rate limits (#726). Passive: it ages while no agent on
 * the provider works, so its age is always shown.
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
      {q.windows.map(w => (
        <div className="cred-last-validated cred-quota-window" key={w.kind}>
          {w.usedPercent !== null && (
            <meter min={0} max={100} low={80} high={95} optimum={0} value={w.usedPercent}
              aria-label={`${windowLabel(w.kind)} used`} />
          )}{' '}
          {windowText(w, now)}
        </div>
      ))}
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
      {p.connected && (
        <div className="cred-card-actions">
          <button title="Check the refresh token now and sync credentials to running agents" className="wfd-cancel-btn" disabled={state === 'syncing'} onClick={() => void sync()}>
            {state === 'syncing' ? 'Checking…' : 'Check & sync'}
          </button>
        </div>
      )}
      {message && <div className={`cred-test-result ${state === 'ok' ? 'ok' : 'failed'}`}>{message}</div>}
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
    </section>
  )
}
