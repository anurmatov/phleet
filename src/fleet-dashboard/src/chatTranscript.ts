// Folding conversation events into what the chat panel shows.
//
// A transcript is a value: `applyEvents` returns a new one and never changes the one it was given,
// so React can compare by reference and a test can feed it events and look at the result.
//
// Two rules carry the whole design, both from the protocol and both shared with the phone app:
//
// - Events are applied in seq order and at most once. The seq of the last one applied is the
//   cursor a reconnect catches up from, so an event at or below it is a repeat and is dropped.
// - A submission's state depends on which kinds have arrived for it, never on their order, and a
//   terminal closes every submission the turn answered — the one it names, the ones in
//   `mergedSubmissionIds`, and the ones folded into it (`injected`). A message folded into a
//   running turn never receives a terminal naming it; closing it any other way leaves it working
//   forever.

import { isImageAttachment, readAttachments, readForwarded } from './chatProtocol.ts'
import type { Actor, AttachmentRef, Forwarded, Gap, WireEvent } from './chatProtocol'

export type SubmissionStatus =
  /** The message is durable; the agent has not said what it did with it yet. */
  | 'sent'
  /** Queued behind other work on the agent. */
  | 'waiting'
  /** Owns the running turn. */
  | 'working'
  /** Folded into the turn that was already running, and answered with it. */
  | 'attached'
  /** Accepted and never run: the agent's queue was full. */
  | 'queue-full'
  /** Accepted and never run: dropped. */
  | 'dropped'
  | 'answered'
  | 'failed'
  | 'canceled'
  /** The agent may have run it in full, in part, or not at all. */
  | 'unknown'

const TERMINAL: ReadonlySet<SubmissionStatus> = new Set(['queue-full', 'dropped', 'answered', 'failed', 'canceled', 'unknown'])

/** `from` is set in a room (#877), where a message is not simply the person's or the agent's. */
export type Entry = { from?: Actor } & (
  /** What a person sent. Shown as plain text, never as Markdown. */
  | {
      type: 'you'; key: string; seq: number; at: number | null; submissionId: string; text: string; attachments: AttachmentRef[]
      /** The `key` of the message this one answers, when it answers one. */
      replyTo?: string
      /** Whose words it passes on (#996), when it was forwarded. */
      forwarded?: Forwarded
    }
  /**
   * What the agent wrote. Shown as Markdown. `note` qualifies it; `text` may be empty. `interim`
   * marks a message written mid-turn, before a tool call: part of what it said, not its answer.
   */
  | {
      type: 'agent'; key: string; seq: number; at: number | null; text: string; note: string | null; interim?: true
      /** Files the agent sent with its answer, when it sent any. */
      attachments?: AttachmentRef[]
      /** The `key` of the message this one quotes, when it quotes one (#934). */
      replyTo?: string
    }
  /** A line that is neither: a notice, a failed or stopped turn, history that expired. */
  | { type: 'system'; key: string; at: number | null; tone: 'info' | 'warn' | 'error'; text: string }
  /** What a turn that ended at `at` did on the way: a card right above its answer. */
  | { type: 'turn'; key: string; at: number | null; turn: TurnCard }
)

/** A tool the agent started, or something it said before going on to one. */
export type TurnStep = { type: 'tool'; seq: number; at: number | null; tool: string } | Extract<Entry, { type: 'agent' }>

/** What a turn did, folded from the events of its own conversation and nothing else (#876). */
export interface TurnCard {
  submissionId: string
  /** Where the events name the turn itself. */
  turnId?: string
  /** Whose turn it is, in a room. */
  agent?: Actor
  /** When it started, in epoch milliseconds; null when that is above what this page holds. */
  startedAt: number | null
  steps: TurnStep[]
  /** The tool it is using now; null when it is just working, and once it has ended. */
  tool: string | null
  /** It did more than `steps` says: the rest is on an older page, or expired (tools after a day). */
  partial: boolean
}

/** One agent's side of a conversation: it runs one turn at a time. */
export interface Lane {
  /** Whose it is, in a room. */
  agent?: Actor
  /** By submission id, for every submission an event has named. */
  status: Record<string, SubmissionStatus>
  /** In a room: who wrote what each submission's turn answers, as the chat service says it (#887). */
  authors: Record<string, string[]>
  /** The submission whose turn is running, when known. */
  host: string | null
  /** Submissions folded into a running turn, by the turn's submission id. */
  attached: Record<string, string[]>
  /** Submissions folded into a turn this page never saw start (it began before the history it has). */
  attachedToUnknown: string[]
  /** The running turn's card, from its start or the first step this page saw. */
  turn: TurnCard | null
  /** The seq of the last cancel acknowledgement. */
  lastAckSeq: number
}

/**
 * A direct conversation has one agent, and the transcript is its lane. In a room (#877) each agent
 * has a lane of its own, so what one does never ends or labels what another is doing.
 */
export interface Transcript extends Lane {
  /** The seq of the last event applied: the cursor. 0 before any. */
  lastSeq: number
  entries: Entry[]
  /** In a room: the lane of each agent that has written in it, by the agent's name, which can be any word (`constructor`). */
  agents: Map<string, Lane>
  /**
   * The events this transcript was folded from, oldest first (#832). An older page is folded in
   * front of them, all over again, so a turn that began on one page and ended on the next reads as
   * one turn.
   */
  events: WireEvent[]
  /** History that expired beneath the cursor, kept so a fold puts its line back where it was. */
  gaps: Gap[]
  /** The seq of the oldest event held; 0 before any. */
  firstSeq: number
  /** The chat service holds older messages above the oldest one shown. */
  hasOlder: boolean
}

function emptyLane(agent?: Actor): Lane {
  return {
    ...(agent ? { agent } : {}),
    status: {}, authors: {}, host: null, attached: {}, attachedToUnknown: [], turn: null, lastAckSeq: 0,
  }
}

function copyLane(lane: Lane): Lane {
  return {
    ...lane,
    status: { ...lane.status },
    authors: { ...lane.authors },
    attached: { ...lane.attached },
    attachedToUnknown: [...lane.attachedToUnknown],
    turn: lane.turn && { ...lane.turn, steps: [...lane.turn.steps] },
  }
}

export function emptyTranscript(): Transcript {
  return { ...emptyLane(), lastSeq: 0, entries: [], agents: new Map(), events: [], gaps: [], firstSeq: 0, hasOlder: false }
}

export const GAP_TEXT = 'Earlier messages are no longer available.'

/** Whether a turn of this lane is running: the Stop button and the working indicator. */
export function isTurnRunning(lane: Lane): boolean {
  return Object.values(lane.status).some(s => s === 'working' || s === 'attached')
}

/** The cards of the turns whose ending the transcript does not hold: one per agent at most. */
export function openTurns(t: Pick<Transcript, 'turn' | 'agents'>): TurnCard[] {
  return [t, ...t.agents.values()].flatMap(lane => lane.turn ?? [])
}

/** What is running now, one turn per agent at most. One of which nothing was seen yet has no steps. */
export function runningTurns(t: Transcript): TurnCard[] {
  return [t, ...t.agents.values()].flatMap(lane => lane.turn ?? (isTurnRunning(lane)
    ? { submissionId: lane.host ?? '', startedAt: null, steps: [], tool: null, partial: true, ...(lane.agent ? { agent: lane.agent } : {}) }
    : []))
}

/** The agents of a room that hold a message and are doing something else first. */
export function waitingAgents(t: Transcript): Actor[] {
  return [...t.agents.values()].flatMap(lane =>
    (lane.agent && !isTurnRunning(lane) && Object.values(lane.status).includes('waiting') ? lane.agent : []))
}

/** The few words shown under a message of the person's, or null when its state needs none. */
export function statusLabel(status: SubmissionStatus | undefined): string | null {
  switch (status) {
    case 'waiting': return 'Waiting — the agent is busy with something else'
    case 'queue-full': return 'Not run — the agent’s queue was full'
    case 'dropped': return 'Not run — the agent dropped it'
    default: return null
  }
}

function gapEntry(gap: Gap): Entry {
  return { type: 'system', key: `gap:${gap.fromSeq}`, at: null, tone: 'warn', text: GAP_TEXT }
}

/** History expired beneath the cursor. Shown once, never dropped silently. */
export function applyGap(transcript: Transcript, gap: Gap): Transcript {
  const entry = gapEntry(gap)
  if (transcript.entries.some(e => e.key === entry.key)) return transcript
  return { ...transcript, entries: [...transcript.entries, entry], gaps: [...transcript.gaps, gap] }
}

/** Apply events in order. Returns the same transcript when none of them was new. */
export function applyEvents(transcript: Transcript, events: readonly WireEvent[]): Transcript {
  if (!events.some(event => event.seq > transcript.lastSeq)) return transcript

  const next: Transcript = {
    ...transcript,
    ...copyLane(transcript),
    entries: [...transcript.entries],
    agents: new Map([...transcript.agents].map(([name, lane]) => [name, copyLane(lane)])),
    events: [...transcript.events],
  }
  for (const event of events) applyOne(next, event)
  return next
}

/** One event into a transcript this module owns: at most once, in seq order. */
function applyOne(t: Transcript, event: WireEvent): void {
  if (event.seq <= t.lastSeq) return
  // Expired events leave a hole in the seqs, and a turn's progress expires first. A deleted message
  // (#986) leaves one too.
  if (event.seq > t.lastSeq + 1) for (const turn of openTurns(t)) turn.partial = true
  t.lastSeq = event.seq
  if (t.firstSeq === 0) t.firstSeq = event.seq
  t.events.push(event)
  apply(t, event)
}

/**
 * The newest page of a thread, read first when it is opened (#832), so a long conversation opens
 * at its end without replaying its start. `hasOlder` is what the chat service said about the rest.
 */
export function tailTranscript(events: readonly WireEvent[], hasOlder: boolean): Transcript {
  const t = applyEvents(emptyTranscript(), events)
  return { ...t, hasOlder }
}

/**
 * An older page, in front of what is held. Everything held is folded again from the new oldest
 * event, rather than the two folds stitched together: a turn that started on the older page and
 * ended on the newer one, or a terminal naming a message only the older page holds, is then exactly
 * what it would have been read from the start. Events already held are not taken twice.
 */
export function prependEvents(transcript: Transcript, older: readonly WireEvent[], hasOlder: boolean): Transcript {
  const before = transcript.firstSeq > 0 ? transcript.firstSeq : Number.POSITIVE_INFINITY
  const fresh = older.filter(event => event.seq < before).sort((a, b) => a.seq - b.seq)
  if (fresh.length === 0) return transcript.hasOlder === hasOlder ? transcript : { ...transcript, hasOlder }

  return refold(transcript, [...fresh, ...transcript.events], hasOlder)
}

/**
 * The transcript without the messages deleted since it was read (#986), folded again without them.
 * The same transcript when it holds none of them.
 */
export function withoutDeleted(transcript: Transcript, deleted: ReadonlySet<string>): Transcript {
  if (deleted.size === 0 || !transcript.events.some(event => deleted.has(event.eventId))) return transcript
  return refold(transcript, transcript.events.map(event => (deleted.has(event.eventId) ? strike(event) : event)), transcript.hasOlder)
}

/**
 * What stays of a deleted message: its place, so nothing reads as missing there, and that its turn
 * was running or ended. The chat service leaves the same end behind for a deleted answer.
 */
function strike(event: WireEvent): WireEvent {
  const { mergedSubmissionIds, authorPrincipalIds } = event.payload
  return {
    ...event, eventId: '', kind: event.kind === 'submission.text' ? 'event.deleted' : event.kind,
    payload: { text: '', reactionOnly: true, mergedSubmissionIds, authorPrincipalIds },
  }
}

/** Everything a transcript holds, folded again from these events. */
function refold(transcript: Transcript, events: readonly WireEvent[], hasOlder: boolean): Transcript {
  const t = emptyTranscript()
  const gaps = [...transcript.gaps].sort((a, b) => a.toSeq - b.toSeq)
  for (const event of events) {
    while (gaps.length > 0 && event.seq > gaps[0].toSeq) placeGap(t, gaps.shift()!)
    applyOne(t, event)
  }
  for (const gap of gaps) placeGap(t, gap)
  // What the page itself owns, not a property of the events: a cancel acknowledged is still that.
  t.lastAckSeq = Math.max(t.lastAckSeq, transcript.lastAckSeq)
  for (const [name, { lastAckSeq }] of transcript.agents) {
    const lane = t.agents.get(name)
    if (lane) lane.lastAckSeq = Math.max(lane.lastAckSeq, lastAckSeq)
  }
  t.hasOlder = hasOlder
  return t
}

function placeGap(t: Transcript, gap: Gap): void {
  t.entries.push(gapEntry(gap))
  t.gaps.push(gap)
}

function text(value: unknown): string {
  return typeof value === 'string' ? value : ''
}

/** The message an entry answers or quotes; absent when it names none. */
function replyTarget(payload: Record<string, unknown>): { replyTo?: string } {
  const replyTo = text(payload.replyToEventId)
  return replyTo ? { replyTo } : {}
}

function forwardedFrom(payload: Record<string, unknown>): { forwarded?: Forwarded } {
  const forwarded = readForwarded(payload)
  return forwarded ? { forwarded } : {}
}

/** The files an answer carries, read as a message's are; absent when it carries none. */
function agentFiles(payload: Record<string, unknown>): { attachments?: AttachmentRef[] } {
  const attachments = readAttachments(payload)
  return attachments.length > 0 ? { attachments } : {}
}

/** The lane of an agent of a room, made when it first writes. */
function laneOf(t: Transcript, agent: Actor): Lane {
  const lane = t.agents.get(agent.id) ?? emptyLane(agent)
  t.agents.set(agent.id, lane)
  return lane
}

/** Applies one event to a transcript this module owns (a copy made by applyEvents). */
function apply(t: Transcript, event: WireEvent): void {
  // On a message, not in the thread, and no sign of its writer at work: `chatReactions` has it.
  if (event.kind === 'reaction.updated') return
  // About a message, too: the connection takes that message out with `withoutDeleted`.
  if (event.kind === 'event.deleted') return
  const submissionId = event.identity.submissionId
  const payload = event.payload
  const from = event.actor ? { from: event.actor } : {}
  const lane = event.actor?.kind === 'agent' ? laneOf(t, event.actor) : t
  // Added up: `submission.accepted` names one message's author, and can come after the turn's own events.
  if (submissionId && Array.isArray(payload.authorPrincipalIds)) {
    lane.authors[submissionId] = [...new Set([...(lane.authors[submissionId] ?? []), ...payload.authorPrincipalIds.map(text)])]
  }

  switch (event.kind) {
    case 'submission.text':
      if (submissionId) known(lane, submissionId)
      t.entries.push({
        type: 'you', ...from, key: event.eventId, seq: event.seq, at: event.emittedAt, submissionId,
        text: text(payload.text), attachments: readAttachments(payload),
        ...replyTarget(payload), ...forwardedFrom(payload),
      })
      return

    case 'submission.accepted':
      if (!submissionId || isClosed(lane, submissionId)) return
      known(lane, submissionId)
      switch (payload.disposition) {
        case 'ran': lane.status[submissionId] = 'working'; lane.host = submissionId; return
        case 'injected':
          lane.status[submissionId] = 'attached'
          if (lane.host) lane.attached[lane.host] = [...(lane.attached[lane.host] ?? []), submissionId]
          else lane.attachedToUnknown.push(submissionId)
          return
        case 'queued': lane.status[submissionId] = 'waiting'; return
        case 'queue_full':
          lane.status[submissionId] = 'queue-full'
          // In a room the message has no line for one agent's answer to it. A `dropped` says nothing
          // there: every Stop is reported as one.
          if (event.actor) {
            t.entries.push({ type: 'system', ...from, key: event.eventId, at: event.emittedAt, tone: 'warn', text: statusLabel('queue-full')! })
          }
          return
        case 'dropped': lane.status[submissionId] = 'dropped'; return
        // A disposition this page does not know changes nothing; the turn's terminal still closes it.
        default: return
      }

    case 'turn.started':
      if (!submissionId || isClosed(lane, submissionId)) return
      known(lane, submissionId)
      lane.status[submissionId] = 'working'
      lane.host = submissionId
      // Started again for the same message is the same turn, resumed: its card goes on.
      openCard(t, lane, event, { startedAt: event.emittedAt, partial: false })
      return

    case 'turn.progress': {
      adoptRunning(lane, submissionId)
      const tool = payload.activity === 'tool' ? text(payload.toolName) || null : null
      if (tool) {
        const card = openCard(t, lane, event, { startedAt: null, partial: true })
        card?.steps.push({ type: 'tool', seq: event.seq, at: event.emittedAt, tool })
        if (card) card.tool = tool
      } else if (lane.turn?.submissionId === submissionId) {
        // Typing opens no card: it can still name the message before the one being answered.
        lane.turn.tool = null
      }
      return
    }

    case 'turn.notice':
      if (text(payload.text)) t.entries.push({ type: 'system', ...from, key: event.eventId, at: event.emittedAt, tone: 'info', text: text(payload.text) })
      return

    case 'turn.message': {
      adoptRunning(lane, submissionId)
      // What the model said before going on to a tool. The answer comes later, in turn.final.
      const said = text(payload.text)
      if (said.trim() !== '') {
        const into = openCard(t, lane, event, { startedAt: null, partial: true })?.steps ?? t.entries
        into.push({
          type: 'agent', ...from, key: event.eventId, seq: event.seq, at: event.emittedAt, text: said,
          note: payload.truncated === true ? 'This message was shortened.' : null, interim: true,
        })
      }
      return
    }

    case 'turn.recovered_answer':
      if (payload.reactionOnly === true && text(payload.text).trim() === '' && readAttachments(payload).length === 0) return
      t.entries.push({
        type: 'agent', ...from, key: event.eventId, seq: event.seq, at: event.emittedAt, text: text(payload.text),
        // A message the agent sent first (#868) is recovered from nothing.
        note: payload.proactive === true ? null
          : payload.truncated === true ? 'Recovered from an earlier turn, and shortened.' : 'Recovered from an earlier turn.',
        ...agentFiles(payload), ...replyTarget(payload),
      })
      return

    case 'turn.final':
      close(t, lane, event, 'answered')
      // The turn answered with a reaction alone (#878): it is on the message, and there is no text to show.
      if (payload.reactionOnly === true && text(payload.text).trim() === '' && readAttachments(payload).length === 0) return
      t.entries.push({
        type: 'agent', ...from, key: event.eventId, seq: event.seq, at: event.emittedAt, text: text(payload.text), note: replyNote(payload),
        ...agentFiles(payload), ...replyTarget(payload),
      })
      return

    case 'turn.error':
      close(t, lane, event, 'failed')
      t.entries.push({
        type: 'system', ...from, key: event.eventId, at: event.emittedAt, tone: 'error', text: text(payload.message) || 'The turn failed.',
      })
      return

    case 'turn.canceled':
      close(t, lane, event, 'canceled')
      t.entries.push({
        type: 'system', ...from, key: event.eventId, at: event.emittedAt, tone: 'info',
        text: payload.reason === 'user' ? 'Stopped.' : payload.reason === 'operator' ? 'Stopped by the operator.' : 'Canceled.',
      })
      return

    case 'turn.outcome_unknown':
      close(t, lane, event, 'unknown')
      t.entries.push({
        type: 'system', ...from, key: event.eventId, at: event.emittedAt, tone: 'warn',
        text: 'The outcome could not be confirmed: the agent may have run this in full, in part, or not at all.',
      })
      return

    case 'control.ack':
      lane.lastAckSeq = event.seq
      // A cancel with nothing running is the whole story: no terminal follows it.
      if (payload.hadRunningTask === false) {
        t.entries.push({
          type: 'system', ...from, key: event.eventId, at: event.emittedAt, tone: 'info',
          // In a room an agent also answers this for a turn that is not the asker's to stop.
          text: event.actor ? 'Nothing was stopped.' : 'Nothing was running to stop.',
        })
      }
      return

    case 'protocol.rejected':
      t.entries.push({
        type: 'system', ...from, key: event.eventId, at: event.emittedAt, tone: 'error', text: text(payload.message) || 'The agent refused a message.',
      })
      return

    // Kinds this page does not render advance the cursor and nothing else.
    default:
      return
  }
}

/**
 * A turn this page never saw start is running (#832): a thread opened at its end can begin in the
 * middle of one, after its `turn.started`. Its progress says it is still going; its terminal, when
 * it comes, closes it as any other. A submission the page already knows keeps the state it has.
 */
function adoptRunning(lane: Lane, submissionId: string): void {
  if (!submissionId || submissionId in lane.status) return
  lane.status[submissionId] = 'working'
  lane.host = submissionId
}

/** What tells one turn of an agent from another. */
const turnKey = ({ turnId, submissionId }: { turnId?: string; submissionId: string }) => turnId ?? submissionId

/**
 * The running card of the turn an event belongs to, opened as `fresh` says when there is none. Null
 * when that turn is over.
 */
function openCard(t: Transcript, lane: Lane, event: WireEvent, fresh: Pick<TurnCard, 'startedAt' | 'partial'>): TurnCard | null {
  const { submissionId, turnId } = event.identity
  if (!submissionId || isClosed(lane, submissionId)) return null
  if (!lane.turn || turnKey(lane.turn) !== turnKey(event.identity)) {
    // An agent runs one turn at a time: the ending of the one before never came.
    endCard(t, lane, null)
    lane.turn = {
      submissionId, ...(turnId ? { turnId } : {}), ...(lane.agent ? { agent: lane.agent } : {}), steps: [], tool: null, ...fresh,
    }
  }
  return lane.turn
}

/** The running card takes its place in the thread. One without steps leaves nothing. */
function endCard(t: Transcript, lane: Lane, at: number | null): void {
  const turn = lane.turn
  lane.turn = null
  if (!turn || turn.steps.length === 0) return
  t.entries.push({
    type: 'turn', key: cardId(turn, false), at: at ?? turn.steps[turn.steps.length - 1].at, turn: { ...turn, tool: null },
  })
}

function known(lane: Lane, submissionId: string): void {
  if (!(submissionId in lane.status)) lane.status[submissionId] = 'sent'
}

function isClosed(lane: Lane, submissionId: string): boolean {
  const status = lane.status[submissionId]
  return status !== undefined && TERMINAL.has(status)
}

/**
 * A terminal: close the submission it names (or the running one, when it names none), every known
 * id in `mergedSubmissionIds`, and everything folded into that turn. The first terminal for a
 * submission wins; a later one does not reopen or relabel it. Merged ids this page has never seen
 * are ignored rather than invented.
 */
function close(t: Transcript, lane: Lane, event: WireEvent, outcome: SubmissionStatus): void {
  const host = event.identity.submissionId || lane.host
  const closing = new Set<string>()
  if (host) { known(lane, host); closing.add(host) }

  const merged = Array.isArray(event.payload.mergedSubmissionIds) ? event.payload.mergedSubmissionIds : []
  for (const id of merged) if (typeof id === 'string' && id in lane.status) closing.add(id)
  for (const id of host ? lane.attached[host] ?? [] : []) closing.add(id)
  for (const id of lane.attachedToUnknown) closing.add(id)

  for (const id of closing) if (!isClosed(lane, id)) lane.status[id] = outcome

  if (host) lane.attached[host] = []
  lane.attachedToUnknown = []
  if (lane.host && closing.has(lane.host)) lane.host = null
  if (lane.turn && closing.has(lane.turn.submissionId)) endCard(t, lane, event.emittedAt)
}

/** What qualifies an answer, if anything: shortened, partial, unfinished, or empty. */
export function replyNote(payload: Record<string, unknown>): string | null {
  const empty = text(payload.text).trim() === ''
  if (payload.truncated === true) return 'This answer was shortened.'
  if (payload.isPartial === true) return 'This answer is partial.'
  if (payload.completion === 'incomplete' || payload.completion === 'failed') return 'This turn did not finish normally.'
  if (empty) return payload.completion === 'idle' ? 'The agent had nothing to add.' : 'No answer was produced.'
  return null
}

// ── what the view derives ───────────────────────────────────────────────────

/** A card's name on the page. The running card has its own, so a turn that ends starts out closed. */
export function cardId(turn: TurnCard, live: boolean): string {
  return `${live ? 'live' : 'turn'}:${turnKey(turn)}${turn.agent ? `:${turn.agent.id}` : ''}`
}

const saidIn = (card: TurnCard) => card.steps.filter(step => step.type === 'agent')

/** Every message and line of a stretch of thread, with what was said inside the cards. */
export function linesIn(entries: readonly Entry[], turns: readonly TurnCard[]): Exclude<Entry, { type: 'turn' }>[] {
  return [...entries.flatMap(entry => (entry.type === 'turn' ? saidIn(entry.turn) : [entry])), ...turns.flatMap(saidIn)]
}

/** The same for a transcript. */
export function linesOf(t: Pick<Transcript, 'entries' | 'turn' | 'agents'>): Exclude<Entry, { type: 'turn' }>[] {
  return linesIn(t.entries, openTurns(t))
}

/** The card a message is in, by the message's `key`; null when it is in none. */
export function cardHolding(t: Pick<Transcript, 'entries' | 'turn' | 'agents'>, key: string): TurnCard | null {
  const cards = [...t.entries.flatMap(entry => (entry.type === 'turn' ? [entry.turn] : [])), ...openTurns(t)]
  return cards.find(card => card.steps.some(step => step.type === 'agent' && step.key === key)) ?? null
}

/**
 * How much a turn did: `14 steps`, or `14+ steps` when it did more than this page holds. With its
 * tools expired only the messages can be counted.
 */
export function stepsLabel({ steps, partial }: TurnCard): string {
  if (partial && steps.every(step => step.type === 'agent')) return steps.length === 1 ? '1 message' : `${steps.length} messages`
  return partial ? `${steps.length}+ steps` : steps.length === 1 ? '1 step' : `${steps.length} steps`
}

/** The steps with runs of one tool folded: `Read, Read, Bash` is `Read ×2`, `Bash`. */
export function foldSteps(steps: readonly TurnStep[]): { step: TurnStep; count: number }[] {
  const out: { step: TurnStep; count: number }[] = []
  for (const step of steps) {
    const last = out[out.length - 1]
    if (step.type === 'tool' && last?.step.type === 'tool' && last.step.tool === step.tool) last.count++
    else out.push({ step, count: 1 })
  }
  return out
}

/** How long something has run, as `0:07`, `12:40` or `1:02:05`. */
export function formatElapsed(ms: number): string {
  const total = Math.max(0, Math.floor(ms / 1000))
  const hours = Math.floor(total / 3600)
  const minutes = Math.floor((total % 3600) / 60)
  const seconds = String(total % 60).padStart(2, '0')
  return hours > 0 ? `${hours}:${String(minutes).padStart(2, '0')}:${seconds}` : `${minutes}:${seconds}`
}

/** The local calendar day a moment falls on, as a number that only compares: days are equal or not. */
export function dayKey(at: number): number {
  const d = new Date(at)
  return d.getFullYear() * 10000 + (d.getMonth() + 1) * 100 + d.getDate()
}

/** What a day separator says: Today, Yesterday, or the date (with the year when it is another). */
export function dayLabel(at: number, now: number): string {
  const day = new Date(at)
  const today = new Date(now)
  if (dayKey(at) === dayKey(now)) return 'Today'
  const yesterday = new Date(today.getFullYear(), today.getMonth(), today.getDate() - 1)
  if (dayKey(at) === dayKey(yesterday.getTime())) return 'Yesterday'
  return day.toLocaleDateString(undefined, {
    weekday: 'short', day: 'numeric', month: 'short',
    ...(day.getFullYear() === today.getFullYear() ? {} : { year: 'numeric' }),
  })
}

/** The time of day beside a message. */
export function timeLabel(at: number): string {
  return new Date(at).toLocaleTimeString(undefined, { hour: 'numeric', minute: '2-digit' })
}

/** How long ago, in a few characters, for a list: `now`, `5m`, `3h`, `2d`, then a date. */
export function agoLabel(at: number, now: number): string {
  const seconds = Math.max(0, Math.floor((now - at) / 1000))
  if (seconds < 60) return 'now'
  if (seconds < 3600) return `${Math.floor(seconds / 60)}m`
  if (seconds < 86400) return `${Math.floor(seconds / 3600)}h`
  if (seconds < 7 * 86400) return `${Math.floor(seconds / 86400)}d`
  return new Date(at).toLocaleDateString(undefined, { day: 'numeric', month: 'short' })
}

/** A message in one line, for quoting it somewhere small: its start, with an ellipsis when cut. */
export function excerpt(text: string, max = 140): string {
  const line = text.replace(/\s+/g, ' ').trim()
  return line.length > max ? `${line.slice(0, max).trimEnd()}…` : line
}

/** What a reply points at, as a client shows it: who wrote it and how it starts. */
export interface Quoted {
  /** The `key` of the message. */
  key: string
  who: 'you' | 'agent'
  text: string
  /** Who that was, in a room. */
  from?: Actor
  /** It was deleted (#986). `text` is empty. */
  deleted?: true
}

/**
 * The message an entry answers, looked up among those this page holds. Null when it answers
 * nothing; a message that has aged out of the conversation is found by nobody and reported with
 * empty text, so the reply still says it was one. So is one that was `deleted`, and it says that.
 */
export function quotedBy(entry: Entry, byKey: ReadonlyMap<string, Entry>, deleted?: ReadonlySet<string>): Quoted | null {
  if ((entry.type !== 'you' && entry.type !== 'agent') || !entry.replyTo) return null
  if (deleted?.has(entry.replyTo)) return { key: entry.replyTo, who: 'agent', text: '', deleted: true }
  const target = byKey.get(entry.replyTo)
  if (!target || target.type === 'system' || target.type === 'turn') return { key: entry.replyTo, who: 'agent', text: '' }
  const words = target.text.trim() !== '' ? target.text
    : target.type === 'you' ? attachmentWords(target.attachments)
    : ''
  return { key: target.key, who: target.type, text: excerpt(words), ...(target.from ? { from: target.from } : {}) }
}

/** A message that was only files, in words: `A picture`, `3 pictures`, `A file`, `2 files`. Empty for none. */
export function attachmentWords(attachments: readonly AttachmentRef[]): string {
  if (attachments.length === 0) return ''
  const noun = attachments.every(isImageAttachment) ? 'picture' : 'file'
  return attachments.length === 1 ? `A ${noun}` : `${attachments.length} ${noun}s`
}
