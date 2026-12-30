import {
  SPARK, canRefresh, segmentShares, sparklinePath, updatedAgo,
  type WidgetCard, type WidgetRow, type WidgetSegment, type WidgetTable,
} from '../widgets'
import Icon from './Icon'

/** A thin bar for a 0–1 value. */
function Bar({ value }: { value: number }) {
  return (
    <div className="widget-bar" role="meter" aria-valuemin={0} aria-valuemax={1} aria-valuenow={value}>
      <div className="widget-bar-fill" style={{ width: `${Math.round(Math.min(1, Math.max(0, value)) * 100)}%` }} />
    </div>
  )
}

const MARKS: Record<string, string> = { good: '✓', warn: '!', bad: '✕' }

/** A row's tone as a shape and a word, so colour is not the only cue. Nothing for a neutral row. */
function ToneMark({ tone = 'neutral' }: { tone?: string }) {
  return MARKS[tone] ? <span className={`widget-mark widget-mark-${tone}`} role="img" aria-label={tone}>{MARKS[tone]}</span> : null
}

function Sparkline({ values, tone }: { values: number[]; tone?: string }) {
  const line = sparklinePath(values)
  return (
    <svg className={`widget-spark${tone ? ` widget-spark-${tone}` : ''}`} viewBox={`0 0 ${SPARK.width} ${SPARK.height}`}
      preserveAspectRatio="none" role="img"
      aria-label={`Trend of ${values.length} values, lowest ${Math.min(...values)}, highest ${Math.max(...values)}`}>
      <path className="widget-spark-area" d={`${line} L${SPARK.width} ${SPARK.height} L0 ${SPARK.height} Z`} />
      <path className="widget-spark-line" d={line} />
    </svg>
  )
}

/** One bar split by share; the legend says in words what the bar shows. */
function Segments({ segments }: { segments: WidgetSegment[] }) {
  const shares = segmentShares(segments)
  return (
    <div className="widget-segments">
      <div className="widget-segment-bar" aria-hidden="true">
        {shares.map((s, index) => <span key={index} className={`widget-accent-${s.accent}`} style={{ width: `${s.width}%` }} />)}
      </div>
      <ul className="widget-legend">
        {shares.map((s, index) => (
          <li key={index} className={`widget-accent-${s.accent}`}>
            <span className="widget-legend-label">{s.label}</span><span className="widget-legend-share">{s.text}</span>
          </li>
        ))}
      </ul>
    </div>
  )
}

function Cells({ rows }: { rows: WidgetRow[] }) {
  return (
    <ul className="widget-cells">
      {rows.map((row, index) => (
        <li key={index} className={`widget-cell widget-tone-${row.tone ?? 'neutral'}`}>
          <span className="widget-row-label"><ToneMark tone={row.tone} />{row.label}</span>
          {row.value && <span className="widget-row-value">{row.value}</span>}
          {row.progress != null && <Bar value={row.progress} />}
        </li>
      ))}
    </ul>
  )
}

function Table({ table }: { table: WidgetTable }) {
  const align = (column: number) => `widget-align-${table.columns[column]?.align ?? 'left'}`
  return (
    <table className="widget-table">
      <thead>
        <tr>{table.columns.map((column, i) => <th key={i} scope="col" className={align(i)}>{column.label}</th>)}</tr>
      </thead>
      <tbody>
        {table.rows.map((row, index) => (
          <tr key={index} className={`widget-tone-${row.tone ?? 'neutral'}`}>
            {row.cells.map((cell, i) => (
              <td key={i} className={i === 0 ? align(i) : `widget-row-value ${align(i)}`}>
                {i === 0 && <ToneMark tone={row.tone} />}{cell}
              </td>
            ))}
          </tr>
        ))}
      </tbody>
    </table>
  )
}

/**
 * One declarative widget card (#771): a metric, a list, a progress bar, a status grid or a table (#992).
 * Any of them may add a trend line and a bar split by share. All text is shown as plain text.
 * Refresh is offered when the card can be refreshed and the page passes <code>onRefresh</code>.
 */
export default function WidgetCardTile({ card, onRefresh, refreshing = false, note }: {
  card: WidgetCard
  onRefresh?: () => void
  refreshing?: boolean
  /** One line under the card: what the last refresh answered. */
  note?: string | null
}) {
  const { payload } = card
  const table = card.layout === 'table' ? payload.table : undefined
  const hasHeadline = card.layout === 'metric' || ((card.layout === 'grid' || card.layout === 'table') && !!payload.value)
  return (
    <div className={`widget-tile widget-accent-${card.accent}`} data-widget={card.id}>
      <div className="widget-tile-head">
        <div className="widget-tile-titles">
          <span className="widget-tile-title">{card.title}</span>
          {card.subtitle && <span className="widget-tile-subtitle">{card.subtitle}</span>}
        </div>
        {onRefresh && canRefresh(card) && (
          <button className="icon-btn icon-btn-s widget-refresh" title="Refresh now" aria-label={`Refresh ${card.title}`}
            disabled={refreshing} onClick={onRefresh}>
            <Icon name="refresh" size={14} />
          </button>
        )}
      </div>

      {hasHeadline && (
        <div className="widget-metric">
          <span className="widget-value">{payload.value ?? '—'}</span>
          {payload.delta && <span className="widget-delta">{payload.delta}</span>}
        </div>
      )}
      {card.layout === 'progress' && (
        <div className="widget-progress">
          {payload.value && <span className="widget-value">{payload.value}</span>}
          <Bar value={payload.progress ?? 0} />
        </div>
      )}
      {payload.sparkline && <Sparkline values={payload.sparkline} tone={payload.sparklineTone} />}
      {payload.segments && <Segments segments={payload.segments} />}
      {table && <Table table={table} />}
      {card.layout === 'grid' && <Cells rows={payload.rows ?? []} />}
      {card.layout !== 'grid' && !table && (payload.rows?.length ?? 0) > 0 && (
        <ul className="widget-rows">
          {payload.rows!.map((row, index) => (
            <li key={`${row.label}-${index}`} className={`widget-row widget-tone-${row.tone ?? 'neutral'}`}>
              <span className="widget-row-label">{row.label}</span>
              {row.value && <span className="widget-row-value">{row.value}</span>}
              {row.progress != null && <Bar value={row.progress} />}
            </li>
          ))}
        </ul>
      )}

      <div className="widget-tile-foot" title={new Date(card.updatedAt).toLocaleString()}>
        {refreshing ? 'Refreshing…' : `Updated ${updatedAgo(card.updatedAt)}`}
      </div>
      {note && <div className="widget-tile-note" role="status">{note}</div>}
    </div>
  )
}
