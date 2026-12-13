import type { SetupStatus } from '../setupWizard'
import { attentionText, providerHealth, type ProviderRefreshOutcome } from '../providerHealth'
import Icon from './Icon'

type Props = {
  status: SetupStatus | null
  refresh: readonly ProviderRefreshOutcome[]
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
