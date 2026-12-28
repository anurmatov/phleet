import { useState } from 'react'
import { cpu, memory, status, type Container } from '../components/ContainersView'
import { formatUptime } from '../utils'
import { byResource, warning, type ServerSummary } from './serverBoard'

interface Props {
  data: ServerSummary
  inspect: (row: Container) => void
  close: () => void
}

export default function ServerRoomDrawer({ data, inspect, close }: Props) {
  const [ram, setRam] = useState(false)
  const rows = ram ? byResource(data.rows, 'memoryBytes') : data.rows
  return (
    <aside className="office-drawer office-room" aria-label="Server Room">
      <button autoFocus aria-label="Close Server Room" className="office-close" onClick={close}>×</button>
      <strong>Server Room</strong>
      {data.note ? <span role="status">{data.note}</span> : <>
        <span>{data.running}/{rows.length} running · {data.alerts.length} warnings · {data.restarts} restarts</span>
        <div className="office-actions">
          {data.groups.map(g => <span key={g.label} className="office-server-group">{g.label} {g.running}/{g.total}</span>)}
        </div>
        <div><b>Services</b> CPU {cpu(data.services.cpu)} · RAM {memory(data.services.ram)}</div>
        <div><b>Agents</b> CPU {cpu(data.agents.cpu)} · RAM {memory(data.agents.ram)}</div>
        {data.alerts.map(row => <button key={row.id} onClick={() => inspect(row)}>
          <b>{row.name}</b> · {warning(row)} ›
        </button>)}
        <div className="office-actions">Sort by
          <button aria-pressed={!ram} onClick={() => setRam(false)}>CPU</button>
          <button aria-pressed={ram} onClick={() => setRam(true)}>RAM</button>
        </div>
        {rows.map(row => <button key={row.id} className="office-container" onClick={() => inspect(row)}>
          <strong>{row.name}</strong> · {row.group} · {status(row)}
          <br />CPU {cpu(row.cpuPercent)} · RAM {memory(row.memoryBytes)}
          <br />Uptime {formatUptime(row.startedAt) ?? '—'} · Restarts {row.restartCount}
        </button>)}
      </>}
    </aside>
  )
}
