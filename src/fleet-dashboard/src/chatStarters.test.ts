import { test } from 'node:test'
import assert from 'node:assert/strict'
import { chatStarters } from './chatStarters.ts'

test('direct starters need no mentions; room starters address available agents', () => {
  const direct = chatStarters()
  assert.equal(new Set(direct).size, 3)
  assert.ok(direct.every(prompt => !prompt.includes('@')))
  const mentions = (agents: string[]) => chatStarters(agents).map(prompt => prompt.split(' ')[0])
  assert.deepEqual(mentions(['lead', 'reviewer']), ['@lead', '@reviewer', '@all'])
  assert.deepEqual(mentions(['lead']), ['@lead', '@lead', '@lead'])
  assert.deepEqual(chatStarters([]), [])
})
