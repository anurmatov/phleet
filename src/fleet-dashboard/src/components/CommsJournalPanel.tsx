import { useCallback, useEffect, useState } from 'react'
import { apiFetch } from '../utils'
import Icon from './Icon'
import { mediaStatItems, type JournalMediaStatus } from '../journalMedia'

interface JournalObserverStatus {
  observer: string
  messages: number
  lastIngestAt: string | null
}

interface JournalStatus {
  status: 'available' | 'unavailable' | 'disabled'
  errorClass?: string
  schemaVersion?: number | null
  observers?: JournalObserverStatus[]
  rejectedSinceStart?: Record<string, number>
  gc?: {
    lastRunAt: string | null
    deletedSinceStart: { messages: number; conversations: number }
    failedSinceStart: number
  }
  ingest?: { samples: number; p50Ms: number | null; p95Ms: number | null }
  media?: JournalMediaStatus | null
}

export default function CommsJournalPanel() {
  const [status, setStatus] = useState<JournalStatus | null>(null)
  const [loading, setLoading] = useState(true)

  const load = useCallback(() => {
    setLoading(true)
    apiFetch('/api/comms/journal/status')
      .then(async response => {
        if (!response.ok) throw new Error(`Http${response.status}`)
        return response.json() as Promise<JournalStatus>
      })
      .then(setStatus)
      .catch(error => setStatus({ status: 'unavailable', errorClass: error instanceof Error ? error.message : 'FetchError' }))
      .finally(() => setLoading(false))
  }, [])

  useEffect(load, [load])

  const observers = status?.observers ?? []
  const messages = observers.reduce((sum, observer) => sum + observer.messages, 0)
  const rejected = Object.values(status?.rejectedSinceStart ?? {}).reduce((sum, count) => sum + count, 0)
  const gcFailures = status?.gc?.failedSinceStart ?? 0
  const mediaItems = mediaStatItems(status?.media)
  const attention = rejected > 0 || gcFailures > 0 || mediaItems.some(item => item.tone === 'warn')
  const [label, tone] = status?.status === 'available' ? attention ? ['Attention', 'warn'] : ['Healthy', 'ok']
    : status?.status === 'unavailable' ? ['Unavailable', 'danger']
    : status?.status === 'disabled' ? ['Disabled', ''] : ['Loading…', '']
  const stored = mediaItems.find(item => item.key === 'bytesStored')
  const upload = mediaItems.find(item => item.key === 'uploadP95')
  const mediaState = status?.media?.state
  const mediaLabel = !stored || mediaState === 'off' ? 'Off'
    : mediaState === 'disabled' ? 'Disabled'
    : mediaState === 'unavailable' ? 'Unavailable' : stored.text.replace(/^stored /, '')
  const ingestP95 = status?.ingest?.p95Ms
  const metrics = [
    { label: 'Messages', value: messages.toLocaleString() },
    { label: 'Media stored', value: mediaLabel, muted: !stored?.title || ['Off', 'Disabled', 'Unavailable'].includes(mediaLabel), title: stored?.title },
    { label: 'Observers', value: observers.length.toLocaleString() },
    { label: 'Ingest p95', value: ingestP95 == null ? 'n/a' : `${Math.round(ingestP95).toLocaleString()} ms`,
      muted: ingestP95 == null, detail: upload?.text === 'upload p95 n/a' ? undefined : upload?.text },
  ]

  return (
    <section className="journal-panel" aria-labelledby="comms-journal-title" aria-busy={loading}>
      <div className="journal-panel-header">
        <span className={`provider-card-dot${tone ? ` provider-card-dot--${tone}` : ''}`} aria-hidden="true" />
        <h2 id="comms-journal-title" className="journal-panel-title">Comms journal</h2>
        <span className={`pill${tone ? ` pill-${tone}` : ''}`}>{label}</span>
        <button className="icon-btn icon-btn-s" onClick={load} disabled={loading} title="Refresh" aria-label="Refresh comms journal">
          {loading ? '…' : <Icon name="refresh" size={15} />}
        </button>
      </div>
      {status?.status === 'available' ? (
        <>
          <dl className="journal-panel-metrics">
            {metrics.map(metric => (
              <div key={metric.label}>
                <dt>{metric.label}</dt>
                <dd className={metric.muted ? 'journal-panel-muted' : undefined} title={metric.title}>{metric.value}</dd>
                {metric.detail && <dd className="journal-panel-detail">{metric.detail}</dd>}
              </div>
            ))}
          </dl>
          <div className="journal-panel-diagnostics">
            <span>schema {status.schemaVersion ?? 'n/a'}</span>
            <span className={rejected > 0 ? 'journal-panel-warn' : undefined}>{rejected.toLocaleString()} rejected</span>
            <span className={gcFailures > 0 ? 'journal-panel-warn' : undefined}>gc failures {gcFailures.toLocaleString()}</span>
            {mediaItems.filter(item => item.key !== 'bytesStored' && item.key !== 'uploadP95').map(item => (
              <span key={item.key} className={item.tone === 'warn' ? 'journal-panel-warn' : undefined} title={item.title}>{item.text}</span>
            ))}
          </div>
        </>
      ) : status?.status === 'disabled' ? (
        <div className="journal-panel-muted">Comms journal not enabled — see docs/comms-deployment.md</div>
      ) : status?.status === 'unavailable' ? (
        <div className="journal-panel-unavailable">unavailable: {status.errorClass ?? 'unknown'}</div>
      ) : null}
    </section>
  )
}
