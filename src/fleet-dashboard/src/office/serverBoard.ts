import type { Container } from '../components/ContainersView.tsx'
import { shortLabel } from './officeState.ts'

const groups = ['Core', 'Infrastructure', 'Optional', 'Agents'] as const
type Metric = 'cpuPercent' | 'memoryBytes'

export function warning(row: Container) {
  if (row.state === 'restarting') return 'Restarting'
  if (row.state !== 'running') return row.state === 'exited' ? 'Stopped' : row.state
  return row.health === 'unhealthy' ? 'Health check failing' : ''
}

export function byResource(rows: Container[], metric: Metric) {
  const other = metric === 'cpuPercent' ? 'memoryBytes' : 'cpuPercent'
  return [...rows].sort((a, b) => (b[metric] ?? -1) - (a[metric] ?? -1)
    || (b[other] ?? -1) - (a[other] ?? -1) || a.name.localeCompare(b.name))
}

function resources(rows: Container[]) {
  function total(key: Metric) {
    const values = rows.map(row => row[key]).filter(value => value != null)
    return values.length ? values.reduce((a, b) => a + b, 0) : null
  }
  return { cpu: total('cpuPercent'), ram: total('memoryBytes') }
}

export function serverSummary(rows: Container[] | null, error = '') {
  const active = (rows ?? []).filter(row => row.group !== 'Setup')
  const running = active.filter(row => row.state === 'running')
  const priority = (row: Container) => row.state === 'restarting' ? 2 : row.state !== 'running' ? 1 : 0
  const alerts = active.filter(warning).sort((a, b) => priority(b) - priority(a) || a.name.localeCompare(b.name))
  return {
    note: error ? 'Container inventory unavailable' : !rows ? 'Loading containers…' : !active.length ? 'No containers reported' : '',
    rows: byResource(active, 'cpuPercent'), running: running.length, alerts,
    restarts: active.reduce((n, row) => n + row.restartCount, 0),
    services: resources(running.filter(r => r.group !== 'Agents')),
    agents: resources(running.filter(r => r.group === 'Agents')),
    groups: groups.map(group => ({
      label: group === 'Infrastructure' ? 'Infra' : group,
      total: active.filter(r => r.group === group).length,
      running: running.filter(r => r.group === group).length,
      warning: alerts.some(r => r.group === group),
    })),
  }
}

export type ServerSummary = ReturnType<typeof serverSummary>

export function drawServerBoard(ctx: CanvasRenderingContext2D, data: ServerSummary) {
  const mint = '#57f6cc', cyan = '#61eaff', amber = '#ffc565', red = '#ff737e'
  const muted = '#a7c1de', white = '#f2f7ff', edge = '#263f58'
  function box(x: number, y: number, w: number, h: number, color: string, radius = 0) {
    ctx.fillStyle = color
    ctx.beginPath()
    ctx.roundRect(x, y, w, h, radius)
    ctx.fill()
  }
  function text(label: string, x: number, y: number, size: number, width: number, color = white, right = false) {
    ctx.font = 'bold ' + size + 'px sans-serif'
    ctx.fillStyle = color
    ctx.textBaseline = 'middle'
    ctx.textAlign = right ? 'right' : 'left'
    ctx.fillText(label, x, y, width)
  }
  const badge = (r: Container) => r.group === 'Infrastructure' ? 'INFRA' : r.group === 'Agents' ? 'AGENT' : r.group.toUpperCase()
  const percent = (n: number | null) => n == null ? '—' : n.toFixed(1) + '%'
  const ram = (n: number | null) => n == null ? '—' : n >= 1e9 ? (n / 1e9).toFixed(1) + ' GB' : Math.round(n / 1e6) + ' MB'
  box(0, 0, 1536, 768, '#081526')
  box(40, 34, 8, 48, cyan)
  text('SERVER ROOM', 68, 60, 48, 360)
  if (data.note) {
    text(data.note, 40, 158, 38, 1450, muted)
    return
  }
  box(450, 39, 110, 40, '#113936', 20)
  text('● LIVE', 464, 60, 22, 86, mint)
  text(data.running + '/' + data.rows.length + ' running', 650, 60, 36, 290, mint)
  text(data.alerts.length + (data.alerts.length === 1 ? ' warning' : ' warnings'), 975, 60, 34, 240, data.alerts.length ? amber : muted)
  text(data.restarts + ' restarts', 1496, 60, 34, 240, white, true)
  const alert = data.alerts[0]
  if (alert) {
    const color = alert.state === 'running' ? amber : red
    box(40, 115, 1456, 76, color + '22', 12)
    box(40, 115, 6, 76, color)
    text('!   ' + shortLabel(alert.name, 30), 72, 154, 32, 540, color)
    text(warning(alert), 650, 154, 29, 416)
    text(badge(alert), 1100, 154, 22, 160, color)
    text('Inspect ›', 1458, 154, 28, 170, color, true)
  } else {
    box(40, 115, 1456, 76, '#113936', 12)
    text('All containers running · No warnings', 72, 154, 30, 1350, mint)
  }
  box(40, 218, 466, 501, '#102339', 18)
  text('CONTAINERS', 68, 259, 26, 230, cyan)
  text('RUNNING', 475, 259, 20, 135, muted, true)
  data.groups.forEach((group, i) => {
    const y = 313 + i * 48
    box(68, y - 7, 14, 14, group.warning ? amber : group.total ? mint : muted, 7)
    text(group.label, 98, y, 27, 210)
    text(group.running + '/' + group.total, 475, y, 26, 160, white, true)
  })
  box(67, 493, 410, 2, edge)
  function split(key: 'cpu' | 'ram', y: number) {
    const a = data.services[key], b = data.agents[key]
    const format = key === 'cpu' ? percent : ram
    text(key.toUpperCase(), 68, y, 23, 66, muted)
    text(format(a), 298, y, 25, 145, cyan, true)
    text(format(b), 475, y, 25, 145, mint, true)
    box(68, y + 23, 406, 12, edge, 5)
    const sum = (a ?? 0) + (b ?? 0)
    if (!sum) return
    const width = 406 * (a ?? 0) / sum
    if (a) box(68, y + 23, width, 12, cyan, 5)
    if (b) box(68 + width, y + 23, 406 - width, 12, mint, 5)
  }
  split('cpu', 537)
  split('ram', 615)
  text('● Services', 68, 686, 23, 190, cyan)
  text('● Agents', 290, 686, 23, 180, mint)
  text('TOP 5 BY CPU', 546, 259, 27, 440, cyan)
  text('All containers', 1492, 259, 23, 270, muted, true)
  text('CONTAINER', 546, 317, 20, 275, muted)
  text('GROUP', 866, 317, 20, 105, muted)
  text('CPU', 1194, 317, 20, 100, muted, true)
  text('RAM', 1360, 317, 20, 100, muted, true)
  text('RESTARTS', 1494, 317, 20, 112, muted, true)
  data.rows.slice(0, 5).forEach((row, i) => {
    const y = 379 + i * 75
    box(546, y - 38, 948, 2, edge)
    text(shortLabel(row.name, 23), 546, y, 28, 300)
    const color = row.group === 'Agents' ? mint : cyan
    box(856, y - 17, 122, 34, color + '20', 8)
    text(badge(row), 868, y, 20, 98, color)
    box(994, y - 6, 86, 12, edge, 5)
    if (row.cpuPercent) box(994, y - 6, 86 * row.cpuPercent / (data.rows[0].cpuPercent || 1), 12, color, 5)
    text(percent(row.cpuPercent), 1194, y, 26, 105, white, true)
    text(ram(row.memoryBytes), 1360, y, 26, 145, white, true)
    text(String(row.restartCount), 1480, y, 27, 105, white, true)
  })
}
