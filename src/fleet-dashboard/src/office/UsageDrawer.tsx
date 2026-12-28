import { useState } from 'react'
import QuotaWindowRows from '../components/QuotaWindowRows'
import { useUsage } from '../hooks/useUsage'
import { asOfText, type ProviderQuota } from '../providerQuota'
import {
  DEFAULT_USAGE_FILTERS, USAGE_METRICS, USAGE_PRESETS, formatValue, groupKey, turnDetails, valueLabel,
  type UsageFilters, type UsageMetric,
} from '../usage'
import { topTurns, usageNote } from './usageBoard'

interface Props {
  quotas: readonly ProviderQuota[]
  refreshQuotas: () => void
  usage: ReturnType<typeof useUsage>
  close: () => void
  open: () => void
}

export default function UsageDrawer({ quotas, refreshQuotas, usage, close, open }: Props) {
  const [filters, setFilters] = useState(DEFAULT_USAGE_FILTERS)
  const { preset, metric } = filters
  const now = Date.now()
  return (
    <aside className="office-drawer office-usage" aria-label="Usage & Quotas">
      <button type="button" autoFocus aria-label="Close usage" className="office-close" onClick={close}>×</button>
      <strong>Usage &amp; Quotas</strong>
      <div className="office-actions">
        <button onClick={open}>Open Usage</button>
      </div>
      <h3>Provider Quotas</h3>
      {!quotas.length && <span>No quotas reported yet</span>}
      {quotas.map(q => (
        <div key={JSON.stringify([q.provider, q.profile])}>
          <b>{q.provider} {q.profile}</b> {q.status} · {asOfText(q, now)}
          <QuotaWindowRows quota={q} now={now} />
        </div>
      ))}
      <h3>Token Usage</h3>
      <div className="office-actions">
        {USAGE_PRESETS.map(({ id }) => <button key={id} aria-pressed={preset === id}
          onClick={() => setFilters({ ...filters, preset: id })}>{id}</button>)}
        <select aria-label="Usage metric" value={metric}
          onChange={e => setFilters({ ...filters, metric: e.target.value as UsageMetric })}>
          {USAGE_METRICS.map(m => <option key={m.id} value={m.id}>{m.label}</option>)}
        </select>
      </div>
      {preset === '24h' && metric === 'output_tokens'
        ? <Results usage={usage} refreshQuotas={refreshQuotas} />
        : <FilteredResults key={preset + metric} filters={filters} refreshQuotas={refreshQuotas} />}
    </aside>
  )
}

// Keep the wall on 24h output while browsing another metric or period.
function FilteredResults({ filters, refreshQuotas }: Pick<Props, 'refreshQuotas'> & { filters: UsageFilters }) {
  const usage = useUsage(filters)
  return <Results usage={usage} refreshQuotas={refreshQuotas} />
}

function Results({ usage: { state, reload }, refreshQuotas }: Pick<Props, 'usage' | 'refreshQuotas'>) {
  const note = usageNote(state)
  const data = state.data
  return <>
    <div className="office-actions">
      <button disabled={state.loading} onClick={() => { reload(); refreshQuotas() }}>Refresh</button>
      {note && <span role="status">{note}</span>}
    </div>
    {!note && data && data.groups.map(group => {
      const turns = topTurns(group)
      return (
        <details key={groupKey(group)}>
          <summary>{group.model} · {group.agent} · {group.provider} — {valueLabel(group, data.metric)}</summary>
          {!turns.length && <p>No individual turns reported.</p>}
          {turns.map(turn => <p key={turn.turn_id}>
            <b>{formatValue(turn.reported_value, data.metric)}</b> · {new Date(turn.turn_started_at).toLocaleString()}
            <br />{turnDetails(turn)}
            {turn.workflow_id && <> · <a href={'#workflows/' + encodeURIComponent(turn.workflow_id)}>{turn.workflow_id}</a></>}
          </p>)}
        </details>
      )
    })}
  </>
}
