// One agent's chat thread, kept connected: open, catch up, attach the stream, reconnect.
//
// Everything outside the page's own logic is passed in (fetch, the socket, timers, randomness), so
// tests drive it with fakes and the component gives it the browser's.
//
// The order of one connection is catch-up first, then the stream attached at the cursor catch-up
// ended on. The stream replays the committed log after that cursor before it goes live, so nothing
// appended in between is missed, and what it replays is small: attaching with an old cursor would
// make it replay history into a buffer that overflows. Every reconnect is the same cycle from the
// cursor the page holds, which is how a dropped network catches up.

import {
  AGENT_UNAVAILABLE, BACKOFF_RESET_MS, DEFAULT_LIMITS, LIVENESS_TIMEOUT_MS, NO_SPEECH, PONG_FRAME,
  cancelBody, closeAction, conversationPath, errorCode, eventsUrl, failureAction, newIdentifier, openBody,
  aroundEventsUrl, olderEventsUrl, parseFrame, readSearch, searchUrl, readAcceptedSeq, readCatchUp, readLimits, readNextSeq, readOpen, readReservation, readSpeech,
  reconnectDelayMs, reserveBody,
  reactionBody, reactionProblem, reactionsPath, readReactionAnswer,
  deletedIn, deletionProblem, messagePath,
  sendProblem, streamUrl, submitBody, uploadProblem, utf8Bytes, MAX_ATTACHMENTS,
} from './chatProtocol.ts'
import type { AttachmentRef, CatchUpPage, ChatLimits, ChatSpeech, FailureAction, Refusal, SearchMatch, WireEvent } from './chatProtocol'
import { NO_REACTIONS, applyChanges, applyPage, applySnapshot, type Reactions } from './chatReactions.ts'
import { sha256Hex } from './sha256.ts'
import {
  applyEvents, applyGap, emptyTranscript, isTurnRunning, linesOf, prependEvents, tailTranscript, withoutDeleted, type Quoted, type Transcript,
} from './chatTranscript.ts'

/** A stream as the connection uses it. The component adapts a browser WebSocket to this. */
export interface StreamHandle {
  send(data: string): void
  /** Close, and deliver no more frames or closes to the handlers. */
  close(): void
}

export interface StreamHandlers {
  message(data: unknown): void
  close(code: number, reason: string): void
}

export interface ChatDeps {
  /** `apiFetch`: same origin, the session cookie, and the write header. */
  fetch(url: string, init?: RequestInit): Promise<Response>
  openStream(url: string, handlers: StreamHandlers): StreamHandle
  /** Run `fn` after `ms`; the returned function cancels it. */
  schedule(fn: () => void, ms: number): () => void
  random(): number
  now(): number
  wsBase: string
  clientInstanceId: string
  newId?: () => string
}

export type StopReason =
  /** This conversation was opened in another tab of this browser. */
  | 'superseded'
  | 'agent-unavailable'
  | 'signed-out'
  /** The chat service has no conversation routes. */
  | 'not-set-up'
  /** The chat service will not let this person read the conversation (4403). */
  | 'forbidden'
  /** A refusal asking again cannot change. */
  | 'refused'

/** A file picked for a message, ready to go up: the bytes the chat service will get. */
export interface OutgoingFile {
  /** This page's own name for it, for a list key and for taking it back out. */
  id: string
  fileName: string
  /** A picture the model is shown, or a file the agent opens with its tools. */
  kind: 'image' | 'file'
  contentType: string
  bytes: Uint8Array
  /** Something an `<img>` can show while the bytes are only here, when it is a picture. */
  previewUrl: string | null
  /** The chat service's id for it once it has gone up and been checked. */
  attachmentId: string | null
}

/** A message this page sent, until the transcript shows it. */
export interface PendingSend {
  /** A definite refusal before acceptance allows the person to remove the reply explicitly. */
  canRemoveReply?: boolean
  submissionId: string
  text: string
  /** The files that go with it, in the order they were picked. */
  files: OutgoingFile[]
  /** The message it answers, when it answers one: its event id, and how to show it until the thread does. */
  replyTo?: Quoted | null
  /** Its words were dictated (#831): the agent is told they may be mis-heard. */
  transcribed?: true
  status: 'sending' | 'sent' | 'failed'
  /** The seq the message takes in the conversation, once the chat service has said. */
  acceptedSeq: number | null
  /** Where the conversation stood when this was sent: the message itself can only come after. */
  sentAfterSeq?: number
  problem: string | null
  canRetry: boolean
}

export interface ChatState {
  phase: 'connecting' | 'live' | 'waiting' | 'stopped'
  /** The stream has said hello at least once: a later `connecting` is a reconnect. */
  connectedOnce: boolean
  stopReason: StopReason | null
  /** Why the page is waiting or stopped, in words. */
  problem: string | null
  conversationId: string | null
  transcript: Transcript
  /** What is on the messages (#878), for the live transcript and a stretch jumped to alike. */
  reactions: Reactions
  /** The chat service takes reactions: the thread offers them. */
  canReact: boolean
  /**
   * The messages known to be deleted (#986), by event id. Kept, so that a page read before one was
   * deleted and answered after it cannot bring it back.
   */
  deleted: ReadonlySet<string>
  /** Sends not yet in the transcript, oldest first. */
  pending: PendingSend[]
  limits: ChatLimits
  /** The speech routes the chat service has: Mic and Listen are offered only for these. */
  speech: ChatSpeech
  /** A Stop was asked for and the turn has not ended yet. */
  stopping: boolean
  /** In a room (#877): the turns a Stop was asked for, by submission id. */
  stoppingTurns: string[]
  /** A Stop, a reaction, a deletion or a link to a message that did not go through, in words. */
  notice: string | null
  /** The chat service said it takes no files: the composer stops offering them. */
  filesOff: boolean
  /** Reading the page of messages above the oldest one shown (#832). */
  older: 'idle' | 'loading' | 'failed'
  /**
   * The `nextSeq` the open answered with, until the thread's newest page has been read (#832). Kept
   * in the state, not in one connect, so a retry after a failed read and a thread left mid-read and
   * opened again read that page too instead of the whole history from its start.
   */
  pendingTail: number | null
  /**
   * An older stretch of the thread the person jumped to (#833), shown instead of the live end while
   * the live transcript goes on following the stream underneath. It pages up and down; once it
   * reaches what the live transcript holds the two are one again. Null at the live end.
   */
  jump: { transcript: Transcript; hasNewer: boolean } | null
  /** Reading the page below a jumped-to stretch (#833). */
  newer: 'idle' | 'loading' | 'failed'
}

/** A page of search matches, newest first (#833). */
export interface SearchPage {
  matches: SearchMatch[]
  hasMore: boolean
}

/** How many matches a search page holds. */
export const SEARCH_PAGE = 20

/** Whether a transcript holds the event at a seq, or shows the message with an event id. */
function holds(transcript: Transcript, target: number | string): boolean {
  if (typeof target === 'string') return linesOf(transcript).some(line => line.type !== 'system' && line.key === target)
  return transcript.firstSeq > 0 && target >= transcript.firstSeq && target <= transcript.lastSeq
}

/** A hard stop on paging, so an answer that always says `hasMore` cannot spin the page. */
const MAX_CATCH_UP_PAGES = 200

/** How many events a thread opens with, and how many each page above it adds (#832). */
export const HISTORY_PAGE = 100

/** How long a Stop in a room waits to be seen to work before the page says that it did not. */
export const STOP_WAIT_MS = 15_000

/** What a room is opened by: it is there already, and nobody opens it by an agent's name. */
export interface RoomTarget {
  conversationId: string
  /** The seq its next event took when it was last listed. */
  nextSeq: number
}

interface Answer { status: number; body: unknown }

export class ChatConnection {
  private state: ChatState
  private generation = 0
  private failures = 0
  private disposed = false
  private stream: StreamHandle | null = null
  private cancelTimer: (() => void) | null = null
  private cancelWatchdog: (() => void) | null = null
  private limitsRead = false
  /** Bumped by every jump and by leaving one (#833): a window read for an earlier one is dropped. */
  private jumpGeneration = 0
  private stopAskedAtSeq = 0
  /** In a room: the turns a Stop was asked for, by submission id. */
  private readonly turnStops = new Map<string, { agent: string; askedAtSeq: number; forget: () => void }>()
  private readonly newId: () => string
  // Plain fields rather than constructor parameter properties: `npm test` runs this file through
  // Node's type stripping, which does not support them.
  /** The agent the thread is with; null in a room. */
  private readonly agent: string | null
  private readonly deps: ChatDeps
  private readonly onChange: (state: ChatState) => void

  constructor(target: string | RoomTarget, deps: ChatDeps, onChange: (state: ChatState) => void, retained?: ChatState) {
    const room = typeof target === 'string' ? null : target
    this.agent = typeof target === 'string' ? target : null
    this.deps = deps
    this.onChange = onChange
    this.newId = deps.newId ?? (() => newIdentifier())
    this.state = retained ? { ...retained, phase: 'connecting', stopping: false, stoppingTurns: [], older: 'idle', newer: 'idle' } : {
      phase: 'connecting', connectedOnce: false, stopReason: null, problem: null, conversationId: room?.conversationId ?? null,
      transcript: emptyTranscript(), reactions: NO_REACTIONS, canReact: false, deleted: new Set(), pending: [], limits: DEFAULT_LIMITS, speech: NO_SPEECH, stopping: false, stoppingTurns: [],
      notice: null, filesOff: false, older: 'idle', pendingTail: room && room.nextSeq > 1 ? room.nextSeq : null, jump: null, newer: 'idle',
    }
  }

  get current(): ChatState { return this.state }

  start(): void { void this.connect() }

  /** Connect again now: after a stop, or instead of waiting out a backoff. */
  reconnectNow(): void {
    if (this.disposed) return
    this.failures = 0
    void this.connect()
  }

  /** The browser came back online: skip the rest of a backoff. */
  nudge(): void {
    if (!this.disposed && this.state.phase === 'waiting') void this.connect()
  }

  dispose(): void {
    // Navigation cannot tell whether an in-flight POST committed. Retain its text and IDs as
    // uncertain, with an explicit same-ID retry, rather than discarding it or auto-resending.
    this.update({ pending: this.state.pending.map(p => p.status === 'sending'
      ? { ...p, status: 'failed', problem: 'The send outcome is unknown. Retry with the same message id.', canRetry: true }
      : p) })
    this.forgetTurnStops()
    this.disposed = true
    this.generation++
    this.clearTimer()
    this.dropStream()
  }

  // ── connecting ────────────────────────────────────────────────────────────

  private async connect(): Promise<void> {
    const generation = ++this.generation
    this.clearTimer()
    this.dropStream()
    this.update({ phase: 'connecting', stopReason: null })

    const refusal = await this.prepare(generation)
    if (generation !== this.generation) return
    if (refusal) { this.onRefusal(refusal.action, refusal.problem); return }
    this.attach(generation)
  }

  /** The session limits, the conversation, and everything after the cursor. Null when all went well. */
  private async prepare(generation: number): Promise<{ action: FailureAction; problem: string } | null> {
    if (!this.limitsRead) {
      const answer = await this.request('/v1/session')
      if (generation !== this.generation) return null
      if (answer.status !== 200) return this.refused('session', answer)
      this.limitsRead = true
      this.update({ limits: readLimits(answer.body), speech: readSpeech(answer.body) })
    }

    if (!this.state.conversationId) {
      const answer = await this.request('/v1/conversations', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(openBody(this.agent!, this.deps.clientInstanceId)),
      })
      if (generation !== this.generation) return null
      const conversationId = answer.status === 200 ? readOpen(answer.body) : null
      if (!conversationId) return this.refused('open', answer)
      const nextSeq = readNextSeq(answer.body)
      this.update({ conversationId, pendingTail: nextSeq !== null && nextSeq > 1 ? nextSeq : null })
    }

    const conversationId = this.state.conversationId!

    // A thread this page holds nothing of opens at its end (#832): the newest page, then forward
    // from there as always, so whatever was appended after the open still arrives. History above it
    // is read when the person scrolls up to it.
    const tail = this.state.pendingTail
    if (tail !== null && this.state.transcript.lastSeq === 0) {
      const answer = await this.request(olderEventsUrl(conversationId, tail, HISTORY_PAGE))
      if (generation !== this.generation) return null
      const read = answer.status === 200 ? readCatchUp(answer.body) : null
      if (!read) return this.refused('catch-up', answer)
      this.takeMarks(read)
      // A chat service from before #832 ignores beforeSeq and answers the first page instead. Its
      // cursor gives it away; that page, with its gap, is then the start of an ordinary catch-up.
      this.setTranscript(read.nextAfterSeq === tail - 1
        ? tailTranscript(read.events, read.hasMore)
        : applyEvents(read.gap ? applyGap(this.state.transcript, read.gap) : this.state.transcript, read.events))
    }
    if (this.state.pendingTail !== null) this.update({ pendingTail: null })

    let cursorReset = false
    for (let page = 0; page < MAX_CATCH_UP_PAGES; page++) {
      const answer = await this.request(eventsUrl(conversationId, this.state.transcript.lastSeq, this.state.limits.catchUpLimitMax))
      if (generation !== this.generation) return null

      const read = answer.status === 200 ? readCatchUp(answer.body) : null
      if (read) {
        this.takeMarks(read)
        let transcript = read.gap ? applyGap(this.state.transcript, read.gap) : this.state.transcript
        transcript = applyEvents(transcript, read.events)
        this.setTranscript(transcript)
        if (!read.hasMore) return null
        continue
      }

      const refusal = this.refused('catch-up', answer)
      // The page's cursor is not a position in this conversation (a restored database): read the
      // conversation again from its start, once.
      if (refusal.action === 'reset-cursor' && !cursorReset) {
        cursorReset = true
        this.resetTranscript()
        continue
      }
      return refusal
    }
    return null
  }

  private refused(step: 'session' | 'open' | 'catch-up', answer: Answer): { action: FailureAction; problem: string } {
    const refusal: Refusal = { httpStatus: answer.status, code: errorCode(answer.body) }
    // A 200 that could not be read is a broken answer, not a refusal.
    const action = answer.status === 200 ? 'retry' : failureAction(step, refusal)
    return { action, problem: describe(action, refusal) }
  }

  private onRefusal(action: FailureAction, problem: string): void {
    switch (action) {
      case 'signed-out':
      case 'agent-unavailable':
      case 'not-set-up':
      case 'refused':
        this.stop(action, problem)
        return
      case 'reopen':
        // A room is not opened again: it was closed, or the person was taken out of it.
        if (this.agent === null) { this.stop('forbidden', ROOM_GONE); return }
        // Gone for this person: open the thread again from nothing. Sends it had accepted went
        // with it; a failed one stays, to be retried into the new thread.
        this.resetTranscript()
        this.update({ conversationId: null, pending: this.state.pending.filter(p => p.status !== 'sent') })
        this.retryLater(problem)
        return
      default:
        this.retryLater(problem)
    }
  }

  private attach(generation: number): void {
    const conversationId = this.state.conversationId!
    let connectedAt: number | null = null
    let handle: StreamHandle | null = null

    const mine = () => handle !== null && this.stream === handle && generation === this.generation

    handle = this.deps.openStream(
      streamUrl(this.deps.wsBase, conversationId, this.deps.clientInstanceId, this.state.transcript.lastSeq),
      {
        message: data => {
          if (!mine()) return
          this.armWatchdog()
          const frame = parseFrame(data)
          if (frame.type === 'hello') {
            connectedAt = this.deps.now()
            this.update({ phase: 'live', connectedOnce: true, problem: null })
          } else if (frame.type === 'ping') {
            try { handle!.send(PONG_FRAME) } catch { /* the close that follows decides */ }
          } else if (frame.type === 'event') {
            this.applyLive([frame.event])
          }
        },
        close: (code, reason) => {
          if (!mine()) return
          this.stream = null
          this.clearWatchdog()
          if (connectedAt !== null && this.deps.now() - connectedAt >= BACKOFF_RESET_MS) this.failures = 0

          const action = closeAction(code, reason)
          if (action.type === 'superseded') {
            this.stop('superseded', 'This chat is open in another tab of this browser.')
          } else if (action.type === 'forbidden') {
            this.stop('forbidden', this.agent === null ? ROOM_GONE : 'The chat service does not let this account read this conversation.')
          } else if (action.type === 'wait') {
            this.retryAfter(action.seconds * 1000, 'The chat service asked this page to wait.')
          } else {
            this.retryLater('The connection to the chat service was lost.')
          }
        },
      },
    )
    this.stream = handle
    // Also bounds a stream that never opens: the server says hello as soon as it accepts.
    this.armWatchdog()
  }

  private retryLater(problem: string): void {
    this.retryAfter(reconnectDelayMs(this.failures++, this.deps.random()), problem)
  }

  private retryAfter(ms: number, problem: string): void {
    // Ends whatever cycle is in flight, so only the timer below connects again.
    this.generation++
    this.dropStream()
    this.clearTimer()
    this.update({ phase: 'waiting', problem })
    this.cancelTimer = this.deps.schedule(() => { this.cancelTimer = null; void this.connect() }, ms)
  }

  private stop(reason: StopReason, problem: string): void {
    this.generation++
    this.dropStream()
    this.clearTimer()
    this.update({ phase: 'stopped', stopReason: reason, problem })
  }

  private armWatchdog(): void {
    this.clearWatchdog()
    this.cancelWatchdog = this.deps.schedule(() => {
      this.cancelWatchdog = null
      this.retryLater('The connection to the chat service went quiet.')
    }, LIVENESS_TIMEOUT_MS)
  }

  private clearWatchdog(): void {
    this.cancelWatchdog?.()
    this.cancelWatchdog = null
  }

  private clearTimer(): void {
    this.cancelTimer?.()
    this.cancelTimer = null
  }

  private dropStream(): void {
    this.clearWatchdog()
    const stream = this.stream
    this.stream = null
    try { stream?.close() } catch { /* already gone */ }
  }

  /**
   * Read the page above the oldest message shown and put it in front (#832). Nothing happens while
   * a page is already on its way, or when the chat service said there is nothing further up. A page
   * that arrives after the thread was read again from its start is dropped: it belongs above a
   * transcript that is no longer there.
   */
  async loadOlder(): Promise<void> {
    const conversationId = this.state.conversationId
    // Above what is shown: the jumped-to stretch when there is one (#833), else the live end.
    const shown = this.state.jump?.transcript ?? this.state.transcript
    const firstSeq = shown.firstSeq
    if (this.disposed || !conversationId || !shown.hasOlder || firstSeq < 1 || this.state.older === 'loading') return
    this.update({ older: 'loading' })
    const answer = await this.request(olderEventsUrl(conversationId, firstSeq, HISTORY_PAGE))
    if (this.disposed) return
    const now = this.state.jump?.transcript ?? this.state.transcript
    if (this.state.conversationId !== conversationId || now.firstSeq !== firstSeq) {
      this.update({ older: 'idle' })
      return
    }
    const read = answer.status === 200 ? readCatchUp(answer.body) : null
    if (!read) { this.update({ older: 'failed' }); return }
    this.takeMarks(read)
    // Not `now`: this page may just have said that one of the messages held was deleted.
    const held = this.state.jump?.transcript ?? this.state.transcript
    const transcript = withoutDeleted(prependEvents(held, read.events, read.hasMore), this.state.deleted)
    if (this.state.jump) this.update({ jump: { ...this.state.jump, transcript }, older: 'idle' })
    else { this.setTranscript(transcript); this.update({ older: 'idle' }) }
  }

  /**
   * Search this conversation (#833): a page of matches, newest first, below `beforeSeq` when given.
   * Null when it could not be answered.
   */
  async search(q: string, beforeSeq: number | null = null): Promise<SearchPage | null> {
    const conversationId = this.state.conversationId
    if (this.disposed || !conversationId || q.trim() === '') return null
    const answer = await this.request(searchUrl(conversationId, q.trim(), beforeSeq, SEARCH_PAGE))
    const page = answer.status === 200 ? readSearch(answer.body) : null
    return page && { ...page, matches: page.matches.filter(match => !this.state.deleted.has(match.eventId)) }
  }

  /**
   * Show the message a link names (#978), by its event id, or say why it is not shown. The thread
   * stays as it is then.
   */
  async openMessage(eventId: string): Promise<boolean> {
    this.dismissNotice()
    const shown = await this.jumpTo(eventId)
    if (shown === 'missing') this.update({ notice: 'Message not found in this thread.' })
    if (shown === 'failed') this.update({ notice: 'The linked message could not be loaded. Open the link again to retry.' })
    return shown === 'shown'
  }

  /**
   * Show the message at a seq (#833) or with an event id (#978). One the page already holds is shown
   * where it is; any other is read as a window around it, which joins the live end straight away when
   * it reaches it. `missing` when the thread has no such message; `failed` when the window could not
   * be read; `superseded` when another jump, or leaving the stretch, came first — its window is then
   * dropped, so a slow answer never undoes a later choice.
   */
  async jumpTo(target: number | string): Promise<'shown' | 'missing' | 'failed' | 'superseded'> {
    const conversationId = this.state.conversationId
    if (this.disposed || !conversationId) return 'failed'
    const generation = ++this.jumpGeneration
    if (holds(this.state.transcript, target)) {
      if (this.state.jump) this.update({ jump: null, newer: 'idle' })
      return 'shown'
    }
    if (this.state.jump && holds(this.state.jump.transcript, target)) return 'shown'

    const answer = await this.request(aroundEventsUrl(conversationId, target, HISTORY_PAGE))
    if (this.disposed || this.state.conversationId !== conversationId) return 'failed'
    if (generation !== this.jumpGeneration) return 'superseded'
    // 400: what the link names is no event id at all.
    if (typeof target === 'string' && (answer.status === 404 || answer.status === 400)) return 'missing'
    const read = answer.status === 200 ? readCatchUp(answer.body) : null
    // A chat service from before aroundEventId ignores it and answers the first page, which is no window.
    if (!read || read.hasNewer === null) return 'failed'
    this.takeMarks(read)
    const window = withoutDeleted(tailTranscript(read.events, read.hasOlder === true), this.state.deleted)
    // An event that is no message, such as a tool starting, or a message deleted since the answer.
    if (typeof target === 'string' && !holds(window, target)) return 'missing'
    this.showStretch(window, read.hasNewer === true)
    return 'shown'
  }

  /** Read the page below a jumped-to stretch (#833), and rejoin the live end when it gets there. */
  async loadNewer(): Promise<void> {
    const conversationId = this.state.conversationId
    const jump = this.state.jump
    if (this.disposed || !conversationId || !jump || !jump.hasNewer || this.state.newer === 'loading') return
    this.update({ newer: 'loading' })
    const lastSeq = jump.transcript.lastSeq
    const answer = await this.request(eventsUrl(conversationId, lastSeq, HISTORY_PAGE))
    if (this.disposed) return
    if (this.state.jump?.transcript.lastSeq !== lastSeq) { this.update({ newer: 'idle' }); return }
    const read = answer.status === 200 ? readCatchUp(answer.body) : null
    if (!read) { this.update({ newer: 'failed' }); return }
    this.takeMarks(read)
    this.showStretch(withoutDeleted(applyEvents(this.state.jump.transcript, read.events), this.state.deleted), read.hasMore)
    this.update({ newer: 'idle' })
  }

  /** Back to the live end (#833). */
  /** Drop a window still on its way (#833); a stretch already shown stays. */
  cancelJump(): void {
    this.jumpGeneration++
  }

  leaveJump(): void {
    // A window still on its way belongs to the jump being left.
    this.jumpGeneration++
    if (this.state.jump) this.update({ jump: null, newer: 'idle' })
  }

  /**
   * Show a stretch of the thread: on its own while there is a hole between it and the live end, or
   * folded into the live transcript once it reaches it — then there is one transcript again.
   */
  private showStretch(stretch: Transcript, hasNewer: boolean): void {
    const live = this.state.transcript
    const reaches = !hasNewer || (live.firstSeq > 0 && stretch.lastSeq + 1 >= live.firstSeq)
    if (reaches && stretch.firstSeq > 0 && (live.firstSeq === 0 || stretch.firstSeq < live.firstSeq)) {
      this.setTranscript(prependEvents(live, stretch.events, stretch.hasOlder))
      this.update({ jump: null })
    } else if (reaches) {
      this.update({ jump: null })
    } else {
      this.update({ jump: { transcript: stretch, hasNewer } })
    }
  }

  // ── the transcript ────────────────────────────────────────────────────────

  private applyLive(events: WireEvent[]): void {
    this.setReactions(applyChanges(this.state.reactions, events))
    this.takeDeleted(deletedIn(events))
    this.setTranscript(applyEvents(this.state.transcript, events))
  }

  /** What a page of history says about messages: the reactions on its own (#878), and which were deleted (#986). */
  private takeMarks(page: CatchUpPage): void {
    if (page.reactionsAsOfSeq !== null && !this.state.canReact) this.update({ canReact: true })
    this.setReactions(applyPage(this.state.reactions, page))
    this.takeDeleted(deletedIn(page.events))
  }

  /** Take deleted messages (#986) out of everything held: the thread, a stretch jumped to, and what quotes them. */
  private takeDeleted(eventIds: readonly string[]): void {
    if (eventIds.every(id => this.state.deleted.has(id))) return
    const deleted = new Set([...this.state.deleted, ...eventIds])
    const { jump } = this.state
    this.update({
      deleted,
      jump: jump && { ...jump, transcript: withoutDeleted(jump.transcript, deleted) },
      pending: this.state.pending.map(p => (p.replyTo && deleted.has(p.replyTo.key)
        ? { ...p, replyTo: { ...p.replyTo, text: '', deleted: true as const } } : p)),
    })
    this.setTranscript(this.state.transcript)
  }

  /**
   * Delete a message for everyone (#986). It goes from the thread once the chat service has deleted
   * it, from its answer or from the stream, whichever is first.
   */
  async deleteMessage(eventId: string): Promise<void> {
    const conversationId = this.state.conversationId
    if (!conversationId || !this.canSend()) return
    const answer = await this.request(messagePath(conversationId, eventId), { method: 'DELETE' })
    if (this.disposed || this.state.conversationId !== conversationId) return
    const refusal: Refusal = { httpStatus: answer.status, code: errorCode(answer.body) }
    // Not found is one already deleted: from another page, or by a request whose answer was lost.
    const gone = answer.status === 204 || refusal.code === 'event_not_found'
    if (gone) this.takeDeleted([eventId])
    this.update({ notice: gone ? null : deletionProblem(refusal) })
  }

  private setReactions(reactions: Reactions): void {
    if (reactions !== this.state.reactions) this.update({ reactions })
  }

  /**
   * Put an emoji on a message or take it off (#878). It shows once the chat service has it, from its
   * answer or from the stream, whichever is first.
   */
  async react(eventId: string, emoji: string, on: boolean): Promise<void> {
    const conversationId = this.state.conversationId
    if (!conversationId || !this.canSend()) return
    const path = reactionsPath(conversationId, eventId)
    const answer = on
      ? await this.request(path, {
        method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(reactionBody(emoji)),
      })
      : await this.request(`${path}?emoji=${encodeURIComponent(emoji)}`, { method: 'DELETE' })
    if (this.disposed || this.state.conversationId !== conversationId) return
    const now = answer.status === 200 ? readReactionAnswer(answer.body) : null
    if (now) this.setReactions(applySnapshot(this.state.reactions, eventId, now.reactions, now.asOfSeq))
    this.update({ notice: now ? null : reactionProblem({ httpStatus: answer.status, code: errorCode(answer.body) }) })
  }

  /** Start the transcript over, to be read again from the conversation's start. */
  private resetTranscript(): void {
    this.forgetTurnStops()
    this.update({ transcript: emptyTranscript(), reactions: NO_REACTIONS, stopping: false })
  }

  /** A new transcript, without what was deleted, with the sends it now shows dropped and a finished Stop cleared. */
  private setTranscript(next: Transcript): void {
    const transcript = withoutDeleted(next, this.state.deleted)
    if (transcript === this.state.transcript) return
    const pending = this.state.pending.filter(p => p.acceptedSeq === null || p.acceptedSeq > transcript.lastSeq)
    const stopping = this.state.stopping && isTurnRunning(transcript) && transcript.lastAckSeq <= this.stopAskedAtSeq
    this.update({
      transcript,
      pending: pending.length === this.state.pending.length ? this.state.pending : pending,
      stopping,
    })
    for (const [submissionId, stop] of this.turnStops) {
      const lane = transcript.agents.get(stop.agent)
      const running = lane?.host === submissionId || lane?.turn?.submissionId === submissionId
      if (!running || lane.lastAckSeq > stop.askedAtSeq) this.forgetTurnStop(submissionId)
    }
  }

  // ── sending ───────────────────────────────────────────────────────────────

  /** Whether the composer may send now. */
  canSend(): boolean {
    return !this.disposed && this.state.conversationId !== null && this.state.phase !== 'stopped'
  }

  /** Send a message, with any files picked for it. Returns why it was not sent, or null. */
  send(text: string, files: readonly OutgoingFile[] = [], replyTo: PendingSend['replyTo'] = null, transcribed = false): string | null {
    if (!this.canSend()) return 'Not connected yet.'
    if (text.trim() === '' && files.length === 0) return 'Type a message first.'
    if (utf8Bytes(text) > this.state.limits.inboundTextBytes) return 'This message is too long to send.'
    if (files.length > MAX_ATTACHMENTS) return `A message carries at most ${MAX_ATTACHMENTS} files.`

    const pending: PendingSend = {
      submissionId: this.newId(), text, files: [...files], status: 'sending', acceptedSeq: null, problem: null, canRetry: false,
      ...(replyTo ? { replyTo } : {}),
      ...(transcribed ? { transcribed: true as const } : {}),
      sentAfterSeq: this.state.transcript.lastSeq,
    }
    this.update({ pending: [...this.state.pending, pending] })
    void this.post(pending.submissionId)
    return null
  }

  /** Send a failed message again, with the same ids, so it cannot run twice. */
  retry(submissionId: string): void {
    const pending = this.state.pending.find(p => p.submissionId === submissionId)
    if (!pending || pending.status !== 'failed' || !pending.canRetry || !this.canSend()) return
    this.patchPending(submissionId, { status: 'sending', problem: null, canRetry: false })
    void this.post(submissionId)
  }

  /** Forget a failed message. */
  discard(submissionId: string): void {
    this.update({ pending: this.state.pending.filter(p => p.submissionId !== submissionId || p.status !== 'failed') })
  }

  removeReply(submissionId: string): void {
    const pending = this.state.pending.find(p => p.submissionId === submissionId)
    if (!pending || pending.status !== 'failed' || !pending.canRemoveReply || !pending.replyTo) return
    // Keep the text, files and idempotency identity. Never silently resend changed words.
    this.patchPending(submissionId, { replyTo: null, canRemoveReply: false, canRetry: true,
      problem: 'Reply removed. Retry to send this message without a quotation.' })
  }

  private async post(submissionId: string): Promise<void> {
    const conversationId = this.state.conversationId
    if (!this.state.pending.some(p => p.submissionId === submissionId) || !conversationId) return

    // Files first, one at a time. One that went up on an earlier try keeps its id and is not sent
    // again, so a retry costs only what failed.
    for (;;) {
      const file = this.state.pending.find(p => p.submissionId === submissionId)?.files.find(f => f.attachmentId === null)
      if (!file) break
      const result = await this.upload(conversationId, file)
      if (this.disposed) return
      if (typeof result !== 'string') {
        const problem = uploadProblem(result)
        if (problem.unsupported) this.update({ filesOff: true })
        this.patchPending(submissionId, { status: 'failed', problem: problem.message, canRetry: problem.canRetry })
        return
      }
      this.patchFiles(submissionId, f => (f.id === file.id ? { ...f, attachmentId: result } : f))
    }

    const pending = this.state.pending.find(p => p.submissionId === submissionId)
    if (!pending) return
    const attachments: AttachmentRef[] = pending.files.map(f => ({
      attachmentId: f.attachmentId!, kind: f.kind, contentType: f.contentType, byteSize: f.bytes.length, fileName: f.fileName,
    }))

    const answer = await this.request(`${conversationPath(conversationId)}/submissions`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(submitBody(pending.submissionId, pending.text, attachments, pending.replyTo?.key ?? null,
        pending.transcribed === true)),
    })
    if (this.disposed) return

    if (answer.status === 201) {
      const acceptedSeq = readAcceptedSeq(answer.body)
      if (acceptedSeq !== null && acceptedSeq <= this.state.transcript.lastSeq) {
        // The stream was quicker than the answer: the transcript already shows it.
        this.update({ pending: this.state.pending.filter(p => p.submissionId !== submissionId) })
      } else {
        this.patchPending(submissionId, { status: 'sent', acceptedSeq })
      }
      return
    }
    if (answer.status === 202) {
      // A retry of a message that was already durable. It is in the conversation, and the
      // transcript shows it from there; nothing here can say at which seq.
      this.update({ pending: this.state.pending.filter(p => p.submissionId !== submissionId) })
      return
    }

    const refusal: Refusal = { httpStatus: answer.status, code: errorCode(answer.body) }
    if (attachments.length > 0 && (refusal.code === 'attachment_not_found' || refusal.code === 'unsupported_attachments')) {
      // The chat service no longer holds a file this message names (its window ran out, or files
      // were switched off). Nothing was sent; a retry sends the files up again.
      const problem = uploadProblem(refusal)
      if (problem.unsupported) this.update({ filesOff: true })
      this.patchFiles(submissionId, f => ({ ...f, attachmentId: null }))
      this.patchPending(submissionId, { status: 'failed', problem: `Not sent. ${problem.message}`, canRetry: problem.canRetry })
      return
    }
    const problem = sendProblem(refusal)
    this.patchPending(submissionId, { status: 'failed', problem: problem.message, canRetry: problem.canRetry,
      canRemoveReply: refusal.code === 'reply_unavailable' && pending.replyTo != null })
    if (refusal.code === 'conversation_not_found' && this.state.phase !== 'stopped') {
      this.onRefusal('reopen', 'The conversation was not found.')
    }
  }

  /**
   * Put one file up: reserve a place for it, then send the bytes with the one-time token the
   * reservation gave. Answers the chat service's id for it, or why it did not go up.
   */
  private async upload(conversationId: string, file: OutgoingFile): Promise<string | Refusal> {
    const reserved = await this.request(`${conversationPath(conversationId)}/attachments`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(reserveBody({
        kind: file.kind, contentType: file.contentType, byteSize: file.bytes.length, sha256: sha256Hex(file.bytes), fileName: file.fileName,
      })),
    })
    const reservation = reserved.status === 200 || reserved.status === 201 ? readReservation(reserved.body) : null
    if (!reservation) {
      // An answer that says yes and cannot be read is a broken answer: worth one more try.
      const status = reserved.status === 200 || reserved.status === 201 ? 502 : reserved.status
      return { httpStatus: status, code: errorCode(reserved.body) }
    }

    const sent = await this.request(reservation.uploadUrl, {
      method: 'PUT',
      // The token is this upload's own credential and goes nowhere but this request.
      headers: { Authorization: `Bearer ${reservation.uploadToken}`, 'Content-Type': file.contentType },
      body: file.bytes as BodyInit,
    })
    if (sent.status === 200 || sent.status === 201) return reservation.attachmentId
    return { httpStatus: sent.status, code: errorCode(sent.body) }
  }

  private patchFiles(submissionId: string, change: (file: OutgoingFile) => OutgoingFile): void {
    this.update({
      pending: this.state.pending.map(p => (p.submissionId === submissionId ? { ...p, files: p.files.map(change) } : p)),
    })
  }

  private patchPending(submissionId: string, patch: Partial<PendingSend>): void {
    this.update({ pending: this.state.pending.map(p => (p.submissionId === submissionId ? { ...p, ...patch } : p)) })
  }

  // ── stopping a turn ───────────────────────────────────────────────────────

  /** Stop the turn that is running in this conversation. */
  async stopTurn(): Promise<void> {
    const conversationId = this.state.conversationId
    if (!conversationId || this.state.stopping || this.disposed) return
    this.stopAskedAtSeq = this.state.transcript.lastSeq
    this.update({ stopping: true, notice: null })

    const notice = await this.cancel(conversationId)
    // Sent: the turn's end, or the acknowledgement, clears `stopping`.
    if (notice !== null) this.update({ stopping: false, notice })
  }

  /**
   * Stop one agent's turn in a room (#877), and no other. The chat service answers a Stop that is
   * not this person's to give like any other and then does nothing, so one that shows no effect is
   * given up after a while.
   */
  async stopRoomTurn(turn: { agent: string; submissionId: string }): Promise<void> {
    const conversationId = this.state.conversationId
    if (!conversationId || this.disposed || this.turnStops.has(turn.submissionId)) return
    const forget = this.deps.schedule(() => {
      this.forgetTurnStop(turn.submissionId)
      this.update({ notice: `${turn.agent} has not stopped yet. Only the owner can stop a turn that also answers someone else.` })
    }, STOP_WAIT_MS)
    this.turnStops.set(turn.submissionId, { agent: turn.agent, askedAtSeq: this.state.transcript.lastSeq, forget })
    this.update({ stoppingTurns: [...this.turnStops.keys()], notice: null })

    const notice = await this.cancel(conversationId, turn)
    if (notice === null) return
    this.forgetTurnStop(turn.submissionId)
    this.update({ notice })
  }

  private forgetTurnStop(submissionId: string): void {
    this.turnStops.get(submissionId)?.forget()
    if (this.turnStops.delete(submissionId)) this.update({ stoppingTurns: [...this.turnStops.keys()] })
  }

  private forgetTurnStops(): void {
    for (const submissionId of [...this.turnStops.keys()]) this.forgetTurnStop(submissionId)
  }

  /** Send a Stop. Null once it is sent, or why it was not. */
  private async cancel(conversationId: string, turn?: { agent: string; submissionId: string }): Promise<string | null> {
    const answer = await this.request(`${conversationPath(conversationId)}:cancel`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(cancelBody(turn)),
    })
    if (answer.status === 200) return null
    const code = errorCode(answer.body)
    return code === 'agent_unavailable' ? AGENT_UNAVAILABLE
      : answer.status === 0 ? 'Stop was not sent: the chat service did not answer.'
      : `Stop was refused (${code || `HTTP ${answer.status}`}).`
  }

  dismissNotice(): void {
    if (this.state.notice !== null) this.update({ notice: null })
  }

  // ── plumbing ──────────────────────────────────────────────────────────────

  private async request(url: string, init?: RequestInit): Promise<Answer> {
    try {
      const response = await this.deps.fetch(url, init)
      let body: unknown = null
      try { body = await response.json() } catch { /* not JSON: the status decides */ }
      return { status: response.status, body }
    } catch {
      return { status: 0, body: null }
    }
  }

  private update(patch: Partial<ChatState>): void {
    if (this.disposed) return
    this.state = { ...this.state, ...patch }
    this.onChange(this.state)
  }
}

const ROOM_GONE = 'You are no longer in this room, or it was closed.'

/** Why the page is waiting or stopped, for the line above the thread. */
function describe(action: FailureAction, refusal: Refusal): string {
  switch (action) {
    case 'signed-out': return 'The chat service did not accept this browser’s sign-in. Reload the page to sign in again.'
    case 'agent-unavailable': return AGENT_UNAVAILABLE
    case 'not-set-up': return 'Chat isn’t set up on this deployment: the chat service (Fleet.Comms) has no conversations.'
    case 'reopen': return 'The conversation was not found.'
    case 'refused': return `The chat service refused this page (${refusal.code || `HTTP ${refusal.httpStatus}`}).`
    default:
      return refusal.httpStatus === 0 ? 'The chat service did not answer.'
        : refusal.httpStatus === 200 ? 'The chat service sent an answer this page cannot read.'
        : `The chat service is not available (HTTP ${refusal.httpStatus}).`
  }
}

/**
 * The sends to draw under the thread: all of them, except one the thread is already showing.
 *
 * The chat service writes a message into the conversation before it answers the request that sent
 * it, so the stream can deliver the message while its send is still unanswered. For that moment
 * the page holds it twice, and nothing yet says they are one (the answer's `acceptedSeq` is what
 * does). Drawing both would show the message doubled until the answer lands. So a send still
 * waiting for its answer is left out while the thread holds a message of the person's with the
 * same words that arrived after it was sent. Each such message hides at most one send, oldest
 * first, so two identical messages sent in a row still show as two.
 *
 * This decides only what is drawn for that moment. The send itself is settled by its answer.
 *
 * In a room (#877) someone else may write the same words: only the person's own message counts.
 */
export function pendingToShow(transcript: Transcript, pending: readonly PendingSend[], principalId?: string): PendingSend[] {
  const claimed = new Set<string>()
  return pending.filter(p => {
    if (p.status !== 'sending' || p.sentAfterSeq === undefined) return true
    const arrived = transcript.entries.find(e =>
      e.type === 'you' && (!e.from || e.from.id === principalId) && e.seq > p.sentAfterSeq! && e.text === p.text
      && e.attachments.length === p.files.length && !claimed.has(e.key))
    if (!arrived) return true
    claimed.add(arrived.key)
    return false
  })
}
