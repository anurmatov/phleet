import { useId, useMemo, useState } from 'react'
import type { FormEvent, KeyboardEvent } from 'react'
import { useUsage } from '../hooks/useUsage'
import {
  DEFAULT_USAGE_FILTERS, USAGE_METRICS, USAGE_PRESETS, allMatchingUsage, chartSeries, coverageState, coverageText,
  formatValue, groupKey, metricLabel, turnDetails, utcHourLabel, usageAxisTicks, valueLabel,
} from '../usage'
import type { UsageFailure, UsageFilters, UsageGroup, UsageMetric, UsagePreset, UsageSummary, UsageTopTurn } from '../usage'

const FAILURE_TEXT: Record<UsageFailure, string> = {
  disabled: 'Usage collection is off on this deployment.',
  not_configured: 'Usage collection is on but not configured: the receiver address or its token is missing or invalid.',
  unavailable: 'Usage data is unavailable right now.',
}

const time = (d: Date) => d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' })

/**
 * Per agent, model and provider token use and reported cost, by UTC hour. Recorded turns only:
 * a value is what providers reported for turns the feed stored, not a bill.
 */
export default function UsageView() {
  const [filters, setFilters] = useState<UsageFilters>(DEFAULT_USAGE_FILTERS)
  const [draft, setDraft] = useState({ agent: '', provider: '', model: '' })
  const [selected, setSelected] = useState<string | null>(null)
  const { state, reload } = useUsage(filters)
  const { data, failure, loading, fetchedAt } = state

  const groups = useMemo(() => data?.groups ?? [], [data])
  const individual = groups.find(g => groupKey(g) === selected) ?? (groups.length === 1 ? groups[0] : null)
  const all = useMemo(() => data && data.groups.length > 1 ? allMatchingUsage(data) : null, [data])
  const current = individual ?? all

  const applyFilters = (e: FormEvent) => {
    e.preventDefault()
    setFilters(f => ({ ...f, agent: draft.agent.trim(), provider: draft.provider.trim(), model: draft.model.trim() }))
  }

  return (
    <div className="view-page usage-view">
      <div className="view-page-header">
        <h1 className="view-page-title">
          Usage
          {data && <span className="section-count">{data.matched_groups} group{data.matched_groups === 1 ? '' : 's'}</span>}
        </h1>
        <button className="view-page-action" onClick={reload} disabled={loading}>Refresh</button>
      </div>

      <p className="usage-note">
        Recorded turns only · best-effort · provider-reported estimate, not a bill. Reset turns are left out of every subtotal.
      </p>

      <div className="usage-controls">
        <div className="usage-presets" role="group" aria-label="Time range">
          {USAGE_PRESETS.map(p => (
            <button
              key={p.id}
              type="button"
              className={`usage-preset${filters.preset === p.id ? ' active' : ''}`}
              aria-pressed={filters.preset === p.id}
              onClick={() => setFilters(f => ({ ...f, preset: p.id as UsagePreset }))}
            >
              {p.label}
            </button>
          ))}
        </div>
        <label className="usage-field">
          <span>Metric</span>
          <select
            value={filters.metric}
            onChange={e => setFilters(f => ({ ...f, metric: e.target.value as UsageMetric }))}
          >
            {USAGE_METRICS.map(m => <option key={m.id} value={m.id}>{m.label}</option>)}
          </select>
        </label>
        <form className="usage-filters" onSubmit={applyFilters} aria-label="Exact filters">
          {(['agent', 'provider', 'model'] as const).map(key => (
            <label key={key} className="usage-field">
              <span>{key[0].toUpperCase() + key.slice(1)}</span>
              <input
                type="text"
                value={draft[key]}
                placeholder="any"
                maxLength={key === 'model' ? 128 : key === 'provider' ? 32 : 64}
                onChange={e => setDraft(d => ({ ...d, [key]: e.target.value }))}
              />
            </label>
          ))}
          <button type="submit" className="view-page-action">Apply</button>
        </form>
      </div>

      <UsageStatus failure={failure} data={data} fetchedAt={fetchedAt} loading={loading} onRetry={reload} />

      {data && data.groups.length > 0 && current && (
        <>
          {all && (
            <button type="button" className={`usage-preset usage-all${!individual ? ' active' : ''}`}
              aria-pressed={!individual} onClick={() => setSelected(null)}>All matching</button>
          )}
          <UsageChart key={`${data.from}/${data.to}/${data.metric}/${individual ? groupKey(individual) : 'all'}`}
            summary={data} group={current} aggregate={!individual} />
          {individual?.top_turns !== undefined && (
            <TopTurns group={individual} turns={individual.top_turns} metric={data.metric} />
          )}
          <UsageTable summary={data} current={individual} onSelect={g => setSelected(groupKey(g))} />
          {data.truncated && (
            <p className="usage-note">
              Showing the top {data.groups_shown} of {data.matched_groups} groups. Narrow the filters to see the others.
            </p>
          )}
        </>
      )}
    </div>
  )
}

function UsageStatus({ failure, data, fetchedAt, loading, onRetry }: {
  failure: UsageFailure | null
  data: UsageSummary | null
  fetchedAt: Date | null
  loading: boolean
  onRetry: () => void
}) {
  if (failure && data && fetchedAt) {
    return (
      <div className="usage-stale" role="status">
        <span>{FAILURE_TEXT[failure]} Showing the last answer, fetched at {time(fetchedAt)} ({metricLabel(data.metric)}).</span>
        <button type="button" className="view-page-action" onClick={onRetry}>Retry</button>
      </div>
    )
  }
  if (failure) {
    return (
      <div className={`view-empty usage-failure usage-failure--${failure}`} role="status">
        <span>{FAILURE_TEXT[failure]}</span>
        {failure === 'unavailable' && <button type="button" className="view-page-action" onClick={onRetry}>Retry</button>}
      </div>
    )
  }
  if (!data) return loading ? <div className="view-empty">Loading…</div> : null
  if (data.groups.length === 0) return <div className="view-empty">No recorded turns in this range.</div>
  return fetchedAt ? <p className="usage-updated">{loading ? 'Refreshing…' : `Updated ${time(fetchedAt)}`}</p> : null
}

const WIDTH = 720
const HEIGHT = 200
const PAD = 10
const BASE = HEIGHT - PAD
const axisFormat = new Intl.NumberFormat(undefined, { notation: 'compact', maximumSignificantDigits: 3 })

function UsageChart({ summary, group, aggregate }: { summary: UsageSummary; group: UsageGroup; aggregate: boolean }) {
  const series = useMemo(() => chartSeries(group, summary.from, summary.to), [group, summary.from, summary.to])
  const [hovered, setHovered] = useState<number | null>(null)
  const [focused, setFocused] = useState<number | null>(null)
  const gradient = useId()
  const state = coverageState(group)
  const ticks = usageAxisTicks(series.max)
  const x = (i: number) => series.slots <= 1 ? WIDTH / 2 : PAD + i / (series.slots - 1) * (WIDTH - 2 * PAD)
  const y = (v: number) => BASE - (v / ticks[2]) * (BASE - PAD)
  const title = aggregate ? 'All matching' : `${group.agent} · ${group.provider} · ${group.model}`
  const known = series.points.filter(p => p.value !== null).length
  const active = series.points[hovered ?? focused ?? -1]
  const move = (e: KeyboardEvent<HTMLDivElement>) => {
    if (!['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(e.key) || e.altKey || e.ctrlKey || e.metaKey) return
    e.preventDefault()
    setHovered(null)
    setFocused(index => e.key === 'Home' ? 0 : e.key === 'End' ? series.slots - 1
      : Math.max(0, Math.min(series.slots - 1, (index ?? 0) + (e.key === 'ArrowRight' ? 1 : -1))))
  }

  return (
    <section className="card usage-chart" aria-label="Hourly chart">
      <div className="usage-chart-head">
        <h2 className="usage-chart-title">{title}</h2>
        <span className="usage-chart-value" title={group.reported_value ?? 'not reported'}>
          {valueLabel(group, summary.metric)}{aggregate && summary.truncated ? ' · returned groups only' : ''}
        </span>
      </div>
      <p className="usage-chart-meta">{metricLabel(summary.metric)} by UTC hour · {coverageText(group)}</p>
      {!known ? (
        <div className="usage-chart-empty">
          {state === 'reset_only'
            ? 'Only reset turns in this range: they are excluded from totals.'
            : 'The provider did not report this metric for these turns.'}
        </div>
      ) : (
        <div className="usage-chart-inspector" tabIndex={0} role="group" aria-label="Inspect hourly buckets with the arrow keys"
          onFocus={() => setFocused(series.points.findIndex(p => p.value !== null))}
          onBlur={() => setFocused(null)} onKeyDown={move}>
          <div className="usage-chart-plot">
            <div className="usage-chart-ticks" aria-hidden="true">
              {ticks.slice().reverse().map(t => <span key={t}>{summary.metric === 'cost_usd' ? '$' : ''}{axisFormat.format(t)}</span>)}
            </div>
            <svg
              className="usage-chart-svg"
              viewBox={`0 0 ${WIDTH} ${HEIGHT}`}
              preserveAspectRatio="none"
              role="img"
              aria-label={`${metricLabel(summary.metric)} for ${title}: ${known} of ${series.slots} hours have a reported value; peak ${formatValue(series.maxRaw, summary.metric)}.`}
              onPointerMove={e => {
                const rect = e.currentTarget.getBoundingClientRect()
                const plotX = (e.clientX - rect.left) / rect.width * WIDTH
                const index = Math.round((plotX - PAD) / (WIDTH - 2 * PAD) * (series.slots - 1))
                setHovered(Math.max(0, Math.min(series.slots - 1, index)))
              }}
              onPointerLeave={() => setHovered(null)}
            >
              <defs>
                <linearGradient id={gradient} x1="0" x2="0" y1="0" y2="1" gradientUnits="objectBoundingBox">
                  <stop className="usage-chart-fill-start" offset="0%" />
                  <stop className="usage-chart-fill-end" offset="100%" />
                </linearGradient>
              </defs>
              {ticks.map(t => <line key={t} className="usage-chart-grid" x1={PAD} x2={WIDTH - PAD} y1={y(t)} y2={y(t)} />)}
              {series.segments.filter(seg => seg.length > 1).map(seg => {
                const points = seg.map(p => `${x(p.index)},${y(p.value!)}`).join(' ')
                return (
                  <g key={seg[0].index}>
                    <polygon fill={`url(#${gradient})`} points={`${x(seg[0].index)},${BASE} ${points} ${x(seg[seg.length - 1].index)},${BASE}`} />
                    <polyline className="usage-chart-line" points={points} />
                  </g>
                )
              })}
              {series.points.filter(p => p.value !== null).map(p => (
                <circle key={p.index} className="usage-chart-dot" cx={x(p.index)} cy={y(p.value!)} r={3} />
              ))}
              {active && (
                <g>
                  <line className="usage-chart-crosshair" x1={x(active.index)} x2={x(active.index)} y1={PAD} y2={BASE} />
                  {active.value !== null && <circle className="usage-chart-active-dot" cx={x(active.index)} cy={y(active.value)} r={5} />}
                </g>
              )}
            </svg>
          </div>
          <div className="usage-chart-tooltip" role="status">
            {active ? (
              <>
                <time dateTime={active.start}>
                  {new Date(active.start).toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' })} local
                  {' · '}{active.start.slice(0, 16).replace('T', ' ')} UTC
                </time>
                <strong>{active.raw === null ? 'Not reported' : formatValue(active.raw, summary.metric)}
                  {active.raw !== null && active.bucket && coverageState(active.bucket) === 'partial' ? ' (subtotal)' : ''}</strong>
                <span>{active.bucket?.measured_turns ?? 0}/{active.bucket?.eligible_turns ?? 0} turns measured
                  {active.bucket?.reset_excluded ? ` · ${active.bucket.reset_excluded} reset, excluded` : ''}</span>
              </>
            ) : <span>Hover or use the arrow keys to inspect an hour.</span>}
          </div>
        </div>
      )}
      <div className="usage-chart-scale">
        <span>{utcHourLabel(summary.from)}</span>
        <span>peak {formatValue(series.maxRaw, summary.metric)}</span>
        <span>{utcHourLabel(summary.to)}</span>
      </div>
    </section>
  )
}

function TopTurns({ group, turns, metric }: { group: UsageGroup; turns: UsageTopTurn[]; metric: string }) {
  const heading = useId()
  return (
    <section className="card usage-chart" aria-labelledby={heading}>
      <h2 id={heading} className="usage-chart-title">Top 5 turns by {metricLabel(metric).toLowerCase()}</h2>
      <p className="usage-chart-meta">{group.agent} · {group.provider} · {group.model}</p>
      {turns.length === 0 ? (
        <p className="usage-chart-meta">No individual turns reported for this metric in this range.</p>
      ) : (
        <div className="table-scroll">
          <table className="data-table data-table-stack">
            <thead>
              <tr>
                <th scope="col">Rank</th>
                <th scope="col">Started (local)</th>
                <th scope="col">Reported</th>
                <th scope="col">Details</th>
                <th scope="col">Turn or workflow</th>
              </tr>
            </thead>
            <tbody>
              {turns.slice(0, 5).map((turn, index) => {
                const started = new Date(turn.turn_started_at)
                return (
                  <tr key={turn.turn_id}>
                    <td data-label="Rank">#{index + 1}</td>
                    <td data-label="Started (local)">
                      <time dateTime={turn.turn_started_at} title={started.toUTCString()}>
                        {started.toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' })}
                      </time>
                    </td>
                    <td data-label="Reported" className="usage-value">{formatValue(turn.reported_value, metric)}</td>
                    <td data-label="Details">{turnDetails(turn)}</td>
                    <td data-label="Turn or workflow">
                      {turn.workflow_id ? (
                        <a className="usage-turn-link" href={`#workflows/${encodeURIComponent(turn.workflow_id)}`}>{turn.workflow_id}</a>
                      ) : (
                        <code className="usage-turn-id" title={turn.turn_id}>{turn.turn_id.slice(0, 12)}</code>
                      )}
                    </td>
                  </tr>
                )
              })}
            </tbody>
          </table>
        </div>
      )}
    </section>
  )
}

function UsageTable({ summary, current, onSelect }: {
  summary: UsageSummary
  current: UsageGroup | null
  onSelect: (g: UsageGroup) => void
}) {
  const move = (e: KeyboardEvent<HTMLTableSectionElement>) => {
    if (e.key !== 'ArrowDown' && e.key !== 'ArrowUp') return
    const buttons = Array.from(e.currentTarget.querySelectorAll<HTMLButtonElement>('button[data-group]'))
    const at = buttons.indexOf(document.activeElement as HTMLButtonElement)
    if (at === -1) return
    const next = buttons[at + (e.key === 'ArrowDown' ? 1 : -1)]
    if (!next) return
    e.preventDefault()
    next.focus()
    next.click()
  }

  return (
    <div className="table-scroll">
      <table className="data-table data-table-stack usage-table">
        <caption className="usage-table-caption">Top groups by reported {metricLabel(summary.metric).toLowerCase()}</caption>
        <thead>
          <tr>
            <th scope="col">Agent</th>
            <th scope="col">Provider</th>
            <th scope="col">Model</th>
            <th scope="col">Reported</th>
            <th scope="col">Coverage</th>
          </tr>
        </thead>
        <tbody onKeyDown={move}>
          {summary.groups.map(g => {
            const isCurrent = current !== null && groupKey(g) === groupKey(current)
            return (
              <tr key={groupKey(g)} className={isCurrent ? 'usage-row selected' : 'usage-row'} onClick={() => onSelect(g)}>
                <td data-label="Agent">
                  <button type="button" className="usage-select" data-group aria-pressed={isCurrent} onClick={e => { e.stopPropagation(); onSelect(g) }}>
                    {g.agent}
                  </button>
                </td>
                <td data-label="Provider">{g.provider}</td>
                <td data-label="Model">{g.model}</td>
                <td data-label="Reported" className={`usage-value usage-value--${coverageState(g)}`} title={g.reported_value ?? 'not reported'}>
                  {valueLabel(g, summary.metric)}
                </td>
                <td data-label="Coverage">{coverageText(g)}</td>
              </tr>
            )
          })}
        </tbody>
      </table>
    </div>
  )
}
