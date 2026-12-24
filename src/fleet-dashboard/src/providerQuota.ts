// Provider rate-limit snapshots (#726, #728): what agents last saw of each cloud subscription's
// limits, on the Credentials AI Providers cards and the Agents provider summary cards. Kept free of JSX and
// `import.meta.env` so `node --test` can run it.

/** One limit window (`GET /api/setup/providers/quota`). `usedPercent` is 0–100. */
export interface ProviderQuotaWindow {
  kind: string
  usedPercent: number | null
  resetsAt: string | null
  /** A Codex spend limit (`individual_limit`, #820): amount used, its cap, and `credit` or `usd`. */
  used?: number | null
  limit?: number | null
  unit?: string | null
}

/** A provider's latest snapshot, as an agent reported it on its heartbeat. */
export interface ProviderQuota {
  provider: string
  status: 'ok' | 'warning' | 'limited' | string
  plan: string | null
  windows: ProviderQuotaWindow[]
  observedAt: string
  /** The named credential profile the reporting agent runs on (#817); absent for the default login. */
  profile?: string | null
}

export function quotaOf(quotas: readonly ProviderQuota[], provider: string, profile?: string | null): ProviderQuota | null {
  return quotas.find(q => q.provider === provider && (q.profile ?? null) === (profile ?? null)) ?? null
}

const WINDOW_LABELS: Record<string, string> = {
  five_hour: '5-hour',
  seven_day: 'Weekly',
  seven_day_opus: 'Weekly (Opus)',
  seven_day_sonnet: 'Weekly (Sonnet)',
  primary: 'Primary',
  secondary: 'Secondary',
  limit: 'Limit',
  individual_limit: 'Monthly credit limit',
}

export function windowLabel(kind: string, unit?: string | null): string {
  if (kind === 'individual_limit' && unit === 'usd') return 'Monthly spend limit'
  return WINDOW_LABELS[kind] ?? kind.replace(/_/g, ' ')
}

const credits = new Intl.NumberFormat('en-US', { maximumFractionDigits: 2 })
const dollars = new Intl.NumberFormat('en-US', { style: 'currency', currency: 'USD' })

/** A spend limit's amounts (#820): "1,250 of 5,000 credits", "$12.50 of $100.00"; '' when unknown. */
export function spendText(w: ProviderQuotaWindow): string {
  if (typeof w.used !== 'number' || typeof w.limit !== 'number') return ''
  return w.unit === 'usd'
    ? `${dollars.format(w.used)} of ${dollars.format(w.limit)}`
    : `${credits.format(w.used)} of ${credits.format(w.limit)} credits`
}

/** A short span: 45s, 12m, 3h 5m, 2d 4h. */
export function shortSpan(ms: number): string {
  const s = Math.max(0, Math.floor(ms / 1000))
  if (s < 60) return `${s}s`
  const m = Math.floor(s / 60)
  if (m < 60) return `${m}m`
  const h = Math.floor(m / 60)
  if (h < 24) return `${h}h ${m % 60}m`
  return `${Math.floor(h / 24)}d ${h % 24}h`
}

/** How old the snapshot is. It ages while no agent on the provider runs a turn. */
export function asOfText(q: ProviderQuota, now: number): string {
  return `as of ${shortSpan(now - Date.parse(q.observedAt))} ago`
}

/** Only `warning` and `limited` need a word on the Agents strip; `ok` or no snapshot need none. */
export function quotaAttention(q: ProviderQuota | null): { state: string; tone: string } | null {
  if (q?.status === 'limited') return { state: 'Rate limited', tone: 'pill-danger' }
  if (q?.status === 'warning') return { state: 'Near rate limit', tone: 'pill-warn' }
  return null
}

/** What is left of a window, 0–100, or null when its share used is unknown. */
export function remainingPercent(usedPercent: number | null): number | null {
  if (usedPercent === null || !Number.isFinite(usedPercent)) return null
  return Math.min(100, Math.max(0, Math.round(100 - usedPercent)))
}

export type RemainingTone = 'ok' | 'warn' | 'danger'

/** Red at 10% or less or when limited, amber at 25% or less or when near a limit, green otherwise. */
export function remainingTone(remaining: number | null, status: string): RemainingTone {
  if (status === 'limited' || (remaining !== null && remaining <= 10)) return 'danger'
  if (status === 'warning' || (remaining !== null && remaining <= 25)) return 'warn'
  return 'ok'
}

/** When a window refreshes: "Refreshes in 4h 3m", "Reset time passed", or nothing when unknown. */
export function refreshText(resetsAt: string | null, now: number): string {
  if (!resetsAt) return ''
  const left = Date.parse(resetsAt) - now
  if (Number.isNaN(left)) return ''
  return left > 0 ? `Refreshes in ${shortSpan(left)}` : 'Reset time passed'
}
