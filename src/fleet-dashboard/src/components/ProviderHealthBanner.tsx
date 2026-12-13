import type { SetupStatus } from '../setupWizard'
import { attentionText, providerHealth, type ProviderRefreshOutcome } from '../providerHealth'
import Icon from './Icon'

type Props = {
  status: SetupStatus | null
  refresh: readonly ProviderRefreshOutcome[]
}

export function ProviderStatusStrip({ status, refresh }: Props) {
  if (!status) return null
  const pills = providerHealth(status, refresh).map(p => ({
    id: p.id,
    name: p.label.split(' (')[0],
    state: !p.connected ? 'Not connected' : p.needsAttention ? 'Needs attention' : 'Healthy',
    tone: !p.connected ? '' : p.needsAttention ? 'pill-danger' : 'pill-ok',
    symbol: !p.connected ? '–' : p.needsAttention ? '!' : '✓',
  }))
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
