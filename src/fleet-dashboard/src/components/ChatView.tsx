import {
  useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState,
  type ClipboardEvent, type DragEvent, type FormEvent, type KeyboardEvent,
} from 'react'
import { apiFetch } from '../utils'
import { messageUrl, type ViewHash } from '../activeViews'
import { avatarSrc, roomAvatarSrc } from '../avatar'
import {
  CLIENT_INSTANCE_KEY, MAX_ATTACHMENTS, PROTOCOL, avatarKey, loadClientInstanceId, newIdentifier, pickAgent, readChatAgents, roomIdOf, shouldSendOnKey, sizeNote,
  utf8Bytes, wsBaseFor, type Actor, type ChatAgent, type SearchMatch,
} from '../chatProtocol'
import { composerPlaceholder, mayStop, mentionAt, mentionMatches, roomParticipants, roomsOf, type RoomThread } from '../chatRooms'
import { chatStarters } from '../chatStarters'
import { ChatConnection, pendingToShow, type ChatDeps, type ChatState, type OutgoingFile } from '../chatConnection'
import {
  agoLabel, cardHolding, cardId, isTurnRunning, linesOf, openTurns, runningTurns, waitingAgents, type Quoted, type TurnCard,
} from '../chatTranscript'
import { agentStanding, isUnread, sortChatAgents, threadPreview } from '../chatActivity'
import {
  readScopedDictated, readScopedDraft, readScopedLastAgent,
  writeScopedDictated, writeScopedDraft, writeScopedLastAgent,
} from '../chatStorage'
import { browserJpegEncoder, prepareFile, sizeLabel } from '../chatFiles'
import { micProblem, transcribe, withDictation } from '../chatSpeech'
import { chatActivity, useChatActivity } from '../hooks/useChatActivity'
import { useTick } from '../hooks/useTick'
import { WELCOME_GREETING_PROMPT } from '../setupWizard'
import type { AgentState } from '../types'
import Avatar from './Avatar'
import ChatTranscript, { entryElementId, quotedName, type StopState } from './ChatTranscript'
import ForwardDialog, { type Forwarding } from './ForwardDialog'
import Icon from './Icon'
import Modal from './Modal'
import { RoomModal, RoomsSection, roomPath, sendRoomChange } from './Rooms'

/** Files picked and not sent yet, per principal+agent, kept while the page is open. */
const draftFiles = new Map<string, OutgoingFile[]>()
/** The message being answered and not sent yet, per principal+agent, kept while the page is open. */
const draftReplies = new Map<string, Quoted>()
/** Per-principal+agent state survives tab/page navigation, but never a page reload or account switch. */
const threads = new Map<string, ChatState>()
/** Bumped by clearChatMemory so an unmounting thread's dispose() never writes stale state back. */
let chatMemoryGeneration = 0
/** Discard all in-memory chat drafts, reply targets, and thread state on sign-out or account switch. */
export function clearChatMemory(): void {
  chatMemoryGeneration++
  for (const list of draftFiles.values()) {
    for (const f of list) if (f.previewUrl) URL.revokeObjectURL(f.previewUrl)
  }
  draftFiles.clear()
  draftReplies.clear()
  threads.clear()
}

function threadKey(principalId: string, agentName: string): string {
  return `${principalId}:${agentName}`
}

function storage(): Storage | null {
  try { return window.localStorage } catch { return null }
}

// One stream identity per tab, including reconnects when storage is blocked.
let instanceId: string | undefined
function tabInstanceId(): string {
  if (instanceId) return instanceId
  let session: Storage | null = null
  try {
    // New tabs can inherit the opener's sessionStorage. Only a reload should resume its stream ID.
    const navigation = performance.getEntriesByType('navigation')[0] as PerformanceNavigationTiming | undefined
    if (navigation?.type !== 'reload') window.sessionStorage.removeItem(CLIENT_INSTANCE_KEY)
    session = window.sessionStorage
  } catch { /* use the in-memory id */ }
  instanceId = loadClientInstanceId(session)
  return instanceId
}

/** Unsent words per principal+agent, kept in this browser so a reload or a closed tab loses nothing. */
function readDraft(principalId: string, agentName: string): string {
  return readScopedDraft(storage(), principalId, agentName)
}

function writeDraft(principalId: string, agentName: string, text: string): void {
  writeScopedDraft(storage(), principalId, agentName, text)
}

/** Whether the unsent words were dictated (#831), kept beside them so a reload keeps both. */
function readDictated(principalId: string, agentName: string): boolean {
  return readScopedDictated(storage(), principalId, agentName)
}

function writeDictated(principalId: string, agentName: string, dictated: boolean): void {
  writeScopedDictated(storage(), principalId, agentName, dictated)
}

/** A finger, not a keyboard: Enter is a new line there, and Send is the button. */
function isTouch(): boolean {
  try { return window.matchMedia('(pointer: coarse)').matches } catch { return false }
}

/** The browser's side of a connection: same-origin fetch with the session cookie, and a WebSocket. */
function browserDeps(): ChatDeps {
  return {
    fetch: apiFetch,
    openStream(url, handlers) {
      const socket = new WebSocket(url)
      socket.onmessage = event => handlers.message(event.data)
      socket.onclose = event => handlers.close(event.code, event.reason)
      return {
        send: data => socket.send(data),
        close: () => {
          socket.onmessage = null
          socket.onclose = null
          socket.close(1000)
        },
      }
    },
    schedule(fn, ms) {
      const timer = window.setTimeout(fn, ms)
      return () => window.clearTimeout(timer)
    },
    random: Math.random,
    now: Date.now,
    wsBase: wsBaseFor(window.location),
    clientInstanceId: tabInstanceId(),
  }
}

/** Whether this browser can record: a secure page with a microphone API and MediaRecorder. */
function canRecord(): boolean {
  return typeof MediaRecorder !== 'undefined' && typeof navigator !== 'undefined'
    && typeof navigator.mediaDevices?.getUserMedia === 'function'
}

type Dictation = 'idle' | 'starting' | 'recording' | 'transcribing'

/**
 * Whole-utterance dictation: record until Stop, then have it written down. The words go to
 * `onText`, a problem to `onProblem`; nothing is ever sent from here. The microphone is let go on
 * Stop, on Cancel and when the thread closes.
 */
function useDictation(onText: (text: string) => void, onProblem: (problem: string) => void) {
  const [phase, setPhase] = useState<Dictation>('idle')
  const session = useRef<{ recorder: MediaRecorder | null; stream: MediaStream | null; canceled: boolean } | null>(null)
  const callbacks = useRef({ onText, onProblem })
  useEffect(() => { callbacks.current = { onText, onProblem } }, [onText, onProblem])

  const release = useCallback((canceled: boolean) => {
    const current = session.current
    if (!current) return
    current.canceled ||= canceled
    // The recorder first, so it hands over what it holds; then the microphone.
    if (current.recorder && current.recorder.state !== 'inactive') current.recorder.stop()
    for (const track of current.stream?.getTracks() ?? []) track.stop()
  }, [])

  // Closing the thread mid-recording drops the recording and the microphone with it.
  useEffect(() => () => { release(true); session.current = null }, [release])

  const start = useCallback(async () => {
    if (session.current) return
    const current: { recorder: MediaRecorder | null; stream: MediaStream | null; canceled: boolean } = { recorder: null, stream: null, canceled: false }
    session.current = current
    setPhase('starting')
    try {
      current.stream = await navigator.mediaDevices.getUserMedia({ audio: true })
    } catch (error) {
      if (session.current === current) { session.current = null; setPhase('idle'); callbacks.current.onProblem(micProblem(error)) }
      return
    }
    if (current.canceled) { for (const track of current.stream.getTracks()) track.stop(); return }

    const chunks: Blob[] = []
    let made: MediaRecorder | null = null
    try {
      const recorder = new MediaRecorder(current.stream)
      made = recorder
      recorder.ondataavailable = event => { if (event.data.size > 0) chunks.push(event.data) }
      recorder.onstop = async () => {
        for (const track of current.stream?.getTracks() ?? []) track.stop()
        if (current.canceled) { if (session.current === current) { session.current = null; setPhase('idle') } return }
        setPhase('transcribing')
        const audio = new Blob(chunks, { type: recorder.mimeType || 'audio/webm' })
        const result = audio.size > 0 ? await transcribe(apiFetch, audio) : { ok: false as const, problem: 'Nothing was recorded.' }
        if (session.current !== current || current.canceled) return
        session.current = null
        setPhase('idle')
        if (result.ok) callbacks.current.onText(result.text)
        else callbacks.current.onProblem(result.problem)
      }
      recorder.start()
      current.recorder = recorder
    } catch {
      // A recorder that could not be made or started: nothing was recorded, so nothing goes up,
      // and the microphone is let go so the next press starts clean.
      if (made) { made.ondataavailable = null; made.onstop = null }
      for (const track of current.stream.getTracks()) track.stop()
      if (session.current === current) session.current = null
      setPhase('idle')
      callbacks.current.onProblem('Recording could not start. Try again.')
      return
    }
    setPhase('recording')
  }, [])

  const stop = useCallback(() => release(false), [release])
  const cancel = useCallback(() => {
    release(true)
    session.current = null
    setPhase('idle')
  }, [release])

  return { phase, start, stop, cancel }
}

type AgentList =
  | { status: 'loading' }
  | { status: 'error'; message: string }
  | { status: 'ok'; available: boolean; agents: ChatAgent[] }

/**
 * Chat: pick an agent and talk to it. One thread per agent ("main"), the same one the phone app
 * opens, so a conversation continues across both. Above the agents are the rooms the person is in
 * (#877), which go by their `roomRef` wherever a thread goes by its agent's name.
 *
 * The list says how each agent is doing and which threads have moved on. On a phone the list and
 * the thread take turns on the screen.
 */
export default function ChatView({
  initialAgent, link, fleetAgents, onOpenAgent, autoWelcomeAgent, onAutoWelcomeSent,
  principalId = 'owner', isMember = false, embedded = false,
}: {
  embedded?: boolean
  initialAgent: string
  /** The page's address: a new object each time one is followed, so the same link works twice. */
  link?: ViewHash
  /** The fleet as the Agents page shows it, by name: for how each agent is doing. */
  fleetAgents: Record<string, AgentState>
  /** Opens an agent on the Agents page. */
  onOpenAgent: (agentName: string) => void
  /** When set for the opened agent and its transcript is empty, sends one introductory greeting. */
  autoWelcomeAgent?: string | null
  onAutoWelcomeSent?: () => void
  /** Active signed-in user id for scoping drafts and thread caches. */
  principalId?: string
  /** True for non-owner member sessions (chat-only shell). */
  isMember?: boolean
}) {
  const [list, setList] = useState<AgentList>({ status: 'loading' })
  const [choice, setChoice] = useState<string>('')
  const selected = embedded ? initialAgent : choice
  /** The room dialog: for a new room, or for the one being changed as it was when it was opened. */
  const [roomDialog, setRoomDialog] = useState<RoomThread | 'new' | null>(null)
  const activity = useChatActivity(principalId)
  // The "3m" beside a thread moves with the clock, not with anything this page receives.
  useTick(30_000)

  // One turn for each load: an answer for a thread already left must not choose it again.
  const loadTurn = useRef(0)
  const load = useCallback(async () => {
    const turn = ++loadTurn.current
    setList({ status: 'loading' })
    try {
      const response = await apiFetch('/api/chat/agents')
      let body: unknown = null
      try { body = await response.json() } catch { /* the status decides */ }
      if (turn !== loadTurn.current) return
      const answer = readChatAgents(response.status, body)
      if (answer.status === 'error') {
        setList({ status: 'error', message: `The agent list could not be read (HTTP ${answer.httpStatus}).` })
        return
      }
      const remembered = readScopedLastAgent(storage(), principalId)
      const threads = chatActivity(principalId)
      // Only the chat service knows the rooms: asked first where one may have to be shown.
      if (answer.available && (answer.agents.length === 0 || roomIdOf(remembered) !== null)) await threads.refresh()
      if (turn !== loadTurn.current) return
      setList({ status: 'ok', available: answer.available, agents: answer.agents })
      const names = [...answer.agents.map(a => a.agentName), ...roomsOf(threads.snapshot().threads).map(r => r.agent)]
      // A linked room is opened whether or not it is listed: it says itself when it is closed.
      setChoice(current => (roomIdOf(initialAgent) !== null ? initialAgent : pickAgent(names, initialAgent, current, remembered)))
    } catch {
      if (turn === loadTurn.current) setList({ status: 'error', message: 'The orchestrator did not answer.' })
    }
  }, [initialAgent, principalId])

  useEffect(() => { void load() }, [load])
  // A link followed while the page is open goes to its thread, and to its message once that is
  // connected (#978). Going to another thread, or to an address without a message, drops it.
  const [linked, setLinked] = useState<ViewHash | null>(null)
  useEffect(() => {
    if (link?.param) setChoice(link.param)
    setLinked(link?.eventId ? link : null)
  }, [link])
  const linkTaken = useCallback(() => setLinked(null), [])
  // Where each thread stands, for the marks in the list.
  useEffect(() => { void chatActivity(principalId).refresh() }, [principalId])
  const sortedAgents = useMemo(
    () => (list.status === 'ok' ? sortChatAgents(list.agents, activity.threads) : []),
    [list, activity.threads],
  )
  const rooms = useMemo(() => roomsOf(activity.threads), [activity.threads])
  // Out of a room: it goes from the list at once, and the list is read again.
  const leaveRoom = useCallback((ref: string) => {
    chatActivity(principalId).dropRoom(ref)
    void chatActivity(principalId).refresh()
  }, [principalId])

  function choose(agentName: string) {
    setChoice(agentName)
    setLinked(null)
    if (agentName) {
      writeScopedLastAgent(storage(), principalId, agentName)
    }
    window.history.replaceState(null, '', agentName ? `#chat/${encodeURIComponent(agentName)}` : '#chat')
  }

  if (list.status === 'loading') return <div className="chat-view-message">Loading…</div>
  if (list.status === 'error') {
    return (
      <div className="chat-view-message">
        <p role="alert">{list.message}</p>
        <button className="btn" onClick={() => void load()}>Try again</button>
      </div>
    )
  }
  if (!list.available) {
    return (
      <div className="chat-view-message">
        Chat isn’t set up on this deployment. It needs the chat service (Fleet.Comms) with conversations turned on.
      </div>
    )
  }
  if (embedded && !list.agents.some(a => a.agentName === initialAgent)) {
    return <div className="chat-view-message">Chat unavailable for this agent.</div>
  }

  const dialog = !isMember && roomDialog !== null && (
    <RoomModal thread={roomDialog === 'new' ? null : roomDialog} agents={list.agents} principalId={principalId}
      onClose={() => setRoomDialog(null)}
      onSaved={saved => { chatActivity(principalId).putRoom(saved); setRoomDialog(null); choose(saved.agent) }}
      onRoomClosed={ref => { setRoomDialog(null); choose(''); leaveRoom(ref) }} />
  )
  const roomId = roomIdOf(selected)
  if (list.agents.length === 0 && rooms.length === 0 && roomId === null) {
    return (
      <div className="chat-view-message">
        <p>
          {isMember
            ? 'No agents are assigned to your account yet. Ask the fleet owner to assign an agent.'
            : 'No agent has chat turned on. Turn it on in an agent\u2019s settings (Config \u2192 General \u2192 Chat).'}
        </p>
        {/* A room can be for people only. */}
        {!isMember && <button type="button" className="btn" onClick={() => setRoomDialog('new')}>New room</button>}
        {dialog}
      </div>
    )
  }

  const room = rooms.find(r => r.agent === selected)
  // A room stands where an agent does: it is what the thread is with.
  const agent = room
    ? { agentName: room.agent, displayName: room.room.title, replySupported: true }
    : list.agents.find(a => a.agentName === selected) ?? null
  const now = Date.now()
  const withRooms = rooms.length > 0 || !isMember

  return (
    <div className={`chat-view${agent || roomId ? ' chat-view--thread' : ''}`}>
      {!embedded && <nav className="chat-agents" aria-label="Agents to chat with">
        <RoomsSection rooms={rooms} selected={selected} seen={activity.seen} now={now} onChoose={choose}
          onCreate={isMember ? undefined : () => setRoomDialog('new')} />
        <div className="chat-agents-title">{withRooms ? 'Agents' : 'Chat'}</div>
        {sortedAgents.map(a => {
          const standing = agentStanding(fleetAgents[a.agentName])
          const thread = activity.threads[a.agentName]
          const unread = a.agentName !== selected && isUnread(thread, activity.seen[a.agentName])
          // A line of the thread where there is one; otherwise how the agent is doing. The dot
          // says how it is doing either way, and the words for that are one hover away.
          const caption = threadPreview(thread) ?? standing?.text ?? (a.displayName !== a.agentName ? a.agentName : '')
          return (
            <button key={a.agentName}
              className={`chat-agent${a.agentName === selected ? ' active' : ''}${unread ? ' chat-agent--unread' : ''}`}
              onClick={() => choose(a.agentName)} aria-current={a.agentName === selected ? 'true' : undefined}
              title={standing?.text}>
              <span className="avatar-standing">
                <Avatar kind="agent" id={a.agentName} name={a.displayName} src={avatarSrc({ kind: 'agent', id: a.agentName }, a.avatarVersion)} />
                <span className={`dot dot-${standing?.dot ?? 'grey'}`} aria-hidden="true" />
              </span>
              {standing && <span className="chat-sr-only">{standing.text}. </span>}
              <span className="chat-agent-text">
                <span className="chat-agent-name">{a.displayName}</span>
                {caption && <span className="chat-agent-caption">{caption}</span>}
              </span>
              <span className="chat-agent-side">
                {thread?.lastActivityAt != null && <span className="chat-agent-ago">{agoLabel(thread.lastActivityAt, now)}</span>}
                {unread && <span className="chat-agent-new" title="New activity"><span className="chat-sr-only">New activity</span></span>}
              </span>
            </button>
          )
        })}
      </nav>}
      {agent
        ? <ChatThread key={`${principalId}:${agent.agentName}`} principalId={principalId} isMember={isMember}
            agent={agent} room={room} agents={sortedAgents} rooms={rooms} fleetAgent={fleetAgents[agent.agentName]} link={link}
            autoWelcome={autoWelcomeAgent === agent.agentName}
            onAutoWelcomeSent={onAutoWelcomeSent}
            linkedMessage={linked?.param === agent.agentName ? linked.eventId : undefined} onLinkTaken={linkTaken}
            onBack={embedded ? undefined : () => choose('')} onOpenAgent={onOpenAgent}
            onEditRoom={() => { if (room) setRoomDialog(room) }} onRoomGone={leaveRoom} />
        : roomId === null
          ? <div className="chat-thread chat-thread--none chat-view-message">Pick an agent to chat with.</div>
          : (
            <div className="chat-thread chat-view-message">
              {activity.listed
                ? <p role="alert">You are no longer in this room, or it was closed.</p>
                : <p>Loading…</p>}
              <button type="button" className="btn" onClick={() => choose('')}>All chats</button>
            </div>
          )}
      {dialog}
    </div>
  )
}

function ChatThread({
  principalId, isMember, agent, room, agents, rooms, fleetAgent, link, autoWelcome, onAutoWelcomeSent, linkedMessage, onLinkTaken, onBack, onOpenAgent, onEditRoom, onRoomGone,
}: {
  principalId: string
  isMember: boolean
  /** What the thread is with; in a room, the room. */
  agent: ChatAgent
  room?: RoomThread
  /** Where a message can be forwarded to (#996). */
  agents: readonly ChatAgent[]
  rooms: readonly RoomThread[]
  fleetAgent: AgentState | undefined
  /** The page's address, a new object each time it changes. */
  link?: ViewHash
  autoWelcome: boolean
  onAutoWelcomeSent?: () => void
  /** The event id of the message a followed link names, until the thread goes to it. */
  linkedMessage?: string
  onLinkTaken: () => void
  onBack?: () => void
  onOpenAgent: (agentName: string) => void
  onEditRoom: () => void
  /** The person is no longer in this room, or it was closed. */
  onRoomGone: (ref: string) => void
}) {
  const scopeKey = threadKey(principalId, agent.agentName)
  const connection = useRef<ChatConnection | null>(null)
  const [state, setState] = useState<ChatState | null>(null)
  const [draft, setDraftState] = useState(() => readDraft(principalId, agent.agentName))
  const [files, setFilesState] = useState<OutgoingFile[]>(() => draftFiles.get(scopeKey) ?? [])
  const [replyTo, setReplyToState] = useState<Quoted | null>(() => draftReplies.get(scopeKey) ?? null)
  const [preparing, setPreparing] = useState(0)
  const [composerError, setComposerError] = useState('')
  const [dragging, setDragging] = useState(false)
  /** The reader scrolled up, and whether something arrived below since. */
  const [away, setAway] = useState(false)
  const [fresh, setFresh] = useState(false)
  const scroller = useRef<HTMLDivElement>(null)
  const pinned = useRef(true)
  const shown = useRef(0)
  const input = useRef<HTMLTextAreaElement>(null)
  const picker = useRef<HTMLInputElement>(null)
  const previews = useRef(new Set<string>())
  const autoWelcomeConsumed = useRef(false)
  // The draft holds dictated words (#831): set when a transcript goes in, cleared when the draft
  // is sent or emptied. Sent as `transcribed` so the agent knows the words may be mis-heard.
  const [draftDictated, setDraftDictatedState] = useState(
    () => readDraft(principalId, agent.agentName).trim() !== '' && readDictated(principalId, agent.agentName),
  )
  const setDraftDictated = useCallback((value: boolean) => {
    setDraftDictatedState(value)
    writeDictated(principalId, agent.agentName, value)
  }, [principalId, agent.agentName])
  const latestDraft = useRef(draft)
  useEffect(() => { latestDraft.current = draft }, [draft])
  const dictated = useCallback((text: string) => {
    const next = withDictation(latestDraft.current, text)
    latestDraft.current = next
    setDraftState(next)
    writeDraft(principalId, agent.agentName, next)
    setDraftDictated(true)
    setComposerError('')
    input.current?.focus()
  }, [principalId, agent.agentName, setDraftDictated])
  const dictation = useDictation(dictated, setComposerError)
  const [recordable] = useState(canRecord)

  // Where the room stood when it was opened: the connection keeps its own place from there.
  const [roomTarget] = useState(() => room && { conversationId: room.conversationId, nextSeq: room.nextSeq })
  useEffect(() => {
    const gen = chatMemoryGeneration
    const chat = new ChatConnection(roomTarget ?? agent.agentName, browserDeps(), next => {
      if (gen !== chatMemoryGeneration) return
      threads.set(scopeKey, next)
      setState(next)
    }, threads.get(scopeKey))
    connection.current = chat
    setState(chat.current)
    chat.start()
    const online = () => chat.nudge()
    window.addEventListener('online', online)
    return () => {
      window.removeEventListener('online', online)
      chat.dispose()
      if (connection.current === chat) connection.current = null
      // What was said in a room the person is out of is not kept.
      if (roomTarget && chat.current.stopReason === 'forbidden') threads.delete(scopeKey)
    }
  }, [agent.agentName, roomTarget, scopeKey])
  const roomGone = room !== undefined && state?.stopReason === 'forbidden'
  useEffect(() => { if (roomGone) onRoomGone(agent.agentName) }, [roomGone, agent.agentName, onRoomGone])

  // First-run handoff: once a freshly created agent's empty thread goes live, kick off one greeting.
  useEffect(() => {
    if (!autoWelcome || autoWelcomeConsumed.current) return
    if (!state || state.phase !== 'live' || state.conversationId === null) return
    if (linesOf(state.transcript).length > 0 || state.pending.length > 0 || state.transcript.hasOlder) {
      autoWelcomeConsumed.current = true
      onAutoWelcomeSent?.()
      return
    }
    const chat = connection.current
    if (!chat) return
    autoWelcomeConsumed.current = true
    chat.send(WELCOME_GREETING_PROMPT, [], null)
    onAutoWelcomeSent?.()
  }, [autoWelcome, state, onAutoWelcomeSent])

  const setDraft = (value: string) => {
    setDraftState(value)
    writeDraft(principalId, agent.agentName, value)
    if (value.trim() === '') setDraftDictated(false)
    setComposerError('')
  }

  const setFiles = (next: OutgoingFile[]) => {
    setFilesState(next)
    if (next.length === 0) draftFiles.delete(scopeKey)
    else draftFiles.set(scopeKey, next)
  }

  const setReplyTo = useCallback((next: Quoted | null) => {
    setReplyToState(next)
    if (next) draftReplies.set(scopeKey, next)
    else draftReplies.delete(scopeKey)
  }, [scopeKey])
  // Start a reply: remember what it answers and put the cursor where the answer is typed.
  const startReply = useCallback((quoted: Quoted) => {
    setReplyTo(quoted)
    input.current?.focus()
  }, [setReplyTo])

  // ── deleting a message (#986) ──
  /** The message the person asked to delete, by its event id, while they are asked to confirm. */
  const [deleting, setDeleting] = useState<string | null>(null)
  const deleted = state?.deleted
  useEffect(() => {
    if (!replyTo || !deleted?.has(replyTo.key)) return
    setReplyTo(null)
    setComposerError('The message you were replying to was deleted.')
  }, [deleted, replyTo, setReplyTo])

  const react = useCallback((eventId: string, emoji: string, on: boolean) => void connection.current?.react(eventId, emoji, on), [])

  // Where this thread stands, for the list and the mark on the Chat tab. It counts as shown only
  // while the page is in front: an answer that lands in a hidden tab is still news.
  const conversationId = state?.conversationId ?? null

  // ── forwarding a message (#996) ──
  const [forwarding, setForwarding] = useState<Forwarding | null>(null)
  /** Where the last one went, said for a moment. */
  const [forwardedTo, setForwardedTo] = useState('')
  const forward = useCallback((message: Quoted) => {
    if (!conversationId) return
    setForwardedTo('')
    setForwarding({ conversationId, eventId: message.key, who: quotedName(message, agent.displayName, principalId), text: message.text })
  }, [conversationId, agent.displayName, principalId])
  useEffect(() => {
    if (!forwardedTo) return
    const timer = window.setTimeout(() => setForwardedTo(''), 6000)
    return () => window.clearTimeout(timer)
  }, [forwardedTo])
  // Deleted while the person is asked where to: nothing of it stays on the page.
  useEffect(() => {
    if (forwarding && deleted?.has(forwarding.eventId)) setForwarding(null)
  }, [deleted, forwarding])

  const lastSeq = state?.transcript.lastSeq ?? 0
  useEffect(() => {
    if (!conversationId || lastSeq === 0) return
    const transcript = connection.current?.current.transcript
    let at: number | null = null
    // The thread's newest message, for its line in the list: what someone said, not a notice.
    let said: { fromUser: boolean; text: string; seq: number } | undefined
    for (const line of transcript ? linesOf(transcript) : []) {
      if (line.at !== null && line.at > (at ?? 0)) at = line.at
      if (line.type !== 'system' && line.seq > (said?.seq ?? 0)) said = { fromUser: line.type === 'you', text: line.text, seq: line.seq }
    }
    // With none left here the list must not go on saying what a deleted message said (#986).
    chatActivity(principalId).noteThread(agent.agentName, conversationId, lastSeq, at, said
      ? { fromUser: said.fromUser, text: said.text } : connection.current?.current.deleted.size ? null : undefined)
    if (document.visibilityState === 'visible') chatActivity(principalId).markSeen(agent.agentName, lastSeq)
  }, [principalId, agent.agentName, conversationId, lastSeq])
  useEffect(() => {
    const onVisible = () => {
      const seq = connection.current?.current.transcript.lastSeq ?? 0
      if (document.visibilityState === 'visible' && seq > 0) chatActivity(principalId).markSeen(agent.agentName, seq)
    }
    document.addEventListener('visibilitychange', onVisible)
    return () => document.removeEventListener('visibilitychange', onVisible)
  }, [principalId, agent.agentName])

  // Follow new messages while the reader is at the bottom; leave them alone when they scrolled up,
  // and say that something arrived.
  //
  // Older messages put in front (#832) are not news, and must not move what the reader is looking
  // at: the distance from the bottom is kept, so the same message stays under their eyes.
  //
  // A stretch jumped to from search (#833) is shown instead of the live end: nothing follows the
  // bottom there, and what arrives live is not news on that screen.
  const jumped = state?.jump != null
  const visible = state?.jump?.transcript ?? state?.transcript
  const rows = (visible ? linesOf(visible).length : 0) + (jumped ? 0 : state?.pending.length ?? 0)
  const firstSeq = visible?.firstSeq ?? 0
  const shownFirst = useRef(firstSeq)
  const fromBottom = useRef(0)
  useLayoutEffect(() => {
    const el = scroller.current
    const prepended = firstSeq > 0 && shownFirst.current > 0 && firstSeq < shownFirst.current
    shownFirst.current = firstSeq
    if (el && pinned.current && !jumped) el.scrollTop = el.scrollHeight
    else if (el && prepended) el.scrollTop = el.scrollHeight - fromBottom.current
    else if (rows > shown.current && !jumped) setFresh(true)
    shown.current = rows
    if (el) fromBottom.current = el.scrollHeight - el.scrollTop
  }, [state?.transcript, state?.pending, state?.reactions, rows, firstSeq, jumped])

  // The turn cards the reader opened or closed, by card id.
  const [cards, setCards] = useState<ReadonlyMap<string, boolean>>(() => new Map())
  /** The agent of a thread of its own, as the writer of what it says there. */
  const self = useMemo<Actor>(() => ({ kind: 'agent', id: agent.agentName, name: agent.displayName }), [agent.agentName, agent.displayName])
  const avatarOf = (who: Actor) => (room
    ? roomAvatarSrc(room.conversationId, who, room.room.avatars?.[avatarKey(who)])
    : avatarSrc(who, agent.avatarVersion))
  const toggleCard = useCallback((id: string, open: boolean) => setCards(held => new Map(held).set(id, open)), [])
  // One that opens moves the bottom away without a scroll: what is read in it must stay in view.
  const measuredCards = useRef(cards)
  useLayoutEffect(() => {
    const el = scroller.current
    if (!el || measuredCards.current === cards) return
    measuredCards.current = cards
    const atBottom = el.scrollHeight - el.scrollTop - el.clientHeight < 40
    pinned.current = atBottom && !jumped
    fromBottom.current = el.scrollHeight - el.scrollTop
    setAway(!atBottom)
  }, [cards, jumped])

  // ── search (#833) ──
  const [searchOpen, setSearchOpen] = useState(false)
  const [query, setQuery] = useState('')
  const [search, setSearch] = useState<SearchState | null>(null)
  const searchInput = useRef<HTMLInputElement>(null)
  useEffect(() => { if (searchOpen) searchInput.current?.focus() }, [searchOpen])
  // Two turns, so a late answer never overwrites what came after it. A new search or closing the
  // bar starts a new search turn: a page of matches for an earlier one is dropped. Every move to a
  // match, Jump to latest and closing the bar start a new view turn: a late jump never moves the view.
  const searchTurn = useRef(0)
  const viewTurn = useRef(0)
  // The message to bring into view once it is on the page: set when a jump is done or a quote is
  // pressed, used when the row it names has been rendered, and then cleared.
  const focusTarget = useRef<{ key: string; behavior: ScrollBehavior } | null>(null)
  const [focusTick, setFocusTick] = useState(0)
  /** Bring a message into view, opening the card it is in. */
  const reveal = useCallback((key: string, behavior: ScrollBehavior) => {
    const current = connection.current?.current
    if (!current) return
    const card = cardHolding(current.jump?.transcript ?? current.transcript, key)
    if (card) toggleCard(cardId(card, !current.jump && openTurns(current.transcript).includes(card)), true)
    focusTarget.current = { key, behavior }
    setFocusTick(t => t + 1)
  }, [toggleCard])
  const goTo = useCallback((key: string) => {
    const current = connection.current?.current
    // A message no longer held is nowhere to go to.
    if (current && linesOf(current.jump?.transcript ?? current.transcript).some(line => line.key === key)) reveal(key, 'smooth')
  }, [reveal])
  useEffect(() => { if (deleted) setSearch(held => held && withoutDeletedMatches(held, deleted)) }, [deleted])
  // The address changed, as by Back: a window on its way for the one before must not open now.
  useEffect(() => {
    viewTurn.current++
    connection.current?.cancelJump()
  }, [link])
  const isLive = state?.phase === 'live'
  useEffect(() => {
    const chat = connection.current
    if (!linkedMessage || !isLive || !chat) return
    onLinkTaken()
    const turn = ++viewTurn.current
    void chat.openMessage(linkedMessage).then(shown => {
      if (!shown || turn !== viewTurn.current) return
      pinned.current = false
      reveal(linkedMessage, chat.current.jump ? 'auto' : 'smooth')
    })
  }, [linkedMessage, isLive, onLinkTaken, reveal])
  const linkTo = useCallback((key: string) => messageUrl(window.location.origin, agent.agentName, key), [agent.agentName])
  useLayoutEffect(() => {
    const focus = focusTarget.current
    const target = focus ? document.getElementById(entryElementId(focus.key)) : null
    if (!focus || !target) return
    focusTarget.current = null
    target.scrollIntoView({ block: 'center', behavior: focus.behavior })
    target.classList.remove('chat-row--flash')
    // Reading a layout property between the two makes the browser start the animation again.
    void target.offsetWidth
    target.classList.add('chat-row--flash')
  }, [focusTick, visible])

  // The same when the window is resized or a phone turned: narrower text is taller.
  const ready = state !== null
  useEffect(() => {
    const el = scroller.current
    if (!el || typeof ResizeObserver === 'undefined') return
    const observer = new ResizeObserver(() => { if (pinned.current) el.scrollTop = el.scrollHeight })
    observer.observe(el)
    return () => observer.disconnect()
  }, [ready])

  // ── naming an agent of the room (#877) ──
  /** Where the caret is in the draft; -1 while the box is not being typed in. */
  const [caret, setCaret] = useState(-1)
  const [mentionIndex, setMentionIndex] = useState(0)
  /** The `@` whose list was closed with Escape. */
  const [mentionClosed, setMentionClosed] = useState(-1)
  const nextCaret = useRef(-1)
  useLayoutEffect(() => {
    if (nextCaret.current < 0) return
    input.current?.setSelectionRange(nextCaret.current, nextCaret.current)
    nextCaret.current = -1
  }, [draft])
  const [muting, setMuting] = useState(false)

  const liveTranscript = state?.transcript
  const jumpedTo = state?.jump?.transcript
  const turns = useMemo(
    () => (jumpedTo ? openTurns(jumpedTo) : liveTranscript ? runningTurns(liveTranscript) : []),
    [jumpedTo, liveTranscript],
  )

  // The text box grows with what is typed, up to the cap CSS sets.
  useLayoutEffect(() => {
    const el = input.current
    if (!el) return
    el.style.height = 'auto'
    // scrollHeight leaves out the border, which border-box sizing counts.
    el.style.height = `${el.scrollHeight + el.offsetHeight - el.clientHeight}px`
  }, [draft, ready])

  // A picture's preview is held by the browser until it is let go: let go of each one that is no
  // longer in the composer or in a message on its way.
  useEffect(() => {
    const live = new Set<string>()
    for (const f of files) if (f.previewUrl) live.add(f.previewUrl)
    for (const p of state?.pending ?? []) for (const f of p.files) if (f.previewUrl) live.add(f.previewUrl)
    for (const url of previews.current) if (!live.has(url)) URL.revokeObjectURL(url)
    previews.current = live
  }, [files, state?.pending])

  if (!state) return <div className="chat-thread chat-view-message">Connecting…</div>

  const chat = connection.current
  const shownTranscript = state.jump?.transcript ?? state.transcript
  // In a room each running turn has a Stop of its own.
  const running = !room && isTurnRunning(state.transcript)
  const mention = room ? mentionAt(draft, caret) : null
  const mentions = room && mention && mention.at !== mentionClosed ? mentionMatches(mention.typed, room.room.agents) : []
  const mentionPick = Math.min(mentionIndex, mentions.length - 1)
  const canSend = state.conversationId !== null && state.phase !== 'stopped'
  const note = sizeNote(utf8Bytes(draft), state.limits.inboundTextBytes)
  const tooLong = note?.tooLong === true
  // Not empty while older messages are above: the newest page can hold nothing worth a row.
  const empty = linesOf(state.transcript).length === 0 && state.pending.length === 0 && !state.transcript.hasOlder
  const standing = agentStanding(fleetAgent)
  const nothingToSend = draft.trim() === '' && files.length === 0
  const canAttach = canSend && !state.filesOff && files.length + preparing < MAX_ATTACHMENTS
  const canDictate = state.speech.stt && recordable
  const dictating = dictation.phase !== 'idle'

  const starters = empty && isLive && canSend && !standing?.down && !draft && !dictating
    ? chatStarters(room?.room.agents) : []

  function toLatest() {
    viewTurn.current++
    chat?.leaveJump()
    const el = scroller.current
    if (el) el.scrollTop = el.scrollHeight
    pinned.current = true
    setAway(false)
    setFresh(false)
  }

  /** Bring a match into view: where it is when the page holds it, else read the stretch around it. */
  async function showMatch(match: SearchMatch, turn: number) {
    if (!chat || turn !== viewTurn.current) return
    const shown = await chat.jumpTo(match.seq)
    if (turn !== viewTurn.current || shown === 'superseded') return
    if (shown !== 'shown') { setSearch(s => s && { ...s, status: 'failed' }); return }
    pinned.current = false
    reveal(match.eventId, 'auto')
  }

  async function runSearch(q: string) {
    const turn = ++searchTurn.current
    const view = ++viewTurn.current
    // A window on its way for the previous search's match must not open now.
    chat?.cancelJump()
    const trimmed = q.trim()
    if (!chat || trimmed === '') { setSearch(null); return }
    setSearch({ q: trimmed, matches: [], hasMore: false, index: -1, status: 'loading' })
    const page = await chat.search(trimmed)
    if (turn !== searchTurn.current) return
    if (!page) { setSearch({ q: trimmed, matches: [], hasMore: false, index: -1, status: 'failed' }); return }
    setSearch({ q: trimmed, matches: page.matches, hasMore: page.hasMore, index: page.matches.length > 0 ? 0 : -1, status: 'idle' })
    if (page.matches.length > 0) void showMatch(page.matches[0], view)
  }

  /** The next match up (older) or down (newer); the next page of matches is read when needed. */
  async function stepMatch(older: boolean) {
    if (!chat || !search || search.status === 'loading') return
    const index = search.index + (older ? 1 : -1)
    if (index < 0) return
    const turn = searchTurn.current
    const view = ++viewTurn.current
    let { matches, hasMore } = search
    if (index >= matches.length) {
      if (!hasMore || matches.length === 0) return
      setSearch({ ...search, status: 'loading' })
      const page = await chat.search(search.q, matches[matches.length - 1].seq)
      if (turn !== searchTurn.current) return
      // One of the matches held may have been deleted while the page was read.
      const { deleted } = chat.current
      if (!page) { setSearch(withoutDeletedMatches({ ...search, status: 'failed' }, deleted)); return }
      matches = [...matches, ...page.matches]
      hasMore = page.hasMore
      if (index >= matches.length) { setSearch(withoutDeletedMatches({ ...search, matches, hasMore, status: 'idle' }, deleted)); return }
    }
    // Kept even when Jump to latest came first: the page is this search's, and only the view stays put.
    const next = withoutDeletedMatches({ q: search.q, matches, hasMore, index, status: 'idle' }, chat.current.deleted)
    setSearch(next)
    if (next.index >= 0) void showMatch(next.matches[next.index], view)
  }

  function openSearch() {
    setSearchOpen(true)
    searchInput.current?.focus()
    searchInput.current?.select()
  }

  function closeSearch() {
    searchTurn.current++
    viewTurn.current++
    chat?.cancelJump()
    setSearchOpen(false)
    setSearch(null)
    setQuery('')
  }

  function submit(event?: FormEvent | KeyboardEvent<HTMLTextAreaElement>) {
    event?.preventDefault()
    if (replyTo && agent.replySupported !== true) {
      setComposerError('Reply is unavailable for this agent. Clear the reply to send a new message.')
      return
    }
    if (!chat || tooLong || nothingToSend || preparing > 0) return
    const problem = chat.send(draft, files, replyTo, draftDictated)
    if (problem) { setComposerError(problem); return }
    setDraft('')
    setFiles([])
    setReplyTo(null)
    toLatest()
  }

  function stopOf(turn: TurnCard): StopState {
    if (!state || !room || !mayStop(state.transcript, turn, principalId, !isMember)) return null
    return state.stoppingTurns.includes(turn.submissionId) ? 'sent' : 'offer'
  }

  async function toggleMute(thread: RoomThread) {
    setMuting(true)
    const muted = !thread.room.muted
    const problem = await sendRoomChange('PUT', `${roomPath(thread.conversationId)}/mute`, { protocol: PROTOCOL, muted })
    setMuting(false)
    if (problem) { setComposerError(problem); return }
    const now = chatActivity(principalId).snapshot().threads[thread.agent]
    if (now?.room) chatActivity(principalId).putRoom({ ...now, room: { ...now.room, muted } })
  }

  /** Put the agent's name in place of the one being typed. */
  function pickMention(name: string) {
    if (!mention) return
    const before = `${draft.slice(0, mention.at)}@${name} `
    nextCaret.current = before.length
    setDraft(before + draft.slice(caret).replace(/^[A-Za-z0-9_-]+/, '').replace(/^ /, ''))
    setCaret(before.length)
    setMentionIndex(0)
    input.current?.focus()
  }

  function onKeyDown(event: KeyboardEvent<HTMLTextAreaElement>) {
    // keyCode 229: Safari reports the Enter that ends an IME composition with isComposing false.
    const isComposing = event.nativeEvent.isComposing || event.keyCode === 229
    if (mentions.length > 0 && mention && !isComposing && !event.shiftKey) {
      const step = event.key === 'ArrowDown' ? 1 : event.key === 'ArrowUp' ? -1 : 0
      if (step !== 0) { event.preventDefault(); setMentionIndex((mentionPick + step + mentions.length) % mentions.length); return }
      if (event.key === 'Enter' || event.key === 'Tab') { event.preventDefault(); pickMention(mentions[mentionPick]); return }
      if (event.key === 'Escape') { event.preventDefault(); setMentionClosed(mention.at); return }
    }
    if (event.key === 'Escape' && replyTo) { event.preventDefault(); setReplyTo(null); return }
    if (!isTouch() && shouldSendOnKey({ key: event.key, shiftKey: event.shiftKey, isComposing })) submit(event)
  }

  /** Take picked, pasted or dropped files into the message being written. */
  async function addFiles(picked: File[]) {
    if (picked.length === 0) return
    if (state?.filesOff) { setComposerError('This deployment has files in chat switched off.'); return }
    const room = MAX_ATTACHMENTS - files.length - preparing
    if (room <= 0) { setComposerError(`A message carries at most ${MAX_ATTACHMENTS} files.`); return }
    const taken = picked.slice(0, room)
    let problem = picked.length > room ? `A message carries at most ${MAX_ATTACHMENTS} files; the rest were left out.` : ''
    setPreparing(n => n + taken.length)
    const added: OutgoingFile[] = []
    for (const file of taken) {
      const prepared = await prepareFile(file, browserJpegEncoder)
      if (prepared.ok) {
        added.push({
          id: newIdentifier(), fileName: prepared.fileName, kind: prepared.kind, contentType: prepared.contentType, bytes: prepared.bytes,
          // Only a picture is shown before it is sent; a file is named.
          previewUrl: prepared.kind === 'image'
            ? URL.createObjectURL(new Blob([prepared.bytes as BlobPart], { type: prepared.contentType }))
            : null,
          attachmentId: null,
        })
      } else {
        problem = prepared.problem
      }
      setPreparing(n => n - 1)
    }
    setFiles([...(draftFiles.get(scopeKey) ?? []), ...added])
    setComposerError(problem)
  }

  function onPaste(event: ClipboardEvent<HTMLTextAreaElement>) {
    const pasted = Array.from(event.clipboardData.files)
    if (pasted.length === 0) return
    event.preventDefault()
    void addFiles(pasted)
  }

  function onDragOver(event: DragEvent) {
    if (!Array.from(event.dataTransfer.types).includes('Files')) return
    event.preventDefault()
    setDragging(true)
  }

  function onDrop(event: DragEvent) {
    if (!Array.from(event.dataTransfer.types).includes('Files')) return
    event.preventDefault()
    setDragging(false)
    void addFiles(Array.from(event.dataTransfer.files))
  }

  return (
    <section className={`chat-thread${dragging ? ' chat-thread--drop' : ''}`} aria-label={`Chat with ${agent.displayName}`}
      onKeyDown={event => {
        // The browser's own find cannot see messages that are not loaded: this search can.
        if ((event.metaKey || event.ctrlKey) && !event.altKey && event.key.toLowerCase() === 'f') { event.preventDefault(); openSearch() }
      }}
      onDragOver={onDragOver} onDrop={onDrop}
      onDragLeave={event => { if (event.currentTarget === event.target) setDragging(false) }}>
      <header className="chat-thread-header">
        {onBack && <button type="button" className="icon-btn chat-back" onClick={onBack} aria-label="All chats" title="All chats">
          <Icon name="chevronLeft" />
        </button>}
        {onBack && !room && <Avatar kind="agent" id={agent.agentName} name={agent.displayName} src={avatarOf(self)} size={36} />}
        {onBack && <div className="chat-thread-who">
          <span className="chat-thread-title">{agent.displayName}</span>
          {room && <span className="chat-thread-standing">{roomParticipants(room.room)}</span>}
          {standing && (
            <span className="chat-thread-standing">
              <span className={`dot dot-${standing.dot}`} aria-hidden="true" />{standing.text}
            </span>
          )}
        </div>}
        <ConnectionLine state={state} onReconnect={() => chat?.reconnectNow()} />
        {state.conversationId && (
          <button type="button" className="icon-btn" onClick={() => (searchOpen ? closeSearch() : openSearch())}
            aria-label="Search this chat" title="Search this chat (Ctrl+F)" aria-pressed={searchOpen}>
            <Icon name="search" />
          </button>
        )}
        {room && (
          <button type="button" className="icon-btn" disabled={muting} onClick={() => void toggleMute(room)} aria-pressed={room.room.muted}
            aria-label="Mute this room" title={room.room.muted ? 'Muted. Turn notifications on' : 'Mute notifications'}>
            <Icon name={room.room.muted ? 'muted' : 'alerts'} />
          </button>
        )}
        {room && !isMember && (
          <button type="button" className="icon-btn" onClick={onEditRoom} aria-label="Edit room" title="Edit room">
            <Icon name="edit" />
          </button>
        )}
        {onBack && !isMember && fleetAgent && (
          <button type="button" className="icon-btn" onClick={() => onOpenAgent(agent.agentName)}
            aria-label={`${agent.displayName} on the Agents page`} title="Open on the Agents page">
            <Icon name="agents" />
          </button>
        )}
      </header>

      {searchOpen && (
        <form className="chat-search" role="search"
          onSubmit={event => {
            event.preventDefault()
            // Enter on the same words goes on to the next match up, as in the browser's own find.
            if (search && search.q === query.trim() && search.matches.length > 0) void stepMatch(true)
            else void runSearch(query)
          }}>
          <input ref={searchInput} className="chat-search-input" type="search" value={query} maxLength={200}
            placeholder="Search this chat" aria-label="Search this chat"
            onChange={event => setQuery(event.target.value)}
            onKeyDown={event => { if (event.key === 'Escape') { event.preventDefault(); closeSearch() } }} />
          <span className="chat-search-count" role="status">{searchCount(search)}</span>
          <button type="button" className="icon-btn icon-btn-s" aria-label="Older match" title="Older match"
            disabled={!search || search.status === 'loading' || (search.index + 1 >= search.matches.length && !search.hasMore)}
            onClick={() => void stepMatch(true)}>
            <Icon name="chevronUp" size={16} />
          </button>
          <button type="button" className="icon-btn icon-btn-s" aria-label="Newer match" title="Newer match"
            disabled={!search || search.status === 'loading' || search.index <= 0}
            onClick={() => void stepMatch(false)}>
            <Icon name="chevronDown" size={16} />
          </button>
          <button type="button" className="icon-btn icon-btn-s" aria-label="Close search" title="Close search" onClick={closeSearch}>
            <Icon name="close" size={16} />
          </button>
        </form>
      )}

      <div className="chat-scroll-frame">
        <div className="chat-scroll" ref={scroller} role="log" aria-live="polite"
          onScroll={e => {
            const el = e.currentTarget
            const atBottom = el.scrollHeight - el.scrollTop - el.clientHeight < 40
            pinned.current = atBottom && !state.jump
            fromBottom.current = el.scrollHeight - el.scrollTop
            setAway(!atBottom)
            if (atBottom) setFresh(false)
            // Near the top with more above: read the next page up. A failed page waits for the button.
            if (el.scrollTop < 200 && shownTranscript.hasOlder && state.older === 'idle') void chat?.loadOlder()
            // Near the bottom of a stretch jumped to: the next page down, towards the live end.
            if (state.jump?.hasNewer && el.scrollHeight - el.scrollTop - el.clientHeight < 200 && state.newer === 'idle') void chat?.loadNewer()
          }}>
          {shownTranscript.hasOlder && (
            <div className="chat-older">
              <button type="button" className="chat-link-btn" disabled={state.older === 'loading'}
                onClick={() => void chat?.loadOlder()}>
                {state.older === 'loading' ? 'Loading older messages…'
                  : state.older === 'failed' ? 'Older messages could not be loaded. Try again'
                  : 'Load older messages'}
              </button>
            </div>
          )}
          {empty && state.connectedOnce && (
            <div className="chat-empty">
              <Icon name="chat" size={28} />
              <p>No messages yet.</p>
              <p className="chat-empty-hint">
                {room ? 'Everyone in the room sees what you write. Type @ to ask an agent.'
                  : standing?.down
                  ? `${agent.displayName} is offline. A message waits until it is started.`
                  : `This is the same thread the phone app opens with ${agent.displayName}.`}
              </p>
              {starters.length > 0 && (
                <div className="chat-starters" role="group" aria-label="Prompt starters">
                  {starters.map(prompt => (
                    <button key={prompt} type="button" onClick={() => {
                      setDraft(prompt)
                      input.current?.focus()
                    }}>{prompt}</button>
                  ))}
                </div>
              )}
            </div>
          )}
          <ChatTranscript entries={shownTranscript.entries} status={shownTranscript.status}
            turns={turns} live={!state.jump}
            cards={cards} onToggleCard={toggleCard} onGoTo={goTo}
            agent={room ? undefined : self} avatarOf={avatarOf}
            principalId={principalId} stopOf={room ? stopOf : undefined}
            onStop={turn => { if (turn.agent) void chat?.stopRoomTurn({ agent: turn.agent.id, submissionId: turn.submissionId }) }}
            pending={state.jump ? [] : pendingToShow(state.transcript, state.pending, principalId)}
            onRetry={id => chat?.retry(id)} onDiscard={id => chat?.discard(id)} onRemoveReply={id => chat?.removeReply(id)}
            onReply={canSend && agent.replySupported === true ? startReply : undefined} onForward={forward} linkTo={linkTo} agentLabel={agent.displayName}
            onDelete={canSend ? setDeleting : undefined} deleteAny={!isMember} deleted={state.deleted}
            reactions={state.reactions} onReact={canSend && state.canReact ? react : undefined}
            canListen={state.speech.tts} />
          {!state.jump && waitingAgents(state.transcript).map(({ id, name }) => (
            <div key={id} className="chat-system chat-system--info">{name} is busy with something else. A message waits for it.</div>
          ))}
          {state.jump?.hasNewer && (
            <div className="chat-older">
              <button type="button" className="chat-link-btn" disabled={state.newer === 'loading'}
                onClick={() => void chat?.loadNewer()}>
                {state.newer === 'loading' ? 'Loading newer messages…'
                  : state.newer === 'failed' ? 'Newer messages could not be loaded. Try again'
                  : 'Load newer messages'}
              </button>
            </div>
          )}
        </div>
        {state.jump ? (
          <button type="button" className="chat-latest" onClick={toLatest}>
            <Icon name="chevronDown" size={16} />Jump to latest
          </button>
        ) : away && (
          <button type="button" className={`chat-latest${fresh ? ' chat-latest--fresh' : ''}`} onClick={toLatest}>
            <Icon name="chevronDown" size={16} />{fresh ? 'New messages' : 'Latest'}
          </button>
        )}
        {dragging && <div className="chat-drop" aria-hidden="true">Drop files to attach them</div>}
      </div>

      {state.notice && (
        <div className="chat-notice" role="alert">
          {state.notice}
          <button type="button" className="chat-link-btn" onClick={() => chat?.dismissNotice()}>Dismiss</button>
        </div>
      )}

      <form className="chat-composer" onSubmit={submit}>
        {replyTo && (
          <div className="chat-replying">
            <Icon name="reply" size={16} />
            <span className="chat-replying-text">
              <span className="chat-replying-who">Replying to {replyTo.who === 'you' && quotedName(replyTo, '', principalId) === 'You' ? 'your message' : quotedName(replyTo, agent.displayName, principalId)}</span>
              <span className="chat-replying-quote">{replyTo.text}</span>
            </span>
            <button type="button" className="icon-btn icon-btn-s" onClick={() => setReplyTo(null)} aria-label="Cancel reply" title="Cancel reply">
              <Icon name="close" size={16} />
            </button>
          </div>
        )}
        {(files.length > 0 || preparing > 0) && (
          <div className="chat-draft-files">
            {files.map(f => (
              <span key={f.id} className={`chat-draft-file${f.previewUrl ? '' : ' chat-draft-file--named'}`}>
                {f.previewUrl
                  ? <img src={f.previewUrl} alt={f.fileName} />
                  : <><Icon name="file" size={18} /><span className="chat-draft-name" title={f.fileName}>{f.fileName}</span><span className="chat-draft-size">{sizeLabel(f.bytes.length)}</span></>}
                <button type="button" className="chat-draft-remove" aria-label={`Remove ${f.fileName}`} title="Remove"
                  onClick={() => setFiles(files.filter(x => x.id !== f.id))}>
                  <Icon name="close" size={12} />
                </button>
              </span>
            ))}
            {preparing > 0 && <span className="chat-draft-file chat-draft-file--preparing" role="status">Preparing…</span>}
          </div>
        )}
        {mentions.length > 0 && (
          <div className="chat-mentions" id="chat-mentions" role="listbox" aria-label="Agents in this room">
            {mentions.map((name, index) => (
              <div key={name} id={`chat-mention-${index}`} role="option" aria-selected={index === mentionPick} className="chat-mention"
                // Pressed, not clicked: the text box keeps the caret.
                onMouseDown={event => { event.preventDefault(); pickMention(name) }}>
                @{name}
              </div>
            ))}
          </div>
        )}
        <div className="chat-composer-row">
          {!state.filesOff && (
            <>
              <button type="button" className="icon-btn chat-attach" disabled={!canAttach}
                onClick={() => picker.current?.click()} aria-label="Attach files" title="Attach files">
                <Icon name="attach" />
              </button>
              <input ref={picker} type="file" multiple hidden id="chat-file-picker"
                onChange={event => {
                  const picked = Array.from(event.target.files ?? [])
                  event.target.value = ''
                  void addFiles(picked)
                }} />
            </>
          )}
          {canDictate && (dictation.phase === 'recording' || dictation.phase === 'starting'
            ? (
              <span className="chat-recording" role="status">
                <span className="chat-recording-dot" aria-hidden="true" />
                {dictation.phase === 'starting' ? 'Starting…' : 'Recording…'}
                <button type="button" className="btn chat-mic-stop" onClick={dictation.stop} disabled={dictation.phase !== 'recording'}>
                  <Icon name="stop" size={16} />Stop
                </button>
                <button type="button" className="icon-btn icon-btn-s" onClick={dictation.cancel} aria-label="Cancel recording" title="Cancel recording">
                  <Icon name="close" size={16} />
                </button>
              </span>
            )
            : dictation.phase === 'transcribing'
              ? <span className="chat-recording" role="status">Writing down…</span>
              : (
                <button type="button" className="icon-btn chat-mic" disabled={!canSend || dictating}
                  onClick={() => { setComposerError(''); void dictation.start() }} aria-label="Dictate" title="Dictate">
                  <Icon name="mic" />
                </button>
              ))}
          <textarea ref={input} id="chat-input" className="chat-input" rows={1} value={draft}
            placeholder={canSend ? composerPlaceholder(agent.displayName, room?.room) : ''} aria-label={`Message ${agent.displayName}`}
            disabled={!canSend} onKeyDown={onKeyDown} onPaste={onPaste}
            onChange={e => {
              const { value, selectionStart } = e.target
              setDraft(value)
              setCaret(selectionStart)
              setMentionIndex(0)
              setMentionClosed(at => (mentionAt(value, selectionStart)?.at === at ? at : -1))
            }}
            onSelect={e => setCaret(e.currentTarget.selectionStart)} onBlur={() => setCaret(-1)}
            {...(room ? {
              'aria-autocomplete': 'list' as const, 'aria-controls': mentions.length > 0 ? 'chat-mentions' : undefined,
              'aria-activedescendant': mentions.length > 0 ? `chat-mention-${mentionPick}` : undefined,
            } : {})} />
          {running && (
            <button type="button" className="btn chat-stop" onClick={() => void chat?.stopTurn()} disabled={state.stopping}>
              <Icon name="stop" size={16} />{state.stopping ? 'Stopping…' : 'Stop'}
            </button>
          )}
          <button type="submit" className="btn btn-primary chat-send" aria-label="Send" title="Send"
            disabled={!canSend || tooLong || nothingToSend || preparing > 0}>
            <Icon name="send" />
          </button>
        </div>
      </form>
      {(composerError || note) && (
        <div className={`chat-composer-note${tooLong || composerError ? ' chat-composer-note--error' : ''}`} role={composerError ? 'alert' : undefined}>
          {composerError || note?.text}
        </div>
      )}
      {forwardedTo && <div className="chat-composer-note" role="status">Forwarded to {forwardedTo}</div>}
      <div className="chat-composer-hint">
        Enter to send, Shift+Enter for a new line.{room && ' @ asks an agent.'}{!state.filesOff && ' Paste or drop files to attach them.'}
      </div>
      {forwarding && (
        <ForwardDialog message={forwarding} rooms={rooms} agents={agents} clientInstanceId={tabInstanceId()}
          onClose={() => setForwarding(null)}
          // Its message may have been deleted while it was on its way, and another be started since.
          onForwarded={name => { setForwardedTo(name); setForwarding(held => (held === forwarding ? null : held)) }} />
      )}
      {canSend && deleting !== null && !state.deleted.has(deleting) && (
        <Modal label="Delete message" overlayClassName="ct-overlay" className="ct-confirm" onClose={() => setDeleting(null)}>
          <h2>Delete this message?</h2>
          <p>
            This permanently removes the message and its attachments from Comms, for everyone.
            An agent that already read it still has it in its session, with any files it saved.
            Resetting that agent’s session clears the message from its context too.
          </p>
          <div className="ct-buttons">
            <button type="button" className="btn" onClick={() => setDeleting(null)}>Cancel</button>
            <button type="button" className="btn btn-danger" onClick={() => { setDeleting(null); void chat?.deleteMessage(deleting) }}>Delete</button>
          </div>
        </Modal>
      )}
    </section>
  )
}

/** A search of the thread (#833): its words, the matches read so far, and which one is shown. */
interface SearchState {
  q: string
  matches: SearchMatch[]
  hasMore: boolean
  /** The match shown, 0 the newest; -1 for none. */
  index: number
  status: 'idle' | 'loading' | 'failed'
}

/** The search without the matches deleted since they were read (#986), at the same match or the one that took its place. */
function withoutDeletedMatches(search: SearchState, deleted: ReadonlySet<string>): SearchState {
  const kept = (match: SearchMatch) => !deleted.has(match.eventId)
  if (search.matches.every(kept)) return search
  const matches = search.matches.filter(kept)
  return { ...search, matches, index: Math.min(search.matches.slice(0, search.index).filter(kept).length, matches.length - 1) }
}

/** What the search bar says about where it stands. */
function searchCount(search: SearchState | null): string {
  if (!search) return ''
  if (search.status === 'loading' && search.matches.length === 0) return 'Searching…'
  if (search.status === 'failed') return 'Search failed'
  if (search.matches.length === 0) return 'No results'
  return `${search.index + 1} of ${search.matches.length}${search.hasMore ? '+' : ''}`
}

/** Where the connection stands, and what the person can do about it. */
export function ConnectionLine({ state, onReconnect }: { state: ChatState; onReconnect: () => void }) {
  if (state.phase === 'live') return <span className="chat-status chat-status--live">Connected</span>
  if (state.phase === 'connecting') {
    return <span className="chat-status">{state.connectedOnce ? 'Reconnecting…' : 'Connecting…'}</span>
  }
  if (state.phase === 'waiting') {
    return (
      <span className="chat-status chat-status--warn" role="status">
        {state.problem} Reconnecting shortly.
        <button type="button" className="chat-link-btn" onClick={onReconnect}>Reconnect now</button>
      </span>
    )
  }
  const action = state.stopReason === 'superseded' ? 'Use it here'
    : state.stopReason === 'not-set-up' || state.stopReason === 'forbidden' ? null
    : 'Try again'
  return (
    <span className="chat-status chat-status--error" role="alert">
      {state.problem}
      {action && <button type="button" className="chat-link-btn" onClick={onReconnect}>{action}</button>}
    </span>
  )
}
