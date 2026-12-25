import { useRef, useEffect, useMemo, useState } from 'react'
import type { LogViewerState } from '../hooks/useLogViewer'
import { groupLogLines, matchesLog, type LogLevel } from '../logFormat'
import Icon from './Icon'

const LEVEL_LABELS: Record<LogLevel, string> = { error: 'ERR', warn: 'WRN', info: 'INF', debug: 'DBG', plain: '' }

interface LogViewerProps {
  agentName: string
  /** The stream, its lines and how they are shown (hooks/useLogViewer.ts). */
  log: LogViewerState
}

export default function LogViewer({ agentName, log }: LogViewerProps) {
  const {
    lines: logLines,
    filter: logFilter,
    paused: logPaused,
    autoScroll: logAutoScroll,
    setFilter: onSetFilter,
    togglePause: onTogglePause,
    toggleAutoScroll: onToggleAutoScroll,
    clear: onClear,
    close: onClose,
  } = log
  const logBottomRef = useRef<HTMLDivElement | null>(null)

  useEffect(() => {
    if (logAutoScroll && logBottomRef.current) {
      logBottomRef.current.scrollIntoView({ behavior: 'instant' })
    }
  }, [logLines, logAutoScroll, logFilter])

  const [query, setQuery] = useState('')
  const entries = useMemo(() => groupLogLines(logLines), [logLines])
  const filtered = entries.filter(entry => matchesLog(entry, logFilter, query))

  return (
    <div className="log-fullscreen-overlay">
      <div className="log-panel-header">
        <span className="log-panel-title">
          <span className="log-panel-agent">{agentName}</span>
          <span className="log-panel-sub">live logs</span>
        </span>
        <div className="log-panel-controls">
          <div className="seg log-filter-group" role="group" aria-label="Level">
            {(['all', 'error', 'warn', 'info'] as const).map(f => (
              <button
                key={f}
                className={`seg-btn log-filter-btn${logFilter === f ? ' active' : ''}${f !== 'all' ? ` log-filter-${f}` : ''}`}
                onClick={() => onSetFilter(f)}
              >{f}</button>
            ))}
          </div>
          <button
            className={`icon-btn log-ctrl-btn${logPaused ? ' active' : ''}`}
            title={logPaused ? 'Resume' : 'Pause'} aria-label={logPaused ? 'Resume' : 'Pause'}
            onClick={onTogglePause}
          ><Icon name={logPaused ? 'play' : 'pause'} /></button>
          <button
            className={`icon-btn log-ctrl-btn${logAutoScroll ? ' active' : ''}`}
            title={logAutoScroll ? 'Disable auto-scroll' : 'Enable auto-scroll'}
            aria-label={logAutoScroll ? 'Disable auto-scroll' : 'Enable auto-scroll'}
            onClick={onToggleAutoScroll}
          ><Icon name="follow" /></button>
          <button className="icon-btn log-ctrl-btn" title="Clear" aria-label="Clear" onClick={onClear}>
            <Icon name="trash" />
          </button>
          <button className="icon-btn log-close-btn" title="Close" aria-label="Close" onClick={onClose}>
            <Icon name="close" />
          </button>
        </div>
      </div>
      <div className="log-search">
        <input type="search" aria-label="Search logs" placeholder="Search logs" value={query} onChange={e => setQuery(e.target.value)} />
        <span>{filtered.length} / {entries.length} entries</span>
      </div>
      <div className="log-body">
        {logLines.length === 0 && (
          <div className="log-empty">Connecting to {agentName}…</div>
        )}
        {filtered.map((entry, i) => (
          <div key={i} className={`log-line log-line-${entry.level}`}>
            {entry.time && <span className="log-ts" title={entry.timestamp}>{entry.time} </span>}
            {entry.category && (
              <>
                <span className={`log-level log-level-${entry.level}`}>{LEVEL_LABELS[entry.level]}</span>{' '}
                <span className="log-source" title={entry.category}>{entry.source}</span>{' '}
              </>
            )}
            {entry.lines.map((line, j) => (
              <span key={j} className={line.stack ? 'log-stack' : undefined}>{j > 0 && '\n'}{line.text}</span>
            ))}
          </div>
        ))}
        <div ref={logBottomRef} />
      </div>
      {logPaused && (
        <div className="log-paused-banner">Paused — new lines are kept and shown when you resume</div>
      )}
    </div>
  )
}
