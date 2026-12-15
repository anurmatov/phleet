import { test } from 'node:test'
import assert from 'node:assert/strict'
import {
  SSH_KEY_KIND, STATIC_KIND,
  agentSummary, bindingBody, emptyForm, formFor, splitList, statusProblem, withKind,
  type SecretBinding, type SecretBindingsStatus,
} from './secretBindings.ts'

const binding = (over: Partial<SecretBinding> = {}): SecretBinding => ({
  envKeyName: 'EXAMPLE_API_KEY', kind: 'static', hosts: ['api.example.test'], headerName: 'Authorization',
  exposeAs: ['EXAMPLE_API_KEY'], appIdEnvKey: null, agentAttachable: false, valuePresent: true,
  agents: [], pendingReprovision: [], ...over,
})

const status = (over: Partial<SecretBindingsStatus> = {}): SecretBindingsStatus => ({
  enabled: true, fault: null, subnet: '10.213.96.0/22', address: '10.213.96.2', caPresent: true, bindings: [], ...over,
})

test('splitList accepts commas, spaces and newlines and drops blanks', () => {
  assert.deepEqual(splitList(' api.example.test,\n other.example.test  third.example.test ,, '),
    ['api.example.test', 'other.example.test', 'third.example.test'])
  assert.deepEqual(splitList('   '), [])
})

test('bindingBody lowercases hosts, defaults the header and ignores a stale App ID', () => {
  const body = bindingBody({ ...emptyForm(), envKeyName: 'K', hosts: 'API.Example.test', headerName: ' ', appIdEnvKey: 'IGNORED' })
  assert.deepEqual(body, {
    kind: 'static', hosts: ['api.example.test'], headerName: 'Authorization', exposeAs: [], appIdEnvKey: null, agentAttachable: false,
  })
})

test('formFor shows the default exposure as blank and a custom one as typed', () => {
  assert.equal(formFor(binding()).exposeAs, '')
  assert.equal(formFor(binding({ exposeAs: ['GH_TOKEN', 'GITHUB_TOKEN'] })).exposeAs, 'GH_TOKEN, GITHUB_TOKEN')
  assert.equal(formFor(binding({ hosts: ['a.example.test', 'b.example.test'] })).hosts, 'a.example.test, b.example.test')
})

test('statusProblem names the first thing that stops placeholders from working', () => {
  assert.equal(statusProblem(status()), null)
  assert.match(statusProblem(status({ enabled: false }))!, /fleet-secrets/)
  assert.match(statusProblem(status({ caPresent: false }))!, /CA/)
  assert.equal(statusProblem(status({ enabled: false, fault: 'secret_proxy_subnet_invalid: x' })), 'secret_proxy_subnet_invalid: x')
})

test('agentSummary lists the agents and counts those still to reprovision', () => {
  assert.equal(agentSummary(binding()), 'no agent references it')
  const two = binding({
    agents: [{ agent: 'agent1', placeholderHeld: true }, { agent: 'agent2', placeholderHeld: false }],
    pendingReprovision: ['agent2'],
  })
  assert.equal(agentSummary(two), 'agent1, agent2 (1 to reprovision)')
  assert.equal(agentSummary({ ...two, pendingReprovision: [] }), 'agent1, agent2')
})

test('an SSH key binding sends destinations and host key lines, and nothing a header binding has', () => {
  const form = withKind({
    ...emptyForm(), envKeyName: 'SSH_KEY_EXAMPLE', hosts: 'Deploy@Build.example.test', headerName: 'X-Api-Key', exposeAs: 'TOKEN',
  }, SSH_KEY_KIND)
  const body = bindingBody({ ...form, knownHosts: '\n build.example.test ssh-ed25519 AAAAsynthetic \n\n' })

  assert.deepEqual(body, {
    kind: 'ssh_key',
    hosts: ['deploy@build.example.test'],
    knownHosts: ['build.example.test ssh-ed25519 AAAAsynthetic'],
    agentAttachable: false,
  })
})

test('formFor shows an SSH key with its host keys and no exposed name', () => {
  const form = formFor(binding({
    kind: SSH_KEY_KIND, hosts: ['deploy@build.example.test'], exposeAs: [],
    knownHosts: ['build.example.test ssh-ed25519 AAAAsynthetic', 'build.example.test ssh-rsa AAAAother'],
  }))

  assert.equal(form.exposeAs, '')
  assert.equal(form.knownHosts, 'build.example.test ssh-ed25519 AAAAsynthetic\nbuild.example.test ssh-rsa AAAAother')
})

test('leaving the SSH kind drops the host keys', () => {
  const ssh = { ...withKind(emptyForm(), SSH_KEY_KIND), knownHosts: 'build.example.test ssh-ed25519 AAAAsynthetic' }

  assert.equal(withKind(ssh, STATIC_KIND).knownHosts, '')
  assert.equal(withKind(ssh, STATIC_KIND).knownHosts, '')
  assert.equal('knownHosts' in bindingBody(withKind(ssh, STATIC_KIND)), false)
})
