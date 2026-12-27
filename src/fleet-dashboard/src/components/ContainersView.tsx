import { useEffect, useState } from 'react'
import { apiGet, apiSend, errorMessage, formatTime, formatUptime } from '../utils'
import { useLogViewer } from '../hooks/useLogViewer'
import Icon from './Icon'
import LogViewer from './LogViewer'
import Modal from './Modal'

const groups = ['Core', 'Infrastructure', 'Optional', 'Agents', 'Setup'] as const
export const verbs = { start: 'Start', stop: 'Stop', restart: 'Restart' }
type Action = keyof typeof verbs

export interface Container {
  id: string
  name: string
  group: typeof groups[number]
  image: string
  state: string
  health: string | null
  startedAt: string | null
  restartCount: number
  cpuPercent: number | null
  memoryBytes: number | null
  actions: Action[]
}

export function status(row: Container) {
  if (row.state === 'running') return row.health || 'running'
  if (row.group === 'Setup' && row.state === 'exited') return 'exited'
  return row.state === 'exited' ? 'stopped' : row.state
}

export function memory(bytes: number | null) {
  if (bytes == null) return '—'
  const mib = bytes / 1048576
  return mib >= 1024 ? `${(mib / 1024).toFixed(2)} GiB` : `${Math.round(mib)} MiB`
}

export function cpu(percent: number | null) {
  return percent == null ? '—' : `${percent.toFixed(1)}%`
}

function Summary({ rows }: { rows: Container[] }) {
  const running = rows.filter(row => row.state === 'running')
  const unhealthy = running.filter(row => row.health === 'unhealthy').length
  const stopped = rows.filter(row => status(row) === 'stopped').length
  const samples = (field: 'cpuPercent' | 'memoryBytes') => {
    const values = running.map(row => row[field]).filter(value => value != null)
    const total = values.length ? values.reduce((a, b) => a + b, 0) : null
    return { total, coverage: `${values.length} of ${running.length} running` }
  }
  const processor = samples('cpuPercent')
  const ram = samples('memoryBytes')
  return (
    <section className="ct-summary" aria-label="Installation summary">
      <div><span>Running</span><strong>{running.length} <small>/ {rows.length}</small></strong>
        <small className={unhealthy ? 'ct-warn' : ''}>{unhealthy} unhealthy · {stopped} stopped</small></div>
      <div title="100% equals one CPU core"><span>CPU</span><strong>{cpu(processor.total)}</strong>
        <small>{processor.coverage}</small></div>
      <div><span>Memory</span><strong>{memory(ram.total)}</strong><small>{ram.coverage}</small></div>
      <div><span>Restarts</span><strong>{rows.reduce((n, row) => n + row.restartCount, 0)}</strong>
        <small>Reported by Docker</small></div>
    </section>
  )
}

function impact(row: Container, action: Action) {
  if (action === 'start') return 'This starts the existing container with its current configuration.'
  if (row.group === 'Agents') return 'This interrupts the agent’s current task and any active conversation.'
  if (row.group === 'Infrastructure') return 'Services that depend on this container can lose their connections. Active tasks and workflows may be interrupted.'
  return 'Active requests may be interrupted. Features that use this service will be unavailable until it is running again.'
}

export function useContainers() {
  const [rows, setRows] = useState<Container[] | null>(null)
  const [error, setError] = useState('')
  const [updated, setUpdated] = useState('')
  const [revision, setRevision] = useState(0)
  useEffect(() => {
    const controller = new AbortController()
    let timer: ReturnType<typeof setTimeout>
    async function load(initial: boolean) {
      let delay = 10000
      if (!document.hidden) {
        try {
          const result = await apiGet<Container[]>('/api/containers', { signal: controller.signal })
          if (controller.signal.aborted) return
          if (!Array.isArray(result)) throw new Error()
          setRows(result)
          setUpdated(formatTime(new Date().toISOString()))
          setError('')
          if (initial && result.some(row => row.state === 'running' && row.cpuPercent == null)) delay = 2000
        } catch (err) {
          if (controller.signal.aborted) return
          setError(errorMessage(err, 'Could not load containers. Check the orchestrator connection.'))
          setRows(null)
        }
      }
      timer = setTimeout(() => void load(false), delay)
    }
    void load(true)
    return () => { clearTimeout(timer); controller.abort() }
  }, [revision])

  return { rows, updated, error, refresh: () => setRevision(r => r + 1) }
}

export function useContainerActions(rows: Container[] | null, refresh: () => void) {
  const [note, setNote] = useState('')
  const [pending, setPending] = useState<{ row: Container, action: Action } | null>(null)
  const [busy, setBusy] = useState(false)

  async function confirm() {
    if (!pending || busy) return
    const { row, action } = pending
    setBusy(true)
    setNote('')
    try {
      await apiSend(`/api/containers/${row.id}/${action}`, 'POST')
      setNote(`${verbs[action]} requested for ${row.name}.`)
    } catch (err) {
      setNote(errorMessage(err, 'Could not confirm the action. Check the current container state.'))
    } finally {
      setBusy(false)
      setPending(null)
      refresh()
    }
  }

  const current = rows?.find(row => row.id === pending?.row.id)

  const confirmation = pending && (
    <>
      <h2>{verbs[pending.action]} {pending.row.name}?</h2>
      <p>{impact(pending.row, pending.action)}</p>
      {!busy && !current?.actions.includes(pending.action) && <p role="alert">Container state changed. Reopen this action.</p>}
      <div className="ct-buttons">
        <button className="btn" disabled={busy} onClick={() => setPending(null)}>Cancel</button>
        <button className={pending.action === 'stop' ? 'btn btn-danger' : 'btn btn-primary'}
          disabled={busy || !current?.actions.includes(pending.action)} onClick={() => void confirm()}>
          {busy ? 'Working…' : verbs[pending.action]}
        </button>
      </div>
    </>
  )
  return { pending, setPending, busy, note, confirmation }
}

export default function ContainersView() {
  const { rows, updated, error, refresh } = useContainers()
  const { pending, setPending, busy, note, confirmation } = useContainerActions(rows, refresh)
  const [query, setQuery] = useState('')
  const [group, setGroup] = useState('')
  const [state, setState] = useState('')
  const log = useLogViewer('container')

  const visible = (rows ?? []).filter(row =>
    (!state || (state === 'running' ? row.state === state : status(row) === state)) &&
    (!group || row.group === group) &&
    `${row.name} ${row.image}`.toLowerCase().includes(query.trim().toLowerCase()))
  const states = new Set(['running', 'healthy', 'unhealthy', 'stopped', ...(rows ?? []).map(status)])
  return (
    <div className="view-page ct-page">
      <div className="view-page-header">
        <h1 className="view-page-title">Containers{rows && <span className="section-count">{rows.length}</span>}</h1>
        {rows && <span className="ct-updated">Updated {updated} · every 10s</span>}
        <button className="btn" onClick={refresh}><Icon name="refresh" size={16} />Refresh</button>
      </div>
      {note && <p className="ct-note" role="status">{note}</p>}
      {error && <p role="alert" className="ct-note ct-warn">{error}</p>}
      {!rows && !error && <div className="view-empty">Loading containers…</div>}
      {rows && <>
        <Summary rows={rows} />
        <div className="ct-filters">
          <input type="search" aria-label="Search containers" placeholder="Search containers or images" value={query} onChange={e => setQuery(e.target.value)} />
          <select aria-label="Container group" value={group} onChange={e => setGroup(e.target.value)}>
            <option value="">All groups</option>
            {groups.map(g => <option key={g}>{g}</option>)}
          </select>
          <select aria-label="Container state" value={state} onChange={e => setState(e.target.value)}>
            <option value="">All states</option>
            {[...states].map(s => <option key={s} value={s}>{s[0].toUpperCase() + s.slice(1)}</option>)}
          </select>
        </div>
        {!visible.length && <div className="view-empty">No matching containers.</div>}
        {groups.map(g => {
          const members = visible.filter(row => row.group === g)
          if (!members.length) return null
          return <section key={g} className="ct-group">
            <h2>{g} <span className="section-count">{members.length}</span></h2>
            <div className="ct-list">
              {members.map(row => <div key={row.id} className="ct-row">
                <div className="ct-name"><strong>{row.name}</strong><small title={row.image}>{row.image}</small></div>
                <div className="ct-state" data-state={status(row)}>{status(row)}</div>
                <div><small>Uptime</small>{formatUptime(row.startedAt) ?? '—'}</div>
                <div><small>CPU</small>{cpu(row.cpuPercent)}</div>
                <div><small>Memory</small>{memory(row.memoryBytes)}</div>
                <div><small>Restarts</small>{row.restartCount}</div>
                <div className="ct-buttons">
                  <button className="btn btn-s" onClick={() => log.toggle(row.id)} aria-label={`Logs for ${row.name}`}><Icon name="logs" size={16} />Logs</button>
                  {row.actions.length === 0 && <small>Read only</small>}
                  {row.actions.map(action => <button key={action} className="icon-btn" title={verbs[action]}
                    aria-label={`${verbs[action]} ${row.name}`} disabled={busy}
                    onClick={() => setPending({ row, action })}><Icon name={action === 'start' ? 'play' : action} size={17} /></button>)}
                </div>
              </div>)}
            </div>
          </section>
        })}
        <p className="ct-foot">CPU uses 100% per core. A dash means no sample is available. Dashboard access services and setup jobs are read only.</p>
      </>}
      {pending && <Modal label={`${verbs[pending.action]} ${pending.row.name}`} overlayClassName="ct-overlay" className="ct-confirm"
        onClose={() => { if (!busy) setPending(null) }}>
        {confirmation}
      </Modal>}
      {log.agent && <LogViewer agentName={rows?.find(row => row.id === log.agent)?.name ?? 'Container'} log={log} />}
    </div>
  )
}
