import type { SetupStatus } from '../setupWizard'
import { attentionText, providerHealth, type ProviderRefreshOutcome } from '../providerHealth'
import { quotaAttention, quotaOf, type ProviderQuota } from '../providerQuota'
import Icon from './Icon'

type Props = {
  status: SetupStatus | null
  refresh: readonly ProviderRefreshOutcome[]
}

/**
 * One pill per provider: its sign-in first, then (#726) a rate limit agents last hit or neared.
 */
export function ProviderStatusStrip({ status, refresh, quotas = [] }: Props & { quotas?: readonly ProviderQuota[] }) {
  if (!status) return null
  const pills = providerHealth(status, refresh).map(p => {
    const limit = p.connected && !p.needsAttention ? quotaAttention(quotaOf(quotas, p.id)) : null
    return {
      id: p.id,
      name: p.label.split(' (')[0],
      state: !p.connected ? 'Not connected' : p.needsAttention ? 'Needs attention' : limit ? limit.state : 'Healthy',
      tone: !p.connected ? '' : p.needsAttention ? 'pill-danger' : limit ? limit.tone : 'pill-ok',
      symbol: !p.connected ? '–' : p.needsAttention || limit ? '!' : '✓',
    }
  })
  return (
    <a className="provider-status-strip" href="#credentials"
      aria-label={`AI provider status: ${pills.map(p => `${p.name}: ${p.state}`).join(', ')}. Open Credentials.`}>
      {pills.map(p => <span className={`pill ${p.tone}`.trim()} key={p.id} title={`${p.name}: ${p.state}`}>
        <span aria-hidden="true">{p.symbol}</span>{p.name}
      </span>)}
    </a>
  )
}

/**
 * On the agents page, only while a configured provider's token has expired or its latest refresh
 * failed (#700): agents on that provider stop working until someone signs in again.
 */
export default function ProviderHealthBanner({ status, refresh }: Props) {
  const attention = providerHealth(status, refresh).filter(p => p.needsAttention)
  if (attention.length === 0) return null
  return (
    <div className="setup-prereq-banner setup-prereq-banner--amber provider-health-banner" role="alert">
      <Icon name="warning" size={15} />
      <span>{attention.map(attentionText).join(' · ')}. Agents on it stop working until you sign in again.</span>
      <a className="setup-prereq-link" href="#credentials">Re-authenticate</a>
    </div>
  )
}
