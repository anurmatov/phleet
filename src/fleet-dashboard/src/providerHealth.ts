// AI provider token health (#700): the Credentials page's AI Providers cards and the warning banner
// on the agents page. Kept free of JSX and `import.meta.env` so `node --test` can run it.
import { CLOUD_PROVIDERS, providerAuthOf, type CloudProvider, type SetupStatus } from './setupWizard.ts'

/** A provider's latest AuthTokenRefreshWorkflow outcome (`GET /api/setup/providers/refresh`). */
export interface ProviderRefreshOutcome {
  provider: string
  failed: boolean
  error: string | null
  at: string | null
  workflowId: string
}

export interface ProviderHealth {
  id: CloudProvider
  label: string
  authCommand: string
  connected: boolean
  expired: boolean
  expiresAt: string | null
  /** Set only when the latest refresh failed. */
  refreshError: string | null
  refreshFailedAt: string | null
  /** A configured provider whose token expired or whose latest refresh failed. */
  needsAttention: boolean
}

export function providerHealth(status: SetupStatus | null, outcomes: readonly ProviderRefreshOutcome[]): ProviderHealth[] {
  return CLOUD_PROVIDERS.map(p => {
    const auth = providerAuthOf(status, p.id)
    const last = outcomes.find(o => o.provider === p.id)
    const failed = last?.failed === true
    return {
      id: p.id,
      label: p.label,
      authCommand: p.authCommand,
      connected: auth.connected,
      expired: auth.expired,
      expiresAt: auth.expiresAt,
      refreshError: failed ? (last.error || 'the refresh failed') : null,
      refreshFailedAt: failed ? last.at : null,
      needsAttention: auth.connected && (auth.expired || failed),
    }
  })
}

/** What the banner says for one provider. */
export function attentionText(p: ProviderHealth): string {
  return p.expired ? `${p.label}: the token expired` : `${p.label}: the token refresh failed`
}

/** "Sync to agents": refresh now and broadcast the provider's current credential to running agents. */
export function syncToAgentsRequest(provider: CloudProvider) {
  return {
    workflowType: 'AuthTokenRefreshWorkflow',
    namespace: 'fleet',
    taskQueue: 'fleet',
    input: { Providers: [provider], ForceRefresh: true },
  }
}
