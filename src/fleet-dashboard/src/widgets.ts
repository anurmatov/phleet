// Declarative widget cards (#770) as the dashboard shows and edits them (#771): the pinned strip on
// Agents and the Widgets page. Kept free of JSX and `import.meta.env` so `node --test` can run it.

export const PROVIDER_QUOTAS_ID = 'provider-quotas'

export interface WidgetRow { label: string; value?: string | null; progress?: number | null; tone?: string }
export interface WidgetSegment { label: string; value: number; accent?: string | null }
export interface WidgetTable { columns: { label: string; align?: string }[]; rows: { cells: string[]; tone?: string }[] }
export interface WidgetPayload {
  value?: string | null; delta?: string | null; progress?: number | null; rows?: WidgetRow[] | null
  /** The rest is #992, and absent when unused. */
  sparkline?: number[]; sparklineTone?: string; segments?: WidgetSegment[]; table?: WidgetTable
}

export interface WidgetCard {
  id: string
  title: string
  subtitle?: string | null
  accent: string
  icon?: string | null
  layout: 'metric' | 'list' | 'progress' | 'grid' | 'table' | string
  readOnly: boolean
  createdByAgent: string
  updatedAt: string
  payload: WidgetPayload
  /** Absent from an orchestrator older than #771. */
  pinnedOnDashboard?: boolean
  dashboardOrder?: number
  refreshPrompt?: string | null
  refreshAgent?: string | null
}

export const ACCENTS = ['blue', 'green', 'amber', 'red', 'purple', 'neutral'] as const
export const LAYOUTS = ['metric', 'list', 'progress', 'grid', 'table'] as const

// ── Drawing (#992) ───────────────────────────────────────────────────────────

export const SPARK = { width: 100, height: 24, pad: 2 }

/** The trend line, scaled to its own lowest and highest value; equal values lie at mid-height. */
export function sparklinePath(values: readonly number[]): string {
  const min = Math.min(...values)
  const span = Math.max(...values) - min
  return values.map((value, i) => {
    const x = (i / (values.length - 1)) * SPARK.width
    const up = span === 0 ? 0.5 : (value - min) / span
    const y = SPARK.height - SPARK.pad - up * (SPARK.height - 2 * SPARK.pad)
    return `${i === 0 ? 'M' : 'L'}${Number(x.toFixed(2))} ${Number(y.toFixed(2))}`
  }).join(' ')
}

const SEGMENT_ACCENTS = ['blue', 'purple', 'green', 'amber', 'neutral', 'red']

/**
 * Each segment's part of the whole, as a width in percent and as the legend says it. Segments without
 * a colour take the ones no other segment names, in order.
 */
export function segmentShares(segments: readonly WidgetSegment[]): { label: string; accent: string; width: number; text: string }[] {
  const sum = segments.reduce((total, segment) => total + segment.value, 0)
  const unnamed = SEGMENT_ACCENTS.filter(accent => !segments.some(segment => segment.accent === accent))
  const free = unnamed.length > 0 ? unnamed : SEGMENT_ACCENTS
  let taken = 0
  return segments.map(segment => {
    const percent = (segment.value / sum) * 100
    return {
      label: segment.label,
      accent: segment.accent ?? free[taken++ % free.length],
      width: Number(percent.toFixed(2)),
      text: percent < 1 ? '<1%' : `${Math.round(percent)}%`,
    }
  })
}

/** The stored cards pinned to the dashboard: by order, then the newest first. */
export function pinnedWidgets(cards: readonly WidgetCard[]): WidgetCard[] {
  return cards
    .filter(card => !card.readOnly && card.pinnedOnDashboard === true)
    .sort((a, b) => (a.dashboardOrder ?? 0) - (b.dashboardOrder ?? 0) || Date.parse(b.updatedAt) - Date.parse(a.updatedAt))
}

/** Whether Refresh is offered: the live built-in card, or a stored card that says how to refresh it. */
export function canRefresh(card: WidgetCard): boolean {
  return card.id === PROVIDER_QUOTAS_ID || (card.refreshPrompt ?? '').trim() !== ''
}

/** The create/edit form: every field as text the inputs hold. */
export interface WidgetForm {
  id: string
  title: string
  subtitle: string
  accent: string
  icon: string
  layout: string
  payloadJson: string
  refreshAgent: string
  refreshPrompt: string
  pinnedOnDashboard: boolean
  dashboardOrder: string
}

export function emptyWidgetForm(): WidgetForm {
  return {
    id: '', title: '', subtitle: '', accent: 'blue', icon: '', layout: 'metric',
    payloadJson: '{\n  "value": ""\n}', refreshAgent: '', refreshPrompt: '', pinnedOnDashboard: false, dashboardOrder: '0',
  }
}

export function widgetFormFor(card: WidgetCard): WidgetForm {
  return {
    id: card.id, title: card.title, subtitle: card.subtitle ?? '', accent: card.accent, icon: card.icon ?? '',
    layout: card.layout, payloadJson: JSON.stringify(card.payload, null, 2), refreshAgent: card.refreshAgent ?? '',
    refreshPrompt: card.refreshPrompt ?? '', pinnedOnDashboard: card.pinnedOnDashboard === true,
    dashboardOrder: String(card.dashboardOrder ?? 0),
  }
}

const SLUG = /^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$/

/**
 * The `PUT /api/widgets/{id}` body for a form, or what is wrong with it. Empty refresh fields are sent
 * as `""`, which the orchestrator reads as "clear".
 */
export function widgetSaveBody(form: WidgetForm): { ok: true; id: string; body: Record<string, unknown> } | { ok: false; error: string } {
  const id = form.id.trim()
  if (!SLUG.test(id)) return { ok: false, error: 'The ID is lowercase letters, digits and dashes, at most 64 characters.' }
  if (form.title.trim() === '') return { ok: false, error: 'Enter a title.' }
  let payload: unknown
  try { payload = JSON.parse(form.payloadJson) } catch { return { ok: false, error: 'The payload is not valid JSON.' } }
  if (payload === null || typeof payload !== 'object' || Array.isArray(payload))
    return { ok: false, error: 'The payload is a JSON object.' }
  const order = Number(form.dashboardOrder.trim() === '' ? '0' : form.dashboardOrder)
  if (!Number.isInteger(order)) return { ok: false, error: 'The order is a whole number.' }
  return {
    ok: true,
    id,
    body: {
      title: form.title.trim(),
      subtitle: form.subtitle.trim() || null,
      accent: form.accent,
      icon: form.icon.trim() || null,
      layout: form.layout,
      payload,
      pinnedOnDashboard: form.pinnedOnDashboard,
      dashboardOrder: order,
      refreshPrompt: form.refreshPrompt.trim(),
      refreshAgent: form.refreshAgent.trim(),
    },
  }
}

/** What a refresh answered, as one line. */
export function refreshOutcome(status: number, body: { targetAgent?: string; error?: string } | null, retryAfter: string | null): string {
  if (status === 200) return 'Updated.'
  if (status === 202) return `Asked ${body?.targetAgent ?? 'the agent'} to refresh it.`
  if (status === 429) return `Refreshed a moment ago. Try again in ${retryAfter ?? '60'}s.`
  if (status === 400 && body?.error === 'widget_refresh_prompt_missing') return 'This card has no refresh instruction.'
  if (status === 400 && body?.error === 'widget_refresh_agent_unavailable') return 'Its refresh agent is missing or disabled.'
  if (status === 503) return 'Refresh is unavailable: Temporal is not configured or did not answer.'
  if (status === 404) return 'This card no longer exists.'
  return body?.error ? `Refresh failed: ${body.error}` : 'Refresh failed.'
}

/** A card's age, as the tile shows it. */
export function updatedAgo(iso: string, now = Date.now()): string {
  const secs = Math.max(0, Math.floor((now - Date.parse(iso)) / 1000))
  if (!Number.isFinite(secs)) return ''
  if (secs < 60) return 'just now'
  const mins = Math.floor(secs / 60)
  if (mins < 60) return `${mins}m ago`
  const hours = Math.floor(mins / 60)
  if (hours < 24) return `${hours}h ago`
  return `${Math.floor(hours / 24)}d ago`
}

// ── Waiting for an accepted refresh (#787) ───────────────────────────────────

/** How often the cards are read again while a refresh is running. */
export const REFRESH_POLL_MS = 3000
/** How long one card is waited for before the page stops reading for it. */
export const REFRESH_POLL_LIMIT_MS = 90_000
export const REFRESH_STILL_RUNNING = 'Still refreshing in the background. Reload later to see the new values.'

/** A card whose refresh was accepted: its updatedAt then, and when the wait began. */
export interface PendingRefresh { baseline: string; startedAt: number }

/**
 * What a fresh read settles: a card whose updatedAt moved, or that is gone, is done; one waited for
 * longer than the limit has timed out. A failed read (<code>list</code> null) settles only timeouts.
 */
export function settleRefreshes(
  pending: Readonly<Record<string, PendingRefresh>>, list: readonly WidgetCard[] | null, now: number,
): { done: string[]; timedOut: string[] } {
  const done: string[] = []
  const timedOut: string[] = []
  for (const [id, wait] of Object.entries(pending)) {
    const card = list?.find(c => c.id === id)
    if (list && (!card || card.updatedAt !== wait.baseline)) done.push(id)
    else if (now - wait.startedAt >= REFRESH_POLL_LIMIT_MS) timedOut.push(id)
  }
  return { done, timedOut }
}
