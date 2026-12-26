import { test } from 'node:test'
import assert from 'node:assert/strict'
import type { Actor, Reaction, WireEvent } from './chatProtocol'
import { NO_REACTIONS, applyChanges, applyPage, applySnapshot, reactionsOn, type Reactions } from './chatReactions.ts'

const owner: Actor = { kind: 'user', id: 'owner', name: 'Owner' }
const alpha: Actor = { kind: 'agent', id: 'alpha', name: 'alpha' }

const message = (seq: number, kind = 'submission.text'): WireEvent =>
  ({ eventId: `e${seq}`, seq, kind, emittedAt: null, identity: { submissionId: `S${seq}` }, payload: { text: `m${seq}` } })
const change = (seq: number, target: string, action: 'add' | 'remove', emoji = '👍', actor = owner): WireEvent =>
  ({ eventId: `e${seq}`, seq, kind: 'reaction.updated', emittedAt: null, identity: { submissionId: '' }, payload: { targetEventId: target, emoji, action, actor } })
/** A page of history that spoke at `asOfSeq`. */
const page = (asOfSeq: number | null, events: WireEvent[], on: Record<string, Reaction[]> = {}) =>
  ({ events, reactions: new Map(Object.entries(on)), reactionsAsOfSeq: asOfSeq })
const thumb = (...actors: Actor[]): Reaction[] => [{ emoji: '👍', actors }]
/** What is on a message, as `emoji who who`. */
const on = (reactions: Reactions, eventId: string) => reactionsOn(reactions, eventId).map(r => [r.emoji, ...r.actors.map(a => a.id)].join(' '))

test('changes are applied in seq order, one chip per emoji in the order each first appeared', () => {
  let held = applyChanges(NO_REACTIONS, [change(2, 'e1', 'add'), change(3, 'e1', 'add', '🎉', alpha), change(4, 'e1', 'add', '👍', alpha)])
  assert.deepEqual(on(held, 'e1'), ['👍 owner alpha', '🎉 alpha'])
  held = applyChanges(held, [change(5, 'e1', 'remove')])
  assert.deepEqual(on(held, 'e1'), ['🎉 alpha', '👍 alpha'])
  // Heard twice, or late, changes nothing.
  assert.equal(applyChanges(held, [change(5, 'e1', 'remove'), change(2, 'e1', 'add')]), held)
  assert.deepEqual(on(held, 'e2'), [])
})

test('a delayed page cannot undo a newer change from the stream, whichever way it went', () => {
  // The page was read at 10; the stream then said at 11 and 12 what it does not know.
  let held = applyChanges(NO_REACTIONS, [change(11, 'e1', 'remove'), change(12, 'e2', 'add', '🎉', alpha)])
  held = applyPage(held, page(10, [message(1), message(2)], { e1: thumb(owner, alpha) }))
  assert.deepEqual(on(held, 'e1'), ['👍 alpha'], 'the one taken off stays off, and the other of the page is shown')
  assert.deepEqual(on(held, 'e2'), ['🎉 alpha'], 'the one put on stays on')
})

test('a change the page already counted does nothing when it comes after it', () => {
  const held = applyPage(NO_REACTIONS, page(10, [message(1), message(2)], { e2: thumb(owner) }))
  // e1 had a reaction put on at 5 and taken off at 6; e2 had its own taken off and put on again.
  const later = applyChanges(held, [change(5, 'e1', 'add'), change(8, 'e2', 'remove')])
  assert.equal(later, held)
  assert.deepEqual(on(later, 'e1'), [])
  assert.deepEqual(on(later, 'e2'), ['👍 owner'])
  // The changes a page carries itself are no different.
  assert.deepEqual(on(applyPage(NO_REACTIONS, page(10, [message(1), change(5, 'e1', 'add')])), 'e1'), [])
})

test('a page speaks for every message on it: one without reactions has none, and older news cannot bring them back', () => {
  const before = applyPage(NO_REACTIONS, page(5, [message(1), message(2, 'turn.final')], { e1: thumb(owner), e2: thumb(alpha) }))
  assert.deepEqual([on(before, 'e1'), on(before, 'e2')], [['👍 owner'], ['👍 alpha']])

  // The last reaction of both was taken off meanwhile: the page has no reactions at all.
  const cleared = applyPage(before, page(9, [message(1), message(2, 'turn.final')]))
  assert.deepEqual([on(cleared, 'e1'), on(cleared, 'e2')], [[], []])

  // Neither a page read earlier nor the event that put it on changes that.
  assert.equal(applyPage(cleared, page(7, [message(1)], { e1: thumb(owner) })), cleared)
  assert.equal(applyChanges(cleared, [change(4, 'e1', 'add')]), cleared)
  // A new one does.
  assert.deepEqual(on(applyChanges(cleared, [change(10, 'e1', 'add', '👀')]), 'e1'), ['👀 owner'])
})

test('a page says nothing about messages that are not on it', () => {
  const held = applyPage(NO_REACTIONS, page(5, [message(1)], { e1: thumb(owner) }))
  const more = applyPage(held, page(20, [message(15)]))
  assert.deepEqual(on(more, 'e1'), ['👍 owner'])
  // So the change that took it off, between the two, still counts.
  assert.deepEqual(on(applyChanges(more, [change(12, 'e1', 'remove')]), 'e1'), [])
})

test('a chat service without reactions says nothing, and its page changes nothing', () => {
  const held = applyChanges(NO_REACTIONS, [change(3, 'e1', 'add')])
  assert.equal(applyPage(held, page(null, [message(1)])), held)
})

test('the answer to a write is that one message as it stands', () => {
  const held = applyChanges(NO_REACTIONS, [change(3, 'e1', 'add'), change(8, 'e1', 'add', '🎉', alpha)])
  const answered = applySnapshot(held, 'e1', [{ emoji: '👀', actors: [owner] }], 7)
  assert.deepEqual(on(answered, 'e1'), ['👀 owner', '🎉 alpha'])
  // The stream then brings the same change: nothing moves.
  assert.equal(applyChanges(answered, [change(7, 'e1', 'add', '👀')]), answered)
})

test('a change that cannot be read is no change', () => {
  const odd = (payload: Record<string, unknown>) => applyChanges(NO_REACTIONS, [{ ...message(2, 'reaction.updated'), payload }])
  assert.equal(odd({}), NO_REACTIONS)
  assert.equal(odd({ targetEventId: 'e1', emoji: '👍', action: 'add' }), NO_REACTIONS)
  assert.equal(odd({ targetEventId: 'e1', emoji: '👍', action: 'flip', actor: owner }), NO_REACTIONS)
  assert.equal(odd({ targetEventId: 'e1', emoji: '', action: 'add', actor: owner }), NO_REACTIONS)
})
