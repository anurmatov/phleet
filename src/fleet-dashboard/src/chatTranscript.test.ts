import { test } from 'node:test'
import assert from 'node:assert/strict'
import type { WireEvent } from './chatProtocol'
import {
  GAP_TEXT, agoLabel, applyEvents, attachmentWords, applyGap, cardHolding, cardId, dayKey, dayLabel, emptyTranscript, excerpt, foldSteps, formatElapsed,
  isTurnRunning, linesOf, prependEvents, quotedBy, replyNote, statusLabel, stepsLabel, tailTranscript, withoutDeleted, type Transcript, type TurnCard,
} from './chatTranscript.ts'

/** An event as catch-up or the stream delivers it. */
function ev(seq: number, kind: string, submissionId = '', payload: Record<string, unknown> = {}, emittedAt: number | null = null): WireEvent {
  return { eventId: `e${seq}`, seq, kind, emittedAt, identity: { submissionId }, payload }
}

function fold(...events: WireEvent[]): Transcript {
  return applyEvents(emptyTranscript(), events)
}

const steps = (turn: TurnCard | null) => turn?.steps.map(s => (s.type === 'tool' ? s.tool : `“${s.text}”`)).join(' ')
const shapes = (t: Transcript) => t.entries.map(e =>
  (e.type === 'system' ? `system:${e.tone}:${e.text}` : e.type === 'turn' ? `turn:${steps(e.turn)}` : `${e.type}:${e.text}`))
const tool = (seq: number, submissionId: string, toolName: string, at: number | null = null) =>
  ev(seq, 'turn.progress', submissionId, { activity: 'tool', toolName }, at)

test('one exchange: the message, a running turn with a tool, then the answer', () => {
  let t = fold(
    ev(1, 'submission.text', 'S1', { text: 'What is **up**?' }),
    ev(2, 'turn.started', 'S1'),
    ev(3, 'submission.accepted', 'S1', { disposition: 'ran' }),
    ev(4, 'turn.progress', 'S1', { activity: 'tool', toolName: 'Bash' }),
  )
  assert.equal(isTurnRunning(t), true)
  assert.equal(t.turn?.tool, 'Bash')
  assert.equal(t.status.S1, 'working')

  t = applyEvents(t, [ev(5, 'turn.final', 'S1', {
    text: 'All **good**.', completion: 'completed', isPartial: false, truncated: false, mergedSubmissionIds: ['S1'],
  })])
  assert.deepEqual(shapes(t), ['you:What is **up**?', 'turn:Bash', 'agent:All **good**.'])
  assert.equal(t.status.S1, 'answered')
  assert.equal(isTurnRunning(t), false)
  assert.equal(t.turn, null)
  assert.equal(t.lastSeq, 5)
})

test('typing progress shows working without a tool name', () => {
  const t = fold(ev(1, 'turn.started', 'S1'), ev(2, 'turn.progress', 'S1', { activity: 'typing' }))
  assert.deepEqual([t.turn?.tool, t.turn?.steps], [null, []])
})

test('a new turn does not inherit the tool an earlier one was using', () => {
  // Progress with no terminal seen for it (history began mid-turn), then a new turn starts.
  const t = fold(ev(1, 'turn.progress', 'S0', { activity: 'tool', toolName: 'Bash' }), ev(2, 'turn.started', 'S1'))
  assert.deepEqual([t.turn?.submissionId, t.turn?.tool, t.turn?.steps], ['S1', null, []])
  assert.deepEqual(shapes(t), ['turn:Bash'])
})

test('events at or below the cursor are repeats and change nothing; the input is never modified', () => {
  const before = fold(ev(1, 'submission.text', 'S1', { text: 'hi' }), ev(2, 'turn.started', 'S1'))
  const snapshot = JSON.stringify(before)
  assert.equal(applyEvents(before, [ev(1, 'submission.text', 'S1', { text: 'hi' }), ev(2, 'turn.started', 'S1')]), before)

  const after = applyEvents(before, [ev(2, 'turn.started', 'S1'), ev(3, 'turn.final', 'S1', { text: 'yo', completion: 'completed' })])
  assert.notEqual(after, before)
  assert.equal(JSON.stringify(before), snapshot)
  assert.deepEqual(shapes(after), ['you:hi', 'agent:yo'])
})

test('a message folded into the running turn is closed by that turn’s answer, which names only the host', () => {
  const t = fold(
    ev(1, 'submission.text', 'A', { text: 'first' }),
    ev(2, 'turn.started', 'A'),
    ev(3, 'submission.text', 'B', { text: 'and also' }),
    ev(4, 'submission.accepted', 'B', { disposition: 'injected' }),
    ev(5, 'turn.final', 'A', { text: 'both answered', completion: 'completed', mergedSubmissionIds: ['A'] }),
  )
  assert.equal(t.status.A, 'answered')
  assert.equal(t.status.B, 'answered')
  assert.equal(isTurnRunning(t), false)
  // In seq order: both messages, then the one answer.
  assert.deepEqual(shapes(t), ['you:first', 'you:and also', 'agent:both answered'])
})

test('turn.error carries no merged list, and still closes what was folded into the turn', () => {
  const t = fold(
    ev(1, 'turn.started', 'A'),
    ev(2, 'submission.accepted', 'B', { disposition: 'injected' }),
    ev(3, 'turn.error', 'A', { code: 'executor_error', message: 'The turn failed.' }),
  )
  assert.equal(t.status.A, 'failed')
  assert.equal(t.status.B, 'failed')
  assert.equal(isTurnRunning(t), false)
  assert.deepEqual(shapes(t), ['system:error:The turn failed.'])
})

test('mergedSubmissionIds close every known submission; an id never seen is not invented', () => {
  const t = fold(
    ev(1, 'submission.text', 'A', { text: 'one' }),
    ev(2, 'submission.accepted', 'A', { disposition: 'queued' }),
    ev(3, 'submission.text', 'B', { text: 'two' }),
    ev(4, 'turn.started', 'B'),
    ev(5, 'turn.final', 'B', { text: 'ok', completion: 'completed', mergedSubmissionIds: ['A', 'B', 'ghost'] }),
  )
  assert.equal(t.status.A, 'answered')
  assert.equal(t.status.B, 'answered')
  assert.equal('ghost' in t.status, false)
  assert.equal(isTurnRunning(t), false)
})

test('a queued message waits, then runs, then is answered', () => {
  let t = fold(ev(1, 'submission.text', 'A', { text: 'later please' }), ev(2, 'submission.accepted', 'A', { disposition: 'queued', queuePosition: 1 }))
  assert.equal(t.status.A, 'waiting')
  assert.equal(statusLabel(t.status.A), 'Waiting — the agent is busy with something else')
  assert.equal(isTurnRunning(t), false)
  t = applyEvents(t, [ev(3, 'turn.started', 'A')])
  assert.equal(t.status.A, 'working')
  assert.equal(statusLabel(t.status.A), null)
  t = applyEvents(t, [ev(4, 'turn.final', 'A', { text: 'done', completion: 'completed' })])
  assert.equal(t.status.A, 'answered')
})

test('a message that was not run says so, and a late acceptance does not reopen it', () => {
  const full = fold(ev(1, 'submission.accepted', 'A', { disposition: 'queue_full' }))
  assert.equal(statusLabel(full.status.A), 'Not run — the agent’s queue was full')
  const dropped = fold(ev(1, 'submission.accepted', 'A', { disposition: 'dropped' }), ev(2, 'turn.started', 'A'))
  assert.equal(dropped.status.A, 'dropped')
  assert.equal(statusLabel(dropped.status.A), 'Not run — the agent dropped it')
  assert.equal(isTurnRunning(dropped), false)

  const answered = fold(
    ev(1, 'turn.started', 'A'),
    ev(2, 'turn.final', 'A', { text: 'x', completion: 'completed' }),
    ev(3, 'submission.accepted', 'A', { disposition: 'ran' }),
  )
  assert.equal(answered.status.A, 'answered')
  assert.equal(isTurnRunning(answered), false)
})

test('the first terminal wins; a second one does not relabel the submission', () => {
  const t = fold(
    ev(1, 'turn.started', 'A'),
    ev(2, 'turn.canceled', 'A', { reason: 'user', mergedSubmissionIds: ['A'] }),
    ev(3, 'turn.outcome_unknown', 'A', { reason: 'attempt_abandoned' }),
  )
  assert.equal(t.status.A, 'canceled')
})

test('a terminal naming no submission closes the running one', () => {
  const t = fold(ev(1, 'turn.started', 'A'), ev(2, 'turn.outcome_unknown', '', { reason: 'turn_reaped' }))
  assert.equal(t.status.A, 'unknown')
  assert.equal(isTurnRunning(t), false)
  assert.equal(t.host, null)
})

test('history that begins mid-turn: a folded message whose host was never seen is closed by the next terminal', () => {
  const t = fold(
    ev(40, 'submission.accepted', 'B', { disposition: 'injected' }),
    ev(41, 'turn.final', 'A', { text: 'answer', completion: 'completed', mergedSubmissionIds: ['A'] }),
  )
  assert.equal(t.status.B, 'answered')
  assert.equal(t.status.A, 'answered')
  assert.equal(isTurnRunning(t), false)
  assert.deepEqual(shapes(t), ['agent:answer'])
})

test('answers that need a word: shortened, partial, unfinished, empty', () => {
  assert.equal(replyNote({ text: 'x', completion: 'completed', truncated: true }), 'This answer was shortened.')
  assert.equal(replyNote({ text: 'x', completion: 'completed', isPartial: true }), 'This answer is partial.')
  assert.equal(replyNote({ text: 'x', completion: 'incomplete' }), 'This turn did not finish normally.')
  assert.equal(replyNote({ text: '', completion: 'idle' }), 'The agent had nothing to add.')
  assert.equal(replyNote({ text: '  ', completion: 'completed' }), 'No answer was produced.')
  assert.equal(replyNote({ text: 'fine', completion: 'completed', isPartial: false, truncated: false }), null)

  const t = fold(ev(1, 'turn.started', 'A'), ev(2, 'turn.final', 'A', { text: '', completion: 'idle' }))
  assert.deepEqual(t.entries, [{ type: 'agent', key: 'e2', seq: 2, at: null, text: '', note: 'The agent had nothing to add.' }])
})

test('a turn that only reacted closes its message and its card, and shows no answer (#878)', () => {
  const t = fold(
    ev(1, 'submission.text', 'A', { text: 'thanks' }), ev(2, 'turn.started', 'A'), tool(3, 'A', 'set_reaction'),
    ev(4, 'turn.final', 'A', { text: '', completion: 'idle', reactionOnly: true, mergedSubmissionIds: [] }),
  )
  assert.deepEqual(shapes(t), ['you:thanks', 'turn:set_reaction'])
  assert.equal(t.status.A, 'answered')
  assert.equal(isTurnRunning(t), false)
  // Text is always shown, whatever the mark says.
  assert.deepEqual(shapes(fold(ev(1, 'turn.final', 'A', { text: 'done', completion: 'idle', reactionOnly: true }))), ['agent:done'])
})

test('a reaction moves the cursor and nothing else: no line, no lane, no turn (#878)', () => {
  const alpha = { kind: 'agent' as const, id: 'alpha', name: 'alpha' }
  const t = fold(
    ev(1, 'submission.text', 'A', { text: 'hi' }),
    { ...ev(2, 'reaction.updated', '', { targetEventId: 'e1', emoji: '👍', action: 'add', actor: alpha }), actor: alpha },
  )
  assert.equal(t.lastSeq, 2)
  assert.deepEqual(shapes(t), ['you:hi'])
  assert.equal(t.agents.size, 0)
  assert.equal(isTurnRunning(t), false)
})

test('stopped, canceled by the operator, unconfirmed, refused, and a notice each get their line', () => {
  const t = fold(
    ev(1, 'turn.started', 'A'),
    ev(2, 'turn.canceled', 'A', { reason: 'user', mergedSubmissionIds: ['A'] }),
    ev(3, 'turn.started', 'B'),
    ev(4, 'turn.canceled', 'B', { reason: 'operator', mergedSubmissionIds: ['B'] }),
    ev(5, 'turn.started', 'C'),
    ev(6, 'turn.notice', 'C', { text: 'An image sent with this message is unavailable and was not included.' }),
    ev(7, 'turn.outcome_unknown', 'C', { reason: 'attempt_abandoned' }),
    ev(8, 'protocol.rejected', '', { code: 'payload_too_large', message: 'The submission exceeds the maximum accepted size.' }),
  )
  assert.deepEqual(shapes(t), [
    'system:info:Stopped.',
    'system:info:Stopped by the operator.',
    'system:info:An image sent with this message is unavailable and was not included.',
    'system:warn:The outcome could not be confirmed: the agent may have run this in full, in part, or not at all.',
    'system:error:The submission exceeds the maximum accepted size.',
  ])
  assert.equal(t.status.C, 'unknown')
})

test('a cancel acknowledgement is recorded; with nothing running it says so and no terminal is invented', () => {
  const t = fold(ev(1, 'submission.text', 'A', { text: 'hi' }), ev(2, 'control.ack', 'X', { target: 'cancel', accepted: true, hadRunningTask: false }))
  assert.equal(t.lastAckSeq, 2)
  assert.deepEqual(shapes(t), ['you:hi', 'system:info:Nothing was running to stop.'])
  assert.equal(t.status.A, 'sent')

  const running = fold(ev(1, 'turn.started', 'A'), ev(2, 'control.ack', 'X', { target: 'cancel', accepted: true, hadRunningTask: true }))
  assert.equal(running.lastAckSeq, 2)
  assert.equal(running.entries.length, 0)
  assert.equal(isTurnRunning(running), true)
})

test('a late reaction-only terminal has no recovered bubble, but a real answer is shown', () => {
  const t = fold(
    ev(1, 'turn.recovered_answer', 'A', { text: '', reactionOnly: true }),
    ev(2, 'turn.recovered_answer', 'B', { text: 'real reply', reactionOnly: true }),
  )
  assert.deepEqual(shapes(t), ['agent:real reply'])
})

test('a recovered answer is shown as the agent’s, labelled', () => {
  const t = fold(ev(1, 'turn.recovered_answer', '', { text: 'from before', truncated: false }))
  assert.deepEqual(t.entries, [{ type: 'agent', key: 'e1', seq: 1, at: null, text: 'from before', note: 'Recovered from an earlier turn.' }])
})

test('a message the agent sent first has no label and leaves the running turn to its own answer', () => {
  const during = fold(
    ev(1, 'submission.text', 'A', { text: 'hi' }),
    ev(2, 'turn.started', 'A'),
    ev(3, 'turn.recovered_answer', '', { text: 'by the way', proactive: true }),
  )
  assert.deepEqual(during.entries.at(-1), { type: 'agent', key: 'e3', seq: 3, at: null, text: 'by the way', note: null })
  assert.equal(isTurnRunning(during), true)

  const after = applyEvents(during, [ev(4, 'turn.final', 'A', { text: 'done' })])
  assert.equal(isTurnRunning(after), false)
  assert.equal(after.status.A, 'answered')
  assert.deepEqual(shapes(after), ['you:hi', 'agent:by the way', 'agent:done'])
})

test('expired history is shown once, before what follows it', () => {
  let t = applyGap(emptyTranscript(), { fromSeq: 1, toSeq: 9 })
  t = applyGap(t, { fromSeq: 1, toSeq: 9 })
  t = applyEvents(t, [ev(10, 'submission.text', 'A', { text: 'still here' })])
  assert.deepEqual(shapes(t), [`system:warn:${GAP_TEXT}`, 'you:still here'])
})

test('kinds this page does not render move the cursor and nothing else', () => {
  const t = fold(ev(1, 'something.new', 'A', { x: 1 }))
  assert.equal(t.lastSeq, 1)
  assert.equal(t.entries.length, 0)
  assert.deepEqual(t.status, {})
})

// ── times, files and the trail of tools ─────────────────────────────────────

test('entries carry when they were written, and a message carries its files', () => {
  const at = Date.UTC(2026, 10, 14, 9, 30)
  const t = fold(
    ev(1, 'submission.text', 'A', {
      text: '', attachments: [{ attachmentId: '01JA', kind: 'image', contentType: 'image/png', byteSize: 10, fileName: 'shot.png' }],
    }, at),
    ev(2, 'turn.started', 'A', {}, at + 1000),
    ev(3, 'turn.final', 'A', { text: 'seen', completion: 'completed' }, at + 5000),
  )
  assert.deepEqual(t.entries[0], {
    type: 'you', key: 'e1', seq: 1, at, submissionId: 'A', text: '',
    attachments: [{ attachmentId: '01JA', kind: 'image', contentType: 'image/png', byteSize: 10, fileName: 'shot.png' }],
  })
  assert.equal(t.entries[1].at, at + 5000)
  // A message without files has an empty list, never a missing one.
  assert.deepEqual(fold(ev(1, 'submission.text', 'A', { text: 'hi' })).entries[0], {
    type: 'you', key: 'e1', seq: 1, at: null, submissionId: 'A', text: 'hi', attachments: [],
  })
})

test('a running turn remembers when it started and the tools it has used; its end forgets both', () => {
  const at = Date.UTC(2026, 10, 14, 9, 30)
  let t = fold(
    ev(1, 'submission.text', 'A', { text: 'go' }),
    ev(2, 'turn.started', 'A', {}, at),
    ev(3, 'turn.progress', 'A', { activity: 'tool', toolName: 'Read' }),
    ev(4, 'turn.progress', 'A', { activity: 'tool', toolName: 'Read' }),
    ev(5, 'turn.progress', 'A', { activity: 'typing' }),
    ev(6, 'turn.progress', 'A', { activity: 'tool', toolName: 'Bash' }),
  )
  assert.equal(t.turn?.startedAt, at)
  assert.equal(steps(t.turn), 'Read Read Bash')
  assert.deepEqual(foldSteps(t.turn!.steps).map(f => [f.step.type === 'tool' && f.step.tool, f.count]), [['Read', 2], ['Bash', 1]])
  assert.equal(stepsLabel(t.turn!), '3 steps')

  t = applyEvents(t, [ev(7, 'turn.final', 'A', { text: 'done', completion: 'completed' })])
  assert.equal(t.turn, null)

  // A new turn starts its own card: a tool of the last one is not this one's.
  t = applyEvents(t, [ev(8, 'turn.started', 'B', {}, at + 60_000)])
  assert.deepEqual([t.turn?.startedAt, t.turn?.steps], [at + 60_000, []])
})

// ── a turn's card (#876) ────────────────────────────────────────────────────

test('AC16: every ending closes the card right above what it says; a turn without steps leaves none', () => {
  const at = Date.UTC(2026, 10, 14, 9, 30)
  const endings: [string, Record<string, unknown>, string][] = [
    ['turn.final', { text: 'Done.', completion: 'completed' }, 'agent:Done.'],
    ['turn.error', { message: 'It broke.' }, 'system:error:It broke.'],
    ['turn.canceled', { reason: 'user' }, 'system:info:Stopped.'],
    ['turn.outcome_unknown', { reason: 'turn_reaped' },
      'system:warn:The outcome could not be confirmed: the agent may have run this in full, in part, or not at all.'],
  ]
  for (const [kind, payload, said] of endings) {
    const events = [
      ev(1, 'submission.text', 'A', { text: 'go' }), ev(2, 'turn.started', 'A', {}, at),
      ev(3, 'turn.message', 'A', { text: 'Looking.' }, at + 1000), tool(4, 'A', 'Read', at + 2000),
      // A message that arrives while the turn runs stays above its card.
      ev(5, 'submission.text', 'B', { text: 'and this' }), ev(6, 'submission.accepted', 'B', { disposition: 'injected' }),
      ev(7, kind, 'A', payload, at + 130_000),
    ]
    const live = fold(...events.slice(0, 6))
    assert.deepEqual([shapes(live), steps(live.turn)], [['you:go', 'you:and this'], '“Looking.” Read'], kind)
    const t = applyEvents(live, events.slice(6))
    assert.deepEqual(shapes(t), ['you:go', 'you:and this', 'turn:“Looking.” Read', said], kind)
    const card = t.entries[2]
    assert.ok(card.type === 'turn')
    assert.deepEqual([card.turn.startedAt, card.at, card.turn.tool, stepsLabel(card.turn)], [at, at + 130_000, null, '2 steps'])
    // The same after a reload, from the stored events.
    assert.deepEqual(fold(...events), t)

    assert.deepEqual(shapes(fold(ev(1, 'turn.started', 'A'), ev(2, 'turn.progress', 'A', { activity: 'typing' }), ev(3, kind, 'A', payload))), [said])
  }
})

test('a turn resumed after its process ended goes on in its card; a follow-up answered next has its own', () => {
  const t = fold(
    ev(1, 'turn.started', 'A', {}, 1000), tool(2, 'A', 'Read'),
    ev(3, 'turn.started', 'A', {}, 5000), tool(4, 'A', 'Edit'),
    ev(5, 'turn.final', 'A', { text: 'one', completion: 'completed' }),
    ev(6, 'turn.started', 'B', {}, 6000), tool(7, 'B', 'Bash'),
    // The agent's typing keeps naming the message it started with.
    ev(8, 'turn.progress', 'A', { activity: 'typing' }),
  )
  assert.deepEqual(shapes(t), ['turn:Read Edit', 'agent:one'])
  assert.ok(t.entries[0].type === 'turn')
  assert.equal(t.entries[0].turn.startedAt, 1000)
  assert.deepEqual([t.turn?.submissionId, steps(t.turn), t.turn?.tool], ['B', 'Bash', 'Bash'])

  // Opened inside B's turn, the page never saw A end: its typing does not break B's card in two.
  const cut = tailTranscript([
    tool(50, 'B', 'Read'), ev(51, 'turn.progress', 'A', { activity: 'typing' }), tool(52, 'B', 'Bash'),
    ev(53, 'turn.final', 'B', { text: 'two', completion: 'completed' }),
  ], true)
  assert.deepEqual(shapes(cut), ['turn:Read Bash', 'agent:two'])
})

test('an older turn whose tools expired shows its messages and time, without a step count', () => {
  const at = Date.UTC(2026, 10, 1, 9, 0)
  const turn = (seqs: number[]) => fold(...[
    ev(1, 'submission.text', 'A', { text: 'go' }, at), ev(2, 'turn.started', 'A', {}, at),
    ev(3, 'turn.message', 'A', { text: 'Looking.' }, at + 1000), tool(4, 'A', 'Read', at + 1000), tool(5, 'A', 'Grep', at + 2000),
    ev(6, 'turn.message', 'A', { text: 'Fixing.' }, at + 3000), tool(7, 'A', 'Edit', at + 3000),
    ev(8, 'turn.final', 'A', { text: 'Fixed.', completion: 'completed' }, at + 130_000),
  ].filter(event => seqs.includes(event.seq))).entries.find(e => e.type === 'turn')

  const label = (seqs: number[]) => { const card = turn(seqs); return card?.type === 'turn' ? [stepsLabel(card.turn), card.at! - card.turn.startedAt!] : null }
  assert.deepEqual(label([1, 2, 3, 4, 5, 6, 7, 8]), ['5 steps', 130_000])
  assert.deepEqual(label([1, 2, 3, 6, 8]), ['2 messages', 130_000])
  // Expired only in part: what is left is not all of it.
  assert.deepEqual(label([1, 2, 3, 6, 7, 8]), ['3+ steps', 130_000])
  // Nothing was said and the tools are gone: there is no line.
  assert.equal(turn([1, 2, 8]), undefined)
})

test('a turn cut by the top of the page counts what is there, and all of it once the page above is read', () => {
  const tail = tailTranscript([
    ev(5, 'turn.message', 'A', { text: 'Halfway.' }), tool(6, 'A', 'Edit'), ev(7, 'turn.final', 'A', { text: 'Fixed.', completion: 'completed' }, 9000),
  ], true)
  const card = (t: Transcript) => { const e = t.entries.find(x => x.type === 'turn'); assert.ok(e?.type === 'turn'); return e }
  assert.deepEqual([stepsLabel(card(tail).turn), card(tail).turn.startedAt], ['2+ steps', null])

  const both = prependEvents(tail, [ev(2, 'submission.text', 'A', { text: 'go' }), ev(3, 'turn.started', 'A', {}, 1000), tool(4, 'A', 'Read')], false)
  assert.deepEqual(shapes(both), ['you:go', 'turn:Read “Halfway.” Edit', 'agent:Fixed.'])
  assert.deepEqual([stepsLabel(card(both).turn), card(both).turn.startedAt], ['3 steps', 1000])
  // The same card: one the reader opened stays open.
  assert.equal(card(both).key, card(tail).key)
})

test('a message inside a card is still found and quoted, and says which card to open', () => {
  let t = fold(ev(1, 'submission.text', 'A', { text: 'go' }), ev(2, 'turn.started', 'A'), ev(3, 'turn.message', 'A', { text: 'Reading it first.' }), tool(4, 'A', 'Read'))
  assert.deepEqual(linesOf(t).map(l => l.key), ['e1', 'e3'])
  assert.equal(cardId(cardHolding(t, 'e3')!, true), 'live:A')

  t = applyEvents(t, [
    ev(5, 'turn.final', 'A', { text: 'Done.', completion: 'completed' }), ev(6, 'submission.text', 'B', { text: 'why first?', replyToEventId: 'e3' }),
  ])
  assert.deepEqual(linesOf(t).map(l => l.key), ['e1', 'e3', 'e5', 'e6'])
  assert.equal(cardId(cardHolding(t, 'e3')!, false), t.entries[1].key)
  assert.equal(cardHolding(t, 'e5'), null)
  assert.deepEqual(quotedBy(t.entries[3], new Map(linesOf(t).map(l => [l.key, l]))), { key: 'e3', who: 'agent', text: 'Reading it first.' })
})

test('elapsed time, day names and how long ago', () => {
  assert.equal(formatElapsed(0), '0:00')
  assert.equal(formatElapsed(7_900), '0:07')
  assert.equal(formatElapsed(760_000), '12:40')
  assert.equal(formatElapsed(3_725_000), '1:02:05')
  assert.equal(formatElapsed(-5_000), '0:00')

  const now = new Date(2026, 10, 14, 15, 0).getTime()
  assert.equal(dayLabel(new Date(2026, 10, 14, 0, 5).getTime(), now), 'Today')
  assert.equal(dayLabel(new Date(2026, 10, 13, 23, 55).getTime(), now), 'Yesterday')
  assert.notEqual(dayLabel(new Date(2026, 10, 10, 12, 0).getTime(), now), 'Yesterday')
  // The first of a month: yesterday is in the month before.
  assert.equal(dayLabel(new Date(2026, 9, 31, 12, 0).getTime(), new Date(2026, 10, 1, 9, 0).getTime()), 'Yesterday')
  assert.equal(dayKey(new Date(2026, 10, 14, 0, 0).getTime()), dayKey(new Date(2026, 10, 14, 23, 59).getTime()))
  assert.notEqual(dayKey(new Date(2026, 10, 14, 23, 59).getTime()), dayKey(new Date(2026, 10, 15, 0, 0).getTime()))

  assert.equal(agoLabel(now - 20_000, now), 'now')
  assert.equal(agoLabel(now - 5 * 60_000, now), '5m')
  assert.equal(agoLabel(now - 3 * 3_600_000, now), '3h')
  assert.equal(agoLabel(now - 2 * 86_400_000, now), '2d')
  // A clock that is ahead of this one never gives a negative age.
  assert.equal(agoLabel(now + 60_000, now), 'now')
})

test('what the agent said before a tool is in the card in order, marked as not the answer; an empty one is not shown', () => {
  const t = fold(
    ev(1, 'submission.text', 'A', { text: 'fix it' }),
    ev(2, 'turn.started', 'A'),
    ev(3, 'turn.message', 'A', { text: 'I will read the file first.' }),
    ev(4, 'turn.progress', 'A', { activity: 'tool', toolName: 'Read' }),
    ev(5, 'turn.message', 'A', { text: '   ' }),
    ev(6, 'turn.message', 'A', { text: 'x'.repeat(10), truncated: true }),
    ev(7, 'turn.final', 'A', { text: 'Fixed.', completion: 'completed' }),
  )
  assert.deepEqual(shapes(t), ['you:fix it', `turn:“I will read the file first.” Read “${'x'.repeat(10)}”`, 'agent:Fixed.'])
  const agents = linesOf(t).filter(e => e.type === 'agent')
  assert.deepEqual(agents.map(e => e.interim === true), [true, true, false])
  assert.equal(agents[1].note, 'This message was shortened.')
  // It is not the end of the turn: the turn is still running until its terminal.
  assert.equal(isTurnRunning(fold(ev(1, 'turn.started', 'A'), ev(2, 'turn.message', 'A', { text: 'working on it' }))), true)
})

test('a reply knows what it answers: the agent’s words, the person’s own, pictures, or a message no longer held', () => {
  const t = fold(
    ev(1, 'submission.text', 'A', { text: 'first question' }),
    ev(2, 'turn.started', 'A'),
    ev(3, 'turn.final', 'A', { text: 'A long   answer\nover two lines.', completion: 'completed' }),
    ev(4, 'submission.text', 'B', { text: 'to the answer', replyToEventId: 'e3' }),
    ev(5, 'submission.text', 'C', { text: 'to myself', replyToEventId: 'e1' }),
    ev(6, 'submission.text', 'D', { text: '', attachments: [{ attachmentId: 'a1', kind: 'image' }, { attachmentId: 'a2', kind: 'image' }] }),
    ev(7, 'submission.text', 'E', { text: 'to the pictures', replyToEventId: 'e6' }),
    ev(8, 'submission.text', 'F', { text: 'to something gone', replyToEventId: 'e-expired' }),
  )
  const byKey = new Map(t.entries.map(e => [e.key, e]))
  const quote = (key: string) => quotedBy(byKey.get(key)!, byKey)

  assert.equal(quote('e1'), null)
  assert.equal(quote('e3'), null)
  assert.deepEqual(quote('e4'), { key: 'e3', who: 'agent', text: 'A long answer over two lines.' })
  assert.deepEqual(quote('e5'), { key: 'e1', who: 'you', text: 'first question' })
  assert.deepEqual(quote('e7'), { key: 'e6', who: 'you', text: '2 pictures' })
  // Aged out of what this page holds: still a reply, with nothing to show of what it answered.
  assert.deepEqual(quote('e8'), { key: 'e-expired', who: 'agent', text: '' })

  assert.equal(excerpt('x'.repeat(200)).length, 141)
  assert.equal(excerpt('  spaced \n\n out  '), 'spaced out')
})

test('an answer that quotes a message says which, also one recovered from an earlier turn (#934)', () => {
  const t = fold(
    ev(1, 'submission.text', 'A', { text: 'first question' }),
    ev(2, 'turn.final', 'A', { text: 'An answer.', completion: 'completed', replyToEventId: 'e1' }),
    ev(3, 'turn.recovered_answer', 'A', { text: 'A late one.', replyToEventId: 'e2' }),
    ev(4, 'turn.final', 'B', { text: 'To something gone.', completion: 'completed', replyToEventId: 'e-expired' }),
    ev(5, 'turn.final', 'C', { text: 'To nothing.', completion: 'completed' }),
  )
  const byKey = new Map(t.entries.map(e => [e.key, e]))
  assert.deepEqual(['e2', 'e3', 'e4', 'e5'].map(key => quotedBy(byKey.get(key)!, byKey)), [
    { key: 'e1', who: 'you', text: 'first question' },
    { key: 'e2', who: 'agent', text: 'An answer.' },
    { key: 'e-expired', who: 'agent', text: '' },
    null,
  ])
  assert.equal('replyTo' in byKey.get('e5')!, false)
})

test('a message that was only files is named by what they are', () => {
  const image = { attachmentId: 'a', kind: 'image', contentType: 'image/png', byteSize: 1, fileName: 'a.png' }
  const file = { attachmentId: 'b', kind: 'other', contentType: 'application/pdf', byteSize: 1, fileName: 'b.pdf' }
  assert.equal(attachmentWords([]), '')
  assert.equal(attachmentWords([image]), 'A picture')
  assert.equal(attachmentWords([image, image]), '2 pictures')
  assert.equal(attachmentWords([file]), 'A file')
  assert.equal(attachmentWords([image, file]), '2 files')
})

// ── opening at the end, and paging up (#832) ────────────────────────────────

test('a thread opened in the middle of a turn shows it running, and its answer closes it', () => {
  // turn.started for S1 is above the window; its progress and an interim message are in it.
  const tail = tailTranscript([
    ev(41, 'turn.progress', 'S1', { activity: 'tool', toolName: 'Bash' }),
    ev(42, 'turn.message', 'S1', { text: 'Checking the logs.' }),
  ], true)
  assert.equal(isTurnRunning(tail), true)
  assert.equal(tail.status.S1, 'working')
  assert.equal(tail.firstSeq, 41)
  assert.equal(tail.hasOlder, true)

  const done = applyEvents(tail, [ev(43, 'turn.final', 'S1', { text: 'Fixed.', completion: 'completed' })])
  assert.equal(isTurnRunning(done), false)
  assert.equal(done.status.S1, 'answered')
  assert.deepEqual(shapes(done), ['turn:Bash “Checking the logs.”', 'agent:Fixed.'])
})

test('progress never reopens or relabels a submission the page already knows', () => {
  const t = fold(ev(1, 'submission.text', 'S1', { text: 'hi' }), ev(2, 'submission.accepted', 'S1', { disposition: 'queued' }),
    ev(3, 'turn.progress', 'S1', { activity: 'thinking' }))
  assert.equal(t.status.S1, 'waiting')
})

test('an older page goes in front, once, and the held range reads as if it had been read from the start', () => {
  // S1 queued on the older page, then folded into S2's answer on the newer one: the terminal names
  // it only by mergedSubmissionIds, which a page that never saw S1 would have had to ignore.
  const tail = tailTranscript([
    ev(5, 'submission.text', 'S2', { text: 'and this' }),
    ev(6, 'turn.started', 'S2'),
    ev(7, 'turn.final', 'S2', { text: 'Both done.', completion: 'completed', mergedSubmissionIds: ['S1'] }),
  ], true)
  const older = [
    ev(3, 'submission.text', 'S1', { text: 'do that' }),
    ev(4, 'submission.accepted', 'S1', { disposition: 'queued' }),
    ev(5, 'submission.text', 'S2', { text: 'and this' }),
  ]
  const both = prependEvents(tail, older, false)

  assert.deepEqual(shapes(both), ['you:do that', 'you:and this', 'agent:Both done.'])
  assert.deepEqual(both.events.map(e => e.seq), [3, 4, 5, 6, 7])
  assert.equal(both.status.S1, 'answered')
  assert.equal(both.firstSeq, 3)
  assert.equal(both.lastSeq, 7)
  assert.equal(both.hasOlder, false)
  // The newer page alone could not close S1: it had never heard of it.
  assert.equal(tail.status.S1, undefined)
})

test('a page with nothing new changes only whether more is above; an expired-history line stays where it was', () => {
  const tail = tailTranscript([ev(10, 'submission.text', 'S1', { text: 'hi' })], true)
  assert.equal(prependEvents(tail, [ev(10, 'submission.text', 'S1', { text: 'hi' })], true), tail)
  assert.equal(prependEvents(tail, [], false).hasOlder, false)

  const withGap = applyEvents(applyGap(tail, { fromSeq: 11, toSeq: 19 }), [ev(20, 'submission.text', 'S2', { text: 'later' })])
  const paged = prependEvents(withGap, [ev(8, 'submission.text', 'S0', { text: 'first' })], false)
  assert.deepEqual(shapes(paged), ['you:first', 'you:hi', `system:warn:${GAP_TEXT}`, 'you:later'])
})

test('an answer carries the files the agent sent with it, read as a message’s are; one without files has none', () => {
  const video = { attachmentId: '01JV', kind: 'video', contentType: 'video/mp4', byteSize: 2048, fileName: 'clip.mp4' }
  const t = fold(
    ev(1, 'submission.text', 'S1', { text: 'make a clip' }),
    ev(2, 'turn.started', 'S1'),
    ev(3, 'turn.final', 'S1', { text: 'Here it is.', completion: 'completed', attachments: [video, { attachmentId: 'bad id' }] }),
    ev(4, 'submission.text', 'S2', { text: 'thanks' }),
    ev(5, 'turn.final', 'S2', { text: 'Any time.', completion: 'completed' }),
    ev(6, 'turn.recovered_answer', 'S2', { text: 'late', attachments: [{ ...video, attachmentId: '01JW' }] }),
  )
  const answers = t.entries.filter(e => e.type === 'agent')
  assert.deepEqual(answers.map(e => e.type === 'agent' ? e.attachments : null), [
    [video],
    undefined,
    [{ ...video, attachmentId: '01JW' }],
  ])
})

// ── deleted messages (#986) ─────────────────────────────────────────────────

test('a deleted message leaves the thread, and what is left reads as it did', () => {
  const t = fold(
    ev(1, 'submission.text', 'S1', { text: 'first' }),
    ev(2, 'turn.started', 'S1'),
    tool(3, 'S1', 'Read'),
    ev(4, 'turn.message', 'S1', { text: 'looking' }),
    ev(5, 'turn.final', 'S1', { text: 'the answer', completion: 'completed', mergedSubmissionIds: ['S1'] }),
    ev(6, 'submission.text', 'S2', { text: 'again', replyToEventId: 'e5' }),
    ev(7, 'turn.recovered_answer', 'S2', { text: 'late', attachments: [] }),
  )
  assert.equal(withoutDeleted(t, new Set()), t)
  assert.equal(withoutDeleted(t, new Set(['elsewhere'])), t)

  assert.deepEqual(shapes(withoutDeleted(t, new Set(['e1']))), ['turn:Read “looking”', 'agent:the answer', 'you:again', 'agent:late'])
  // Said mid-turn: out of its card, which is not marked as missing anything.
  const quiet = withoutDeleted(t, new Set(['e4']))
  assert.deepEqual(shapes(quiet), ['you:first', 'turn:Read', 'agent:the answer', 'you:again', 'agent:late'])
  assert.equal(quiet.entries[1].type === 'turn' && quiet.entries[1].turn.partial, false)
  // The answer goes, and its turn is still over.
  const unanswered = withoutDeleted(t, new Set(['e5', 'e7']))
  assert.deepEqual(shapes(unanswered), ['you:first', 'turn:Read “looking”', 'you:again'])
  assert.deepEqual([isTurnRunning(unanswered), unanswered.status.S1], [false, 'answered'])

  // The cursor and the range stand, and nothing of the words is kept.
  const all = withoutDeleted(t, new Set(['e1', 'e4', 'e5', 'e6', 'e7']))
  assert.deepEqual([all.firstSeq, all.lastSeq, shapes(all)], [1, 7, ['turn:Read']])
  assert.doesNotMatch(JSON.stringify(all.events), /first|looking|the answer|again|late/)
  // Taken out of a running turn, the turn still runs, also where its start is above what is held.
  const middle = withoutDeleted(tailTranscript([ev(4, 'turn.message', 'S9', { text: 'on it' })], true), new Set(['e4']))
  assert.deepEqual([isTurnRunning(middle), middle.hasOlder], [true, true])
})

test('the news of a deletion advances the cursor, adds no line and is no sign of an agent at work', () => {
  const t = fold(ev(1, 'submission.text', 'S1', { text: 'hi' }))
  const actor = { kind: 'agent' as const, id: 'agent1', name: 'agent1' }
  const next = applyEvents(t, [{ ...ev(2, 'event.deleted', '', { conversationId: 'C1', eventId: 'e0', seq: 1 }), actor }])
  assert.equal(next.lastSeq, 2)
  assert.deepEqual(next.entries, t.entries)
  assert.equal(next.agents.size, 0)
})

test('a reply to a deleted message says so; one to a message that is only not here says that', () => {
  const t = fold(ev(5, 'submission.text', 'S1', { text: 'why?', replyToEventId: 'e2' }))
  const byKey = new Map(linesOf(t).map(e => [e.key, e]))
  assert.deepEqual(quotedBy(t.entries[0], byKey, new Set(['e2'])), { key: 'e2', who: 'agent', text: '', deleted: true })
  assert.deepEqual(quotedBy(t.entries[0], byKey, new Set(['e9'])), { key: 'e2', who: 'agent', text: '' })
})
