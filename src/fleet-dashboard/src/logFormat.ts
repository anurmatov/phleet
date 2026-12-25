// Container log lines as entries (#866).
//
// The orchestrator sends one line per message, with Docker's timestamp in front. The .NET console
// formatter writes one log call as a header line and a body indented by six spaces:
//
//   2026-12-25T10:00:00.123456789Z warn: Fleet.Agent.Services.ClaudeExecutor[0]
//   2026-12-25T10:00:00.123460000Z       claude exited
//
// Those lines are one entry here, so a filter or a search keeps or drops them together.

import type { LogFilter } from './hooks/useLogViewer'

export type LogLevel = 'error' | 'warn' | 'info' | 'debug' | 'plain'

export interface LogEntry {
  level: LogLevel
  /** Local HH:MM:SS of the first line, and the timestamp as Docker wrote it. Empty without one. */
  time: string
  timestamp: string
  /** The logger category with its event id, `Namespace.Class[0]`, and just `Class`. Empty for a line with no .NET header. */
  category: string
  source: string
  /** The body, or the line itself when there is no header, in the order received. */
  lines: { text: string; stack: boolean }[]
  /** Every line as received, without colour codes: what a search looks in. */
  raw: string
}

const ANSI = /\x1b\[[0-9;?]*[ -/]*[@-~]/g
const TIMESTAMP = /^(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)(?:\.\d+)?(Z|[+-]\d\d:\d\d)(?: |$)/
const HEADER = /^(trce|dbug|info|warn|fail|crit): ((?:\S*\.)?(\S+?)\[-?\d+\])\s*$/
const LEVELS: Record<string, LogLevel> = { trce: 'debug', dbug: 'debug', info: 'info', warn: 'warn', fail: 'error', crit: 'error' }

// What the orchestrator sends in place of a line it withholds. It replaces the whole line, its
// timestamp and indentation too, so inside an entry only its position says that it belongs there.
const WITHHELD = /^\[(?:sensitive|oversized) log entry hidden\]$/

const FRAME = /^\s+at \S|^at [^\s(]+\(|^\s*--- End of .+ ---$/
const INNER_EXCEPTION = /^\s+---> /

// The words a line with no .NET header is judged by.
const WORDS = { error: /error|exception| err |\[err/i, warn: /warn/i, info: /info/i }

function localTime(date: Date): string {
  return [date.getHours(), date.getMinutes(), date.getSeconds()].map(n => String(n).padStart(2, '0')).join(':')
}

function continues(entry: LogEntry, text: string): boolean {
  if (entry.category) return /^\s/.test(text) || WITHHELD.test(text)
  // An unhandled exception is printed with no header: its trace stays with the line that names it.
  return FRAME.test(text) || INNER_EXCEPTION.test(text)
}

export function groupLogLines(lines: readonly string[]): LogEntry[] {
  const entries: LogEntry[] = []
  for (const line of lines) {
    const raw = line.replace(ANSI, '')
    const stamp = TIMESTAMP.exec(raw)
    const text = stamp ? raw.slice(stamp[0].length) : raw

    const last = entries.at(-1)
    if (last && continues(last, text)) {
      const body = last.category ? text.replace(/^ {1,6}/, '') : text
      last.lines.push({ text: body, stack: FRAME.test(body) })
      last.raw += `\n${raw}`
      continue
    }

    const header = HEADER.exec(text)
    entries.push({
      level: header ? LEVELS[header[1]] : 'plain',
      time: stamp ? localTime(new Date(stamp[1] + stamp[2])) : '',
      timestamp: stamp ? stamp[0].trimEnd() : '',
      category: header?.[2] ?? '',
      source: header?.[3] ?? '',
      lines: header ? [] : [{ text, stack: FRAME.test(text) }],
      raw,
    })
  }
  for (const entry of entries) {
    if (!entry.category) entry.level = (['error', 'warn', 'info'] as const).find(level => WORDS[level].test(entry.raw)) ?? 'plain'
  }
  return entries
}

/** Whether the level filter and the search text keep an entry. Both look at all of its lines. */
export function matchesLog(entry: LogEntry, filter: LogFilter, query: string): boolean {
  const kept = filter === 'all' || (entry.category ? entry.level === filter : WORDS[filter].test(entry.raw))
  return kept && entry.raw.toLowerCase().includes(query.toLowerCase())
}
