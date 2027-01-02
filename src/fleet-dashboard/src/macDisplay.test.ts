import { test } from 'node:test'
import assert from 'node:assert/strict'
import { frameState, pollDelay } from './macDisplay.ts'

test('only visible, idle panels poll and reopening respects the two Hz cap', () => {
  assert.equal(pollDelay(false, true, false, 0, 900), null)
  assert.equal(pollDelay(true, false, false, 0, 900), null)
  assert.equal(pollDelay(true, true, true, 0, 900), null)
  assert.equal(pollDelay(true, true, false, 400, 400.5), 500)
  assert.equal(pollDelay(true, true, false, 400, 900), 0)
})

test('only sequenced JPEGs show pixels', () => {
  assert.equal(frameState(200, 'image/jpeg', '42'), 'frame')
  assert.equal(frameState(204, null, null), 'Waiting for Mac sharing')
  assert.equal(frameState(502, 'image/jpeg', '42'), 'Mac unavailable')
  assert.equal(frameState(200, 'text/html', '42'), 'Mac unavailable')
  assert.equal(frameState(200, 'image/jpeg', null), 'Mac unavailable')
})
