import { useEffect, useState } from 'react'
import { apiFetch } from '../utils'
import { aggregateModelUsage, DEFAULT_USAGE_FILTERS, formatValue, parseUsageSummary, usageQuery } from '../usage'

const tokenFormat = new Intl.NumberFormat(undefined, { notation: 'compact', maximumFractionDigits: 1 })
const compact = (value: bigint | null) => value === null ? '–' : tokenFormat.format(value)
const exact = (value: bigint | null) => formatValue(value?.toString() ?? null, 'output_tokens')
const LIMIT = 5

/** Mounted only on Agents, and only while collection is explicitly enabled. */
export default function ModelUsageStrip() {
  const [summary, setSummary] = useState<ReturnType<typeof aggregateModelUsage> | null>(null)

  useEffect(() => {
    const abort = new AbortController()
    const now = new Date()
    const load = async (metric: 'input_tokens' | 'output_tokens') => {
      const query = usageQuery({ ...DEFAULT_USAGE_FILTERS, metric }, now)
      const response = await apiFetch(`/api/usage?${query}`, { signal: abort.signal })
      const result = response.ok ? parseUsageSummary(await response.json()) : null
      return result?.metric === metric ? result : null
    }
    Promise.all([load('input_tokens'), load('output_tokens')])
      .then(([input, output]) => {
        if (!abort.signal.aborted && input && output) setSummary(aggregateModelUsage(input, output))
      })
      .catch(() => { /* An unavailable summary should not interrupt Agents. */ })
    return () => abort.abort()
  }, [])

  const models = summary?.models.filter(m => m.inputTokens !== null || m.outputTokens !== null) ?? []
  if (!models.length) return null

  return (
    <section className="model-usage-strip" aria-label="24h Usage by model">
      <a href="#usage">24h Usage by model</a>
      {models.slice(0, LIMIT).map(m => (
        <span className="pill" key={JSON.stringify([m.provider, m.model])}
          title={`${m.provider} / ${m.model}: ${exact(m.inputTokens)} in · ${exact(m.outputTokens)} out${m.incomplete ? ' (subtotal: some eligible turns were not measured)' : ''}`}>
          {m.model}: {compact(m.inputTokens)} in · {compact(m.outputTokens)} out · {m.turns} {m.turns === 1 ? 'turn' : 'turns'}{m.incomplete ? ' · subtotal' : ''}
        </span>
      ))}
      {models.length > LIMIT && <span>+{models.length - LIMIT} more</span>}
      {summary?.partial && <span title="The usage responses omitted some agent groups">partial</span>}
    </section>
  )
}
