import { test } from 'node:test'
import assert from 'node:assert/strict'
import type { Container } from '../components/ContainersView.tsx'
import { byResource, serverSummary, warning } from './serverBoard.ts'

function row(group: Container['group'], cpuPercent: number | null, memoryBytes: number | null): Container {
  return { id: group, name: group, group, image: '', state: 'running', health: null,
    startedAt: null, actions: [], restartCount: 1, cpuPercent, memoryBytes }
}

test('inventory excludes setup and splits running samples between agents and services', () => {
  const data = serverSummary([row('Core', 5, 200), row('Infrastructure', 5, 300), row('Optional', null, 400),
    row('Agents', 12, 100), { ...row('Setup', 99, 900), state: 'exited' }])
  assert.equal(data.running, 4)
  assert.equal(data.restarts, 4)
  assert.deepEqual(data.alerts, [])
  assert.deepEqual(data.services, { cpu: 10, ram: 900 })
  assert.deepEqual(data.agents, { cpu: 12, ram: 100 })
  assert.deepEqual(data.groups.map(g => g.running), [1, 1, 1, 1])
  assert.deepEqual(data.rows.map(r => r.name), ['Agents', 'Infrastructure', 'Core', 'Optional'])
  assert.deepEqual(byResource(data.rows, 'memoryBytes').map(r => r.name), ['Optional', 'Infrastructure', 'Core', 'Agents'])
})

test('restarting and stopped containers take priority over unhealthy running containers', () => {
  const data = serverSummary([{ ...row('Optional', 0, null), health: 'unhealthy' },
    { ...row('Agents', null, null), state: 'exited' }, { ...row('Core', null, null), state: 'restarting' }])
  assert.deepEqual(data.alerts.map(warning), ['Restarting', 'Stopped', 'Health check failing'])
  assert.equal(data.running, 1)
  assert.equal(data.groups[3].warning, true)
  assert.deepEqual(data.agents, { cpu: null, ram: null })
  assert.deepEqual(data.services, { cpu: 0, ram: null })
})

test('missing samples are not zeros and unavailable inventory is not healthy', () => {
  assert.match(serverSummary(null).note, /Loading/)
  assert.match(serverSummary(null, 'failure').note, /unavailable/)
  assert.match(serverSummary([row('Setup', 0, 0)]).note, /No containers/)
  assert.deepEqual(serverSummary([row('Agents', null, null)]).agents, { cpu: null, ram: null })
})
