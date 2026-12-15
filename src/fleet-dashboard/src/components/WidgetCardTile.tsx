import { canRefresh, updatedAgo, type WidgetCard } from '../widgets'
import Icon from './Icon'

/** A thin bar for a 0–1 value. */
function Bar({ value }: { value: number }) {
  return (
    <div className="widget-bar" role="meter" aria-valuemin={0} aria-valuemax={1} aria-valuenow={value}>
      <div className="widget-bar-fill" style={{ width: `${Math.round(Math.min(1, Math.max(0, value)) * 100)}%` }} />
    </div>
  )
}

/**
 * One declarative widget card (#771): a metric, a list or a progress bar, as the iOS widgets show it.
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

      {card.layout === 'metric' && (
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
      {(payload.rows?.length ?? 0) > 0 && (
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
