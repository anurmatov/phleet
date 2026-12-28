import { refreshText, remainingPercent, remainingTone, windowLabel, type ProviderQuota } from '../providerQuota.ts'
import { allMatchingUsage, valueLabel, type UsageGroup } from '../usage.ts'
import type { UsageState } from '../hooks/useUsage.ts'
import { shortLabel } from './officeState.ts'

export function quotaBar(quota: ProviderQuota, now: number) {
  // Show the tightest window on the wall; the drawer has every window.
  const window = quota.windows.reduce<typeof quota.windows[number] | undefined>((worst, next) =>
    !worst || (next.usedPercent ?? -1) > (worst.usedPercent ?? -1) ? next : worst, undefined)
  const remaining = remainingPercent(window?.usedPercent ?? null)
  return {
    remaining, tone: remainingTone(remaining, quota.status),
    label: window ? windowLabel(window.kind, window.unit) : quota.status,
    reset: refreshText(window?.resetsAt ?? null, now),
  }
}

export function usageNote({ data, failure, loading }: UsageState) {
  if (failure === 'disabled') return 'Usage collection is off'
  if (failure === 'not_configured') return 'Usage is not configured'
  if (failure) return 'Usage unavailable'
  if (!data) return loading ? 'Loading usage…' : 'Usage unavailable'
  return data.groups.length ? '' : 'No usage reported'
}

export function usageSummary(state: UsageState) {
  const note = usageNote(state)
  const { data } = state
  if (!data || note) return { total: note, groups: [] }
  const total = valueLabel(allMatchingUsage(data), data.metric)
  const groups = [...data.groups].sort((a, b) => Number(b.reported_value ?? -1) - Number(a.reported_value ?? -1))
  return {
    total: total + ' output tokens' + (data.truncated ? ' · shown groups' : ''),
    groups: groups.slice(0, 5).map(g => ({ label: g.model + ' · ' + g.agent, value: valueLabel(g, data.metric) })),
  }
}

export function topTurns(group: UsageGroup) {
  return group.top_turns?.slice(0, 5) ?? []
}

export interface UsageBoardData {
  quotas: readonly ProviderQuota[]
  summary: ReturnType<typeof usageSummary>
}

export function drawUsage(ctx: CanvasRenderingContext2D, { quotas, summary }: UsageBoardData, now: number) {
  const mint = '#57f6cc', muted = '#a7c1de', white = '#f2f7ff'
  function text(label: string, x: number, y: number, size: number, color: string, width: number) {
    ctx.fillStyle = color
    ctx.font = 'bold ' + size + 'px sans-serif'
    ctx.fillText(label, x, y, width)
  }
  ctx.fillStyle = '#081526'
  ctx.fillRect(0, 0, 1536, 768)
  text('USAGE & QUOTAS', 48, 90, 60, mint, 1440)
  text('PROVIDER QUOTAS', 48, 168, 36, muted, 660)
  text('USAGE · 24H', 804, 168, 36, muted, 680)
  if (!quotas.length) text('No quotas reported yet', 48, 250, 38, white, 650)
  const start = 4 * (Math.floor(now / 8000) % Math.max(1, Math.ceil(quotas.length / 4)))
  quotas.slice(start, start + 4).forEach((q, i) => {
    const y = 242 + i * 136
    const { remaining, tone, label, reset } = quotaBar(q, now)
    const color = { ok: mint, warn: '#ffc565', danger: '#ff737e' }[tone]
    text([q.provider, q.profile].filter(Boolean).join(' · '), 48, y, 40, white, 430)
    text(remaining === null ? q.status : remaining + '% left', 500, y, 38, color, 198)
    ctx.fillStyle = '#203953'
    ctx.fillRect(48, y + 17, 650, 15)
    ctx.fillStyle = color
    if (remaining !== null) ctx.fillRect(48, y + 17, 6.5 * remaining, 15)
    text([label, reset].filter(Boolean).join(' · '), 48, y + 72, 30, muted, 650)
  })
  text(summary.total, 804, 242, 43, mint, 680)
  summary.groups.forEach(({ label, value }, i) => {
    const y = 336 + i * 87
    text(shortLabel(label, 28), 804, y, 36, white, 442)
    text(value, 1270, y, 34, muted, 218)
  })
}
