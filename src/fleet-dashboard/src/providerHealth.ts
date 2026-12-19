// AI provider token health (#700): the Credentials page's AI Providers cards and the warning banner
// on the agents page. Kept free of JSX and `import.meta.env` so `node --test` can run it.
import { CLOUD_PROVIDERS, providerAuthOf, type CloudProvider, type SetupStatus } from './setupWizard.ts'

/**
 * A provider's latest decisive AuthTokenRefreshWorkflow outcome (`GET /api/setup/providers/refresh`).
 * `error` is a fixed category, never the provider's own text.
 */
export interface ProviderRefreshOutcome {
  provider: string
  failed: boolean
  error: string | null
  at: string | null
  workflowId: string
  /** The named credential profile (#817); absent or null for the provider's default login. */
  profile?: string | null
}

export interface ProviderHealth {
  id: CloudProvider
  label: string
  authCommand: string
  connected: boolean
  expired: boolean
  expiresAt: string | null
  /** What to do about the latest refresh, set only when it failed. */
  refreshError: string | null
  refreshFailedAt: string | null
  lastVerifiedAt: string | null
  /** A configured provider whose token expired or whose latest refresh failed. */
  needsAttention: boolean
}

export function providerHealth(status: SetupStatus | null, outcomes: readonly ProviderRefreshOutcome[]): ProviderHealth[] {
  return CLOUD_PROVIDERS.map(p => {
    const auth = providerAuthOf(status, p.id)
    const last = outcomes.find(o => o.provider === p.id && !o.profile)
    const failed = last?.failed === true
    return {
      id: p.id,
      label: p.label,
      authCommand: p.authCommand,
      connected: auth.connected,
      expired: auth.expired,
      expiresAt: auth.expiresAt,
      refreshError: failed ? refreshReason(last.error) : null,
      refreshFailedAt: failed ? last.at : null,
      lastVerifiedAt: !failed && last?.at ? last.at : null,
      needsAttention: auth.connected && (auth.expired || failed),
    }
  })
}

/** A named credential profile's health (#817): its own login and its own latest refresh. */
export interface ProfileHealth {
  provider: CloudProvider
  profile: string
  label: string
  connected: boolean
  expired: boolean
  expiresAt: string | null
  refreshError: string | null
}

export function profileHealth(status: SetupStatus | null, outcomes: readonly ProviderRefreshOutcome[]): ProfileHealth[] {
  return (status?.providers?.profiles ?? []).map(p => {
    const last = outcomes.find(o => o.provider === p.provider && o.profile === p.profile)
    const label = CLOUD_PROVIDERS.find(c => c.id === p.provider)?.label ?? p.provider
    return {
      provider: p.provider,
      profile: p.profile,
      label: `${label} · ${p.profile}`,
      connected: p.connected,
      expired: p.expired,
      expiresAt: p.expiresAt,
      refreshError: last?.failed === true ? refreshReason(last.error) : null,
    }
  })
}

const REASONS: Record<string, string> = {
  invalid_grant: 'Sign-in expired or was revoked. Sign in again with the command below.',
  unauthorized: 'The provider rejected the credentials. Sign in again with the command below.',
  credentials_missing: 'No usable credentials were found. Sign in with the command below.',
  rate_limited: 'The provider is limiting requests; the next scheduled refresh tries again.',
  unavailable: 'The provider could not be reached; the next scheduled refresh tries again.',
  broadcast_failed: 'The token was refreshed but not delivered to the agents. Use Check & sync.',
}

/** An actionable sentence for a refresh failure category; any other value gets the general one. */
export function refreshReason(category: string | null): string {
  return (category && REASONS[category]) || 'The refresh failed. If it keeps failing, sign in again with the command below.'
}

/** What the banner says for one provider. */
export function attentionText(p: ProviderHealth): string {
  return p.expired ? `${p.label}: the token expired` : `${p.label}: the token refresh failed`
}

/** "Check & sync": refresh now and broadcast the provider's current credential to running agents. */
export function syncToAgentsRequest(provider: CloudProvider) {
  return {
    workflowType: 'AuthTokenRefreshWorkflow',
    namespace: 'fleet',
    taskQueue: 'fleet',
    input: { Providers: [provider], ForceRefresh: true },
  }
}
