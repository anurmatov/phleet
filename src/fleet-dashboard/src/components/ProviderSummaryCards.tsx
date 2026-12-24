import { useEffect, useState } from 'react'
import { apiFetch } from '../utils'
import type { SetupStatus } from '../setupWizard'
import type { AgentState } from '../types'
import { profileHealth, providerHealth, type ProviderRefreshOutcome } from '../providerHealth'
import { asOfText, quotaAttention, quotaOf, type ProviderQuota } from '../providerQuota'
import { aggregateModelUsage, DEFAULT_USAGE_FILTERS, formatValue, parseUsageSummary, usageQuery, type ModelUsage, type UsageSummary } from '../usage'
import QuotaWindowRows from './QuotaWindowRows'

const tokenFormat = new Intl.NumberFormat(undefined, { notation: 'compact', maximumFractionDigits: 1 })
const compact = (value: bigint | null) => value === null ? '–' : tokenFormat.format(value)
const exact = (value: bigint | null) => formatValue(value?.toString() ?? null, 'output_tokens')
const MODELS_PER_CARD = 3

/**
 * The last 24 hours of usage (#724), read only while collection is enabled. Kept as read, so each
 * render can attribute it to the credential profile its agents run on now (#820).
 */
function useUsage24h(enabled: boolean) {
  const [summary, setSummary] = useState<{ input: UsageSummary; output: UsageSummary } | null>(null)
  useEffect(() => {
    if (!enabled) return
    const abort = new AbortController()
    const now = new Date()
    const load = async (metric: 'input_tokens' | 'output_tokens') => {
      const response = await apiFetch(`/api/usage?${usageQuery({ ...DEFAULT_USAGE_FILTERS, metric }, now)}`, { signal: abort.signal })
      const result = response.ok ? parseUsageSummary(await response.json()) : null
      return result?.metric === metric ? result : null
    }
    Promise.all([load('input_tokens'), load('output_tokens')])
      .then(([input, output]) => {
        if (!abort.signal.aborted && input && output) setSummary({ input, output })
      })
      .catch(() => { /* An unavailable summary should not interrupt Agents. */ })
    return () => abort.abort()
  }, [enabled])
  return enabled ? summary : null
}

function ModelLine({ m, showProvider = false }: { m: ModelUsage; showProvider?: boolean }) {
  const source = m.profile ? `${m.provider} · ${m.profile}` : m.provider
  const name = showProvider ? `${source} / ${m.model}` : m.model
  return (
    <a className="provider-card-model" href="#usage"
      title={`${source} / ${m.model}: ${exact(m.inputTokens)} in · ${exact(m.outputTokens)} out${m.incomplete ? ' (subtotal: some eligible turns were not measured)' : ''}`}>
      <span className="provider-card-model-name">{name}</span>
      <span className="provider-card-model-figures">
        {compact(m.inputTokens)} / {compact(m.outputTokens)} · {m.turns} {m.turns === 1 ? 'turn' : 'turns'}{m.incomplete ? ' · subtotal' : ''}
      </span>
    </a>
  )
}

/** One provider login's card: sign-in state, what is left of each quota window, 24h usage by model. */
function ProviderCard({ id, name, connected, needsAttention, quota, usage, now }: {
  id: string
  name: string
  connected: boolean
  needsAttention: boolean
  quota: ProviderQuota | null
  usage: readonly ModelUsage[]
  now: number
}) {
  const limit = connected && !needsAttention ? quotaAttention(quota) : null
  const state = !connected ? 'Not connected' : needsAttention ? 'Needs attention' : limit ? limit.state : 'Healthy'
  const tone = !connected ? 'muted' : needsAttention ? 'danger' : limit?.tone === 'pill-danger' ? 'danger' : limit ? 'warn' : 'ok'
  return (
    <article className="provider-card" data-provider-card={id} aria-label={`${name}: ${state}`}>
      <header className="provider-card-header">
        <span className={`provider-card-dot provider-card-dot--${tone}`} aria-hidden="true" />
        <a className="provider-card-name" href="#credentials">{name}</a>
        <span className="provider-card-meta">
          {!connected || needsAttention || !quota
            ? state
            : <time dateTime={quota.observedAt}>{asOfText(quota, now)}</time>}
        </span>
      </header>
      {!connected ? <p className="provider-card-empty">Not connected</p>
        : quota && quota.windows.length > 0 ? <QuotaWindowRows quota={quota} now={now} />
        : <p className="provider-card-empty">{quota ? state : 'No quota data yet'}</p>}
      {usage.length > 0 && (
        <footer className="provider-card-usage" role="group" aria-label={`${name} 24h usage`}>
          {usage.slice(0, MODELS_PER_CARD).map(m => <ModelLine key={m.model} m={m} />)}
          {usage.length > MODELS_PER_CARD && <a className="provider-card-more" href="#usage">+{usage.length - MODELS_PER_CARD} more</a>}
        </footer>
      )}
    </article>
  )
}

/**
 * The Agents page's AI provider cards (#728): one per provider's default login and one per
 * connected named login (#820), each with its sign-in state, what is left of each quota window,
 * and (with usage collection on) the last 24 hours of usage by model of the agents on it.
 */
export default function ProviderSummaryCards({ status, refresh, quotas = [], agents = {} }: {
  status: SetupStatus | null
  refresh: readonly ProviderRefreshOutcome[]
  quotas?: readonly ProviderQuota[]
  /** The fleet's agents, for the credential profile each one runs on. */
  agents?: Readonly<Record<string, AgentState>>
}) {
  const usage = useUsage24h(status?.usageEnabled === true)
  if (!status) return null
  const now = Date.now()
  const health = providerHealth(status, refresh)
  const profiles = profileHealth(status, refresh).filter(p => p.connected)
  const summary = usage
    ? aggregateModelUsage(usage.input, usage.output, agent => agents[agent]?.credentialProfile ?? null)
    : null
  const models = summary?.models.filter(m => m.inputTokens !== null || m.outputTokens !== null) ?? []
  const shown = (m: ModelUsage) => m.profile
    ? profiles.some(p => p.provider === m.provider && p.profile === m.profile)
    : health.some(p => p.id === m.provider)
  const others = models.filter(m => !shown(m))

  return (
    <section className="provider-summary" aria-label="AI providers">
      <div className="provider-summary-grid">
        {health.map(p => (
          <ProviderCard key={p.id} id={p.id} name={p.label.split(' (')[0]} connected={p.connected}
            needsAttention={p.needsAttention} quota={p.connected ? quotaOf(quotas, p.id) : null}
            usage={models.filter(m => m.provider === p.id && !m.profile)} now={now} />
        ))}
        {profiles.map(p => (
          <ProviderCard key={`${p.provider}/${p.profile}`} id={`${p.provider}/${p.profile}`}
            name={p.label.replace(/ \([^)]*\)/, '')} connected
            needsAttention={p.expired || p.refreshError !== null} quota={quotaOf(quotas, p.provider, p.profile)}
            usage={models.filter(m => m.provider === p.provider && m.profile === p.profile)} now={now} />
        ))}
      </div>
      {(others.length > 0 || summary?.partial) && (
        <div className="provider-summary-other" role="group" aria-label="Other 24h usage">
          {others.map(m => <ModelLine key={JSON.stringify([m.provider, m.profile, m.model])} m={m} showProvider />)}
          {summary?.partial && <span title="The usage responses omitted some agent groups">24h usage is partial</span>}
        </div>
      )}
    </section>
  )
}
