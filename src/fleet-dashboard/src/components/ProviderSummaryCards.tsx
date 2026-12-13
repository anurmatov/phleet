import { useEffect, useState } from 'react'
import { apiFetch } from '../utils'
import type { SetupStatus } from '../setupWizard'
import { providerHealth, type ProviderRefreshOutcome } from '../providerHealth'
import { asOfText, quotaAttention, quotaOf, type ProviderQuota } from '../providerQuota'
import { aggregateModelUsage, DEFAULT_USAGE_FILTERS, formatValue, parseUsageSummary, usageQuery, type ModelUsage } from '../usage'
import QuotaWindowRows from './QuotaWindowRows'

const tokenFormat = new Intl.NumberFormat(undefined, { notation: 'compact', maximumFractionDigits: 1 })
const compact = (value: bigint | null) => value === null ? '–' : tokenFormat.format(value)
const exact = (value: bigint | null) => formatValue(value?.toString() ?? null, 'output_tokens')
const MODELS_PER_CARD = 3

/** The last 24 hours of usage by model (#724), read only while collection is enabled. */
function useModelUsage24h(enabled: boolean) {
  const [summary, setSummary] = useState<ReturnType<typeof aggregateModelUsage> | null>(null)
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
        if (!abort.signal.aborted && input && output) setSummary(aggregateModelUsage(input, output))
      })
      .catch(() => { /* An unavailable summary should not interrupt Agents. */ })
    return () => abort.abort()
  }, [enabled])
  return enabled ? summary : null
}

function ModelLine({ m, showProvider = false }: { m: ModelUsage; showProvider?: boolean }) {
  const name = showProvider ? `${m.provider} / ${m.model}` : m.model
  return (
    <a className="provider-card-model" href="#usage"
      title={`${m.provider} / ${m.model}: ${exact(m.inputTokens)} in · ${exact(m.outputTokens)} out${m.incomplete ? ' (subtotal: some eligible turns were not measured)' : ''}`}>
      <span className="provider-card-model-name">{name}</span>
      <span className="provider-card-model-figures">
        {compact(m.inputTokens)} / {compact(m.outputTokens)} · {m.turns} {m.turns === 1 ? 'turn' : 'turns'}{m.incomplete ? ' · subtotal' : ''}
      </span>
    </a>
  )
}

/**
 * The Agents page's three AI provider cards (#728): sign-in state, what is left of each quota
 * window, and (with usage collection on) the last 24 hours of usage by model.
 */
export default function ProviderSummaryCards({ status, refresh, quotas = [] }: {
  status: SetupStatus | null
  refresh: readonly ProviderRefreshOutcome[]
  quotas?: readonly ProviderQuota[]
}) {
  const usage = useModelUsage24h(status?.usageEnabled === true)
  if (!status) return null
  const now = Date.now()
  const health = providerHealth(status, refresh)
  const models = usage?.models.filter(m => m.inputTokens !== null || m.outputTokens !== null) ?? []
  const others = models.filter(m => !health.some(p => p.id === m.provider))

  return (
    <section className="provider-summary" aria-label="AI providers">
      <div className="provider-summary-grid">
        {health.map(p => {
          const name = p.label.split(' (')[0]
          const quota = p.connected ? quotaOf(quotas, p.id) : null
          const limit = p.connected && !p.needsAttention ? quotaAttention(quota) : null
          const state = !p.connected ? 'Not connected' : p.needsAttention ? 'Needs attention' : limit ? limit.state : 'Healthy'
          const tone = !p.connected ? 'muted' : p.needsAttention ? 'danger' : limit?.tone === 'pill-danger' ? 'danger' : limit ? 'warn' : 'ok'
          const own = models.filter(m => m.provider === p.id)
          return (
            <article className="provider-card" key={p.id} aria-label={`${name}: ${state}`}>
              <header className="provider-card-header">
                <span className={`provider-card-dot provider-card-dot--${tone}`} aria-hidden="true" />
                <a className="provider-card-name" href="#credentials">{name}</a>
                <span className="provider-card-meta">
                  {!p.connected || p.needsAttention || !quota
                    ? state
                    : <time dateTime={quota.observedAt}>{asOfText(quota, now)}</time>}
                </span>
              </header>
              {!p.connected ? <p className="provider-card-empty">Not connected</p>
                : quota && quota.windows.length > 0 ? <QuotaWindowRows quota={quota} now={now} />
                : <p className="provider-card-empty">{quota ? state : 'No quota data yet'}</p>}
              {own.length > 0 && (
                <footer className="provider-card-usage" role="group" aria-label={`${name} 24h usage`}>
                  {own.slice(0, MODELS_PER_CARD).map(m => <ModelLine key={m.model} m={m} />)}
                  {own.length > MODELS_PER_CARD && <a className="provider-card-more" href="#usage">+{own.length - MODELS_PER_CARD} more</a>}
                </footer>
              )}
            </article>
          )
        })}
      </div>
      {(others.length > 0 || usage?.partial) && (
        <div className="provider-summary-other" role="group" aria-label="Other 24h usage">
          {others.map(m => <ModelLine key={JSON.stringify([m.provider, m.model])} m={m} showProvider />)}
          {usage?.partial && <span title="The usage responses omitted some agent groups">24h usage is partial</span>}
        </div>
      )}
    </section>
  )
}
