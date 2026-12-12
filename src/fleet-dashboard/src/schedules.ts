// The Schedules page's logic (#681): a schedule's cadence in words, its recurrence badge and the
// parts of its input. Kept free of JSX and `import.meta.env` so `node --test` can run it.
import type { ScheduleDetail, ScheduleSummary } from './types'

export function formatRelativeOrFuture(iso: string, now = Date.now()): string {
  const diff = new Date(iso).getTime() - now
  if (diff > 0) {
    const secs = Math.floor(diff / 1000)
    if (secs < 60)  return `in ${secs}s`
    const mins = Math.floor(secs / 60)
    if (mins < 60)  return `in ${mins}m`
    const hours = Math.floor(mins / 60)
    if (hours < 24) return `in ${hours}h ${mins % 60}m`
    return `in ${Math.floor(hours / 24)}d`
  }
  const secs = Math.floor(-diff / 1000)
  if (secs < 60)  return `${secs}s ago`
  const mins = Math.floor(secs / 60)
  if (mins < 60)  return `${mins}m ago`
  const hours = Math.floor(mins / 60)
  if (hours < 24) return `${hours}h ago`
  return `${Math.floor(hours / 24)}d ago`
}

const DAYS = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat']
const NUMBER = /^\d+$/

/** A day-of-week field in names ("1-5" → "Mon–Fri"), or null when it is not plain days and ranges. */
function dayNames(dow: string): string | null {
  const names = dow.split(',').map(part => {
    const m = /^([0-7])(?:-([0-7]))?$/.exec(part)
    if (!m) return null
    return m[2] === undefined ? DAYS[+m[1] % 7] : `${DAYS[+m[1] % 7]}–${DAYS[+m[2] % 7]}`
  })
  return names.every(n => n !== null) ? names.join(', ') : null
}

/** A five-field cron in words; any other shape is returned as it is. The time zone is shown apart. */
export function cronHumanReadable(cron: string | null | undefined): string {
  if (!cron) return ''
  const parts = cron.trim().split(/\s+/)
  if (parts.length !== 5) return cron
  const [min, hour, dom, month, dow] = parts
  const everyDay = dom === '*' && dow === '*'
  if (month !== '*') return cron
  if (min === '*' && hour === '*' && everyDay) return 'every minute'
  if (/^\*\/\d+$/.test(min) && hour === '*' && everyDay) return `every ${min.slice(2)} minutes`
  if (!NUMBER.test(min)) return cron
  const mm = min.padStart(2, '0')
  if (hour === '*' && everyDay) return `every hour at :${mm}`
  if (/^\*\/\d+$/.test(hour) && everyDay) return `every ${hour.slice(2)} hours at :${mm}`
  const hours = hour.split(',')
  if (!hours.every(h => NUMBER.test(h))) return cron
  const at = hours.map(h => `${h.padStart(2, '0')}:${mm}`).join(', ')
  if (everyDay) return `daily at ${at}`
  if (dom === '*') {
    const days = dayNames(dow)
    if (!days) return cron
    return NUMBER.test(dow) ? `weekly on ${days} at ${at}` : `${days} at ${at}`
  }
  if (dow === '*' && NUMBER.test(dom)) return `monthly on day ${dom} at ${at}`
  return cron
}

export interface CadenceItem {
  text: string
  /** The cron the text was made from; null for an interval. */
  cron: string | null
}

/** Each trigger of a schedule: its calendars and cron strings in words, then its intervals. */
export function scheduleCadence(s: ScheduleSummary): CadenceItem[] {
  const crons = s.cronExpressions ?? (s.cronExpression ? [s.cronExpression] : [])
  return [
    ...crons.map(cron => ({ text: cronHumanReadable(cron), cron })),
    ...(s.intervals ?? []).map(text => ({ text, cron: null })),
  ]
}

/**
 * "manual" without a trigger. Otherwise the badge needs the action limit, which only the detail
 * carries: null (no badge) until it is loaded, so a limited schedule is never shown as recurring.
 */
export function recurrenceBadge(s: ScheduleSummary, detail: ScheduleDetail | null): string | null {
  if (scheduleCadence(s).length === 0) return 'manual'
  if (detail?.limitedActions === undefined) return null
  return detail.limitedActions ? `limited · ${detail.remainingActions ?? 0} left` : 'recurring'
}

export interface ScheduleInputView {
  /** A delegation's instruction (`TaskDescription`), shown as text. */
  instruction: string | null
  targetAgent: string | null
  /** Every other field (or a non-object input), shown as JSON; null when nothing is left. */
  rest: unknown
}

export function scheduleInput(input: unknown): ScheduleInputView {
  if (input === null || input === undefined || typeof input !== 'object' || Array.isArray(input))
    return { instruction: null, targetAgent: null, rest: input ?? null }
  let instruction: string | null = null
  let targetAgent: string | null = null
  const rest: Record<string, unknown> = {}
  for (const [key, value] of Object.entries(input)) {
    const name = key.toLowerCase()
    if (name === 'taskdescription' && typeof value === 'string') instruction = value
    else if (name === 'targetagent' && typeof value === 'string') targetAgent = value
    else rest[key] = value
  }
  return { instruction, targetAgent, rest: Object.keys(rest).length > 0 ? rest : null }
}
