import { test } from 'node:test'
import assert from 'node:assert/strict'
import { intakeProblem, intakeTokenFrom, takeIntakeToken } from './secretIntake.ts'

const token = 'A'.repeat(42) + '_'

function history() {
  const calls: string[] = []
  return { calls, replaceState: (_data: unknown, _unused: string, url?: string | URL | null) => { calls.push(String(url)) } }
}

test('only a well-formed #intake= fragment yields a token', () => {
  assert.equal(intakeTokenFrom(`#intake=${token}`), token)
  for (const hash of ['', '#', `#intake=${token}x`, `#intake=${token.slice(1)}`, `#signin=${token}`, `#intake=${token}&x=1`, '#intake=+/+/'])
    assert.equal(intakeTokenFrom(hash), null, hash)
})

test('the fragment leaves the address bar before anything else, valid or not, and the rest of the URL stays', () => {
  const h = history()
  assert.equal(takeIntakeToken({ pathname: '/secret-intake', search: '', hash: `#intake=${token}` }, h), token)
  assert.deepEqual(h.calls, ['/secret-intake'])

  const bad = history()
  assert.equal(takeIntakeToken({ pathname: '/secret-intake', search: '?a=1', hash: '#intake=short' }, bad), null)
  assert.deepEqual(bad.calls, ['/secret-intake?a=1'])

  const other = history()
  assert.equal(takeIntakeToken({ pathname: '/', search: '', hash: '#signin=abc' }, other), null)
  assert.deepEqual(other.calls, [], 'another fragment is left to its own owner')
})

test('every refusal reads as what it means, and none echoes a value', () => {
  assert.match(intakeProblem(404), /already used, it expired/)
  assert.match(intakeProblem(403), /Only the owner/)
  assert.match(intakeProblem(409), /already exists/)
  assert.match(intakeProblem(400, 'secret_intake_value_invalid: paste an unencrypted OpenSSH or PEM private key'), /^The value was not accepted: paste an unencrypted/)
  assert.equal(intakeProblem(400, 'secret_intake_request_invalid'), 'The request was not accepted.')
  assert.match(intakeProblem(503), /could not be saved/)
})

test('a code that cannot be sent or is not accepted reads as what to do next', async () => {
  const { codeProblem, requestCodeProblem } = await import('./secretIntake.ts')
  assert.match(requestCodeProblem(403), /not turned on/)
  assert.match(requestCodeProblem(429), /already sent/)
  assert.match(requestCodeProblem(503), /could not be sent/)
  assert.match(requestCodeProblem(404), /not valid/)
  assert.match(codeProblem(403), /wrong or has expired/)
  assert.match(codeProblem(503), /not available/)
})
