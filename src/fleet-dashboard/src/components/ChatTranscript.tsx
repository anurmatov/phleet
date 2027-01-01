import { memo, useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import AgentMarkdown from './AgentMarkdown'
import ChatLinkPreview from './ChatLinkPreview'
import Avatar from './Avatar'
import { CardFrame, Elapsed, Step } from './ActivityCard'
import Icon from './Icon'
import ImageLightbox, { type LightboxImage } from './ImageLightbox'
import MessageMenu from './MessageMenu'
import { ReactionChips, ReactionPicker, type OnReact } from './Reactions'
import {
  attachmentWords, cardId, dayKey, dayLabel, excerpt, foldSteps, linesIn, quotedBy, statusLabel, stepsLabel, timeLabel,
  type Entry, type Quoted, type SubmissionStatus, type TurnCard,
} from '../chatTranscript'
import { attachmentContentPath, attachmentViewer, type Actor, type AttachmentRef, type Forwarded, type Reaction } from '../chatProtocol'
import { NO_REACTIONS, reactionsOn, type Reactions } from '../chatReactions'
import { sizeLabel } from '../chatFiles'
import type { PendingSend } from '../chatConnection'
import { IDLE, SpeechPlayer, type Playback } from '../chatSpeech'
import { apiFetch } from '../utils'

/** The time of day a message was written, when the conversation said. */
function Time({ at }: { at: number | null }) {
  if (at === null) return null
  return <time className="chat-time" dateTime={new Date(at).toISOString()} title={new Date(at).toLocaleString()}>{timeLabel(at)}</time>
}

const VIEWER_NAMES = { image: 'Picture', video: 'Video', audio: 'Audio', file: 'File' } as const

function usePrefersReducedMotion(override?: boolean): boolean {
  const [prefers, setPrefers] = useState(() => {
    if (override !== undefined) return override
    return typeof window !== 'undefined' && typeof window.matchMedia === 'function'
      ? window.matchMedia('(prefers-reduced-motion: reduce)').matches
      : false
  })
  useEffect(() => {
    if (override !== undefined) {
      setPrefers(override)
      return
    }
    if (typeof window === 'undefined' || typeof window.matchMedia !== 'function') return
    const query = window.matchMedia('(prefers-reduced-motion: reduce)')
    setPrefers(query.matches)
    const onChange = (event: MediaQueryListEvent) => setPrefers(event.matches)
    query.addEventListener('change', onChange)
    return () => query.removeEventListener('change', onChange)
  }, [override])
  return override ?? prefers
}

/** Snapshot frame 0 of a loaded GIF into a static PNG data URL for reduced-motion mode. */
function captureFirstFrame(image: HTMLImageElement): string | null {
  if (!image.naturalWidth || !image.naturalHeight || typeof document === 'undefined') return null
  try {
    const canvas = document.createElement('canvas')
    canvas.width = image.naturalWidth
    canvas.height = image.naturalHeight
    const ctx = canvas.getContext('2d')
    if (!ctx) return null
    ctx.drawImage(image, 0, 0)
    return canvas.toDataURL('image/png')
  } catch {
    return null
  }
}

function GifAttachment({ attachment, href, name, reducedMotion, onOpenImage, onGone }: {
  attachment: AttachmentRef
  href: string
  name: string
  reducedMotion: boolean
  onOpenImage: OpenImage
  onGone: () => void
}) {
  const imgRef = useRef<HTMLImageElement>(null)
  const [playing, setPlaying] = useState(!reducedMotion)
  const [stillUrl, setStillUrl] = useState<string | null>(null)
  useEffect(() => {
    setStillUrl(null)
  }, [href])
  useEffect(() => {
    setPlaying(!reducedMotion)
    // Capture a still from an already-loaded GIF when reduced motion turns on after load
    // (onLoad will not refire for an unchanged URL).
    if (reducedMotion && stillUrl === null) {
      const img = imgRef.current
      if (img && img.complete && img.naturalWidth > 0) {
        const frozen = captureFirstFrame(img)
        if (frozen) setStillUrl(frozen)
      }
    }
  }, [reducedMotion, stillUrl])

  const paused = reducedMotion && !playing
  const awaitingStill = paused && stillUrl === null
  const src = paused && stillUrl !== null ? stillUrl : href
  return (
    <span className="chat-picture-frame">
      <button type="button" className={`chat-picture chat-picture--gif${awaitingStill ? ' chat-picture--paused' : ''}`}
        data-attachment-id={attachment.attachmentId}
        aria-label={`View ${name}`} aria-haspopup="dialog" onClick={e => onOpenImage(attachment, e.currentTarget)}>
        <img ref={imgRef} src={src} alt={name} loading="lazy"
          className={awaitingStill ? 'chat-gif-hidden' : undefined}
          onLoad={e => {
            if (reducedMotion && stillUrl === null) {
              const frozen = captureFirstFrame(e.currentTarget)
              if (frozen) setStillUrl(frozen)
            }
          }}
          onError={onGone} />
      </button>
      {reducedMotion
        ? (
          <button type="button" className="chat-gif-badge chat-gif-toggle"
            aria-label={playing ? `Pause ${name}` : `Play ${name}`} aria-pressed={playing}
            onClick={() => setPlaying(p => !p)}>
            {playing ? 'GIF' : '▶ GIF'}
          </button>
        )
        : <span className="chat-gif-badge" aria-hidden="true">GIF</span>}
    </span>
  )
}

/**
 * A file that went with a message. A picture is shown, a video or an audio file plays in place
 * with a link that saves it, and anything else — a PDF included — is a link that saves it. Which
 * is decided by the type the chat service sniffed. The bytes come from the chat service on this
 * origin, with the browser's own sign-in.
 */
type OpenImage = (attachment: AttachmentRef, opener: HTMLButtonElement) => void

function Attachment({ attachment, onOpenImage, reducedMotion = false }: {
  attachment: AttachmentRef
  onOpenImage: OpenImage
  reducedMotion?: boolean
}) {
  const [gone, setGone] = useState(false)
  const href = attachmentContentPath(attachment.attachmentId)
  const viewer = attachmentViewer(attachment)
  const name = attachment.fileName || VIEWER_NAMES[viewer]

  if (gone) return <span className="chat-file chat-file--gone"><Icon name="file" size={16} />{name} is no longer available</span>
  if (viewer === 'image') {
    if (attachment.contentType === 'image/gif') {
      return <GifAttachment attachment={attachment} href={href} name={name} reducedMotion={reducedMotion}
        onOpenImage={onOpenImage} onGone={() => setGone(true)} />
    }
    return (
      <button type="button" className="chat-picture" data-attachment-id={attachment.attachmentId}
        aria-label={`View ${name}`} aria-haspopup="dialog" onClick={e => onOpenImage(attachment, e.currentTarget)}>
        <img src={href} alt={name} loading="lazy" onError={() => setGone(true)} />
      </button>
    )
  }
  if (viewer === 'video' || viewer === 'audio') {
    return (
      <span className={`chat-media chat-media--${viewer}`}>
        {viewer === 'video'
          ? <video src={href} controls playsInline preload="metadata" aria-label={name} onError={() => setGone(true)} />
          : <audio src={href} controls preload="metadata" aria-label={name} onError={() => setGone(true)} />}
        <a className="chat-media-save" href={href} download={attachment.fileName || true}>
          <Icon name="file" size={14} />
          <span className="chat-file-name">{name}</span>
          {attachment.byteSize !== null && <span className="chat-file-size">{sizeLabel(attachment.byteSize)}</span>}
        </a>
      </span>
    )
  }
  return (
    <a className="chat-file" href={href} download={attachment.fileName || true}>
      <Icon name="file" size={16} />
      <span className="chat-file-name">{name}</span>
      {attachment.byteSize !== null && <span className="chat-file-size">{sizeLabel(attachment.byteSize)}</span>}
    </a>
  )
}

/** Whether the person at this page wrote it: every person's message in a direct thread, theirs in a room (#877). */
function isMine(from: Actor | undefined, principalId: string): boolean {
  return !from || (from.kind === 'user' && from.id === principalId)
}

/** Who wrote what a reply answers. */
export function quotedName({ who, from }: Pick<Quoted, 'who' | 'from'>, agentLabel: string, principalId: string): string {
  return who === 'you' && isMine(from, principalId) ? 'You' : from?.name ?? agentLabel
}

/** Who wrote a message, above it: in a room, and over an agent's messages in a thread of its own. */
function Sender({ from, avatar, inRoom }: { from: Actor; avatar: string | null; inRoom: boolean }) {
  return (
    <div className="chat-sender">
      <Avatar kind={from.kind} id={from.id} name={from.name} src={avatar} size={22} />
      {from.name}{inRoom && from.kind === 'agent' && <span className="pill">agent</span>}
    </div>
  )
}

/** What a message answers: who wrote it and how it starts. Pressing it goes to that message. */
function Quote({ quoted, label, onGoTo }: { quoted: Quoted; label: string; onGoTo: (key: string) => void }) {
  if (quoted.text === '') {
    return <div className="chat-quote chat-quote--gone">{quoted.deleted ? 'Deleted message' : 'In reply to an earlier message'}</div>
  }
  return (
    <button type="button" className="chat-quote" title="Go to this message" onClick={() => onGoTo(quoted.key)}>
      <span className="chat-quote-who">{label}</span>
      <span className="chat-quote-text">{quoted.text}</span>
    </button>
  )
}

/** The id of a message's row, so a reply or a search match can scroll to it. */
export function entryElementId(key: string): string {
  return `chat-e-${key}`
}

function ReplyButton({ onReply }: { onReply: () => void }) {
  return (
    <button type="button" className="copy-btn chat-reply-btn" onClick={onReply} title="Reply" aria-label="Reply">
      <Icon name="reply" size={14} />
    </button>
  )
}

/** Stop reading a reply aloud: on the line only while it is being read (#996). Listen is in the menu. */
function StopReadingButton({ loading, onStop }: { loading: boolean; onStop: () => void }) {
  // The button goes once it is pressed, so the focus moves to the one after it.
  const stop = (button: HTMLButtonElement) => { button.parentElement?.querySelector<HTMLButtonElement>('.chat-more-btn')?.focus(); onStop() }
  return (
    <button type="button" className="copy-btn chat-listen-btn chat-listen-btn--on" onClick={event => stop(event.currentTarget)} title="Stop" aria-label="Stop reading">
      <Icon name="stop" size={14} />{loading ? 'Loading…' : 'Stop'}
    </button>
  )
}

/** The words a message passes on, under whose they are (#996). Only an agent's are read as Markdown. */
function ForwardedWords({ forwarded }: { forwarded: Forwarded }) {
  return (
    <div className={`chat-forwarded${forwarded.note ? ' chat-forwarded--below-note' : ''}`}>
      <div className="chat-forwarded-from"><Icon name="forward" size={12} />Forwarded from {forwarded.fromName}</div>
      {forwarded.words !== '' && (forwarded.fromKind === 'agent'
        ? <div className="chat-markdown"><AgentMarkdown text={forwarded.words} copyCode /></div>
        : <div className="chat-forwarded-plain">{forwarded.words}</div>)}
    </div>
  )
}

/** One player for the thread: one reply read at a time, stopped and let go when the thread closes. */
function useListen(enabled: boolean): { playback: Playback; toggle: (key: string, text: string) => void } {
  const player = useRef<SpeechPlayer | null>(null)
  const [playback, setPlayback] = useState<Playback>(IDLE)
  useEffect(() => {
    if (!enabled) return
    const created = new SpeechPlayer({
      fetch: apiFetch,
      createAudio: url => new Audio(url),
      createUrl: blob => URL.createObjectURL(blob),
      revokeUrl: url => URL.revokeObjectURL(url),
    }, setPlayback)
    player.current = created
    return () => {
      created.dispose()
      if (player.current === created) player.current = null
      setPlayback(IDLE)
    }
  }, [enabled])
  const toggle = useCallback((key: string, text: string) => player.current?.toggle(key, text), [])
  return { playback, toggle }
}

const isoTime = (at: number | null) => (at === null ? null : new Date(at).toISOString())

/**
 * What a turn did on the way to its answer (#876): the tools it used and what the agent said
 * between them. While the turn runs, its line says what the agent is doing.
 */
const TurnRow = memo(function TurnRow({ turn, endedAt = null, live = false, open, onToggle, onReply, onForward, linkTo, onDelete, reactions, principalId, onReact, agentLabel, stop = null, onStop }: {
  turn: TurnCard
  endedAt?: number | null
  live?: boolean
  open: boolean
  onToggle: (id: string, open: boolean) => void
  onReply?: (quoted: Quoted) => void
  onForward?: (message: Quoted) => void
  linkTo?: (key: string) => string
  onDelete?: (key: string) => void
  /** What is on the messages (#878): those said inside the card are found in it. */
  reactions: Reactions
  principalId: string
  onReact?: OnReact
  agentLabel: string
  /** In a room each running turn has its own Stop. */
  stop?: StopState
  onStop?: (turn: TurnCard) => void
}) {
  const any = turn.steps.length > 0
  const name = turn.agent?.name ?? agentLabel
  const from = isoTime(turn.startedAt)
  const to = isoTime(endedAt)
  return (
    <div className={`chat-turn${live ? ' chat-turn--live' : ''}`}>
      <CardFrame label={turn.agent ? `Activity of ${name}` : 'Activity'} open={open && any} onToggle={any ? () => onToggle(cardId(turn, live), !open) : undefined} head={
        <>
          {live && <span className="chat-working-dots" aria-hidden="true"><i /><i /><i /></span>}
          {live ? <span>{turn.tool ? `${name} is using ${turn.tool}…` : `${name} is working…`}</span> : turn.agent && <span>{name}</span>}
          {any && <span className="chat-turn-count">{stepsLabel(turn)}</span>}
          {/* The clock is for eyes: read aloud every second it would drown everything else. */}
          {from && (live || to) && <span className="chat-turn-time" aria-hidden={live || undefined}><Elapsed from={from} to={to} /></span>}
        </>
      } action={stop && (
        <button type="button" className="btn btn-s chat-turn-stop" disabled={stop === 'sent'} onClick={() => onStop?.(turn)}
          aria-label={stop === 'sent' ? `Stopping ${name}` : `Stop ${name}`}>
          <Icon name="stop" size={14} />{stop === 'sent' ? 'Stopping…' : 'Stop'}
        </button>
      )}>
        <ol className="act-steps">
          {foldSteps(turn.steps).map(({ step, count }) => (step.type === 'tool'
            ? <Step key={step.seq} kind="tool" at={isoTime(step.at)}>{step.tool}{count > 1 && ` ×${count}`}</Step>
            : (
              <Step key={step.seq} kind="message" at={isoTime(step.at)} id={entryElementId(step.key)}>
                <div className="chat-markdown"><AgentMarkdown text={step.text} copyCode /></div>
                <ReactionChips eventId={step.key} reactions={reactionsOn(reactions, step.key)} principalId={principalId} onReact={onReact} />
                <div className="chat-meta">
                  {step.note && <span>{step.note}</span>}
                  {onReply && <ReplyButton onReply={() => onReply({ key: step.key, who: 'agent', text: excerpt(step.text), from: step.from })} />}
                  {onReact && <ReactionPicker eventId={step.key} reactions={reactionsOn(reactions, step.key)} principalId={principalId} onReact={onReact} />}
                  <MessageMenu text={step.text} link={linkTo?.(step.key)} onDelete={onDelete && (() => onDelete(step.key))}
                    onForward={onForward && (() => onForward({ key: step.key, who: 'agent', text: excerpt(step.text), from: step.from }))} />
                </div>
              </Step>
            )))}
        </ol>
      </CardFrame>
    </div>
  )
})

const EntryRow = memo(function EntryRow({ entry, sender = null, avatar = null, label, quoted, onReply, onForward, linkTo, onDelete, reactions, onReact, onGoTo, agentLabel, principalId, onOpenImage, onListen, listening = null, listenFailed = false, reducedMotion = false }: {
  entry: Exclude<Entry, { type: 'turn' }>
  /** Who to name above the message. Null where that is clear: the reader's own, or as the one before. */
  sender?: Actor | null
  /** Their picture, or null for none. */
  avatar?: string | null
  label: string | null
  quoted: Quoted | null
  onReply?: (quoted: Quoted) => void
  onForward?: (message: Quoted) => void
  linkTo?: (key: string) => string
  /** Absent on a message the reader may not delete. */
  onDelete?: (key: string) => void
  reactions: readonly Reaction[]
  onReact?: OnReact
  onGoTo: (key: string) => void
  agentLabel: string
  principalId: string
  onOpenImage: OpenImage
  /** Read a finished reply aloud. Absent where read-aloud is not offered. */
  onListen?: (key: string, text: string) => void
  /** Where reading this reply stands, when it is the one being read. */
  listening?: Playback['phase'] | null
  listenFailed?: boolean
  reducedMotion?: boolean
}) {
  const picker = onReact && <ReactionPicker eventId={entry.key} reactions={reactions} principalId={principalId} onReact={onReact} />
  if (entry.type === 'you') {
    const words = entry.text.trim() !== '' ? entry.text : attachmentWords(entry.attachments)
    const mine = isMine(entry.from, principalId)
    const { forwarded } = entry
    // One that was itself forwarded is passed on as its author's, without the note it came with.
    const passedOn: Quoted = forwarded
      ? {
          key: entry.key, who: forwarded.fromKind === 'agent' ? 'agent' : 'you', from: { kind: forwarded.fromKind, id: '', name: forwarded.fromName },
          text: excerpt(forwarded.words) || attachmentWords(entry.attachments),
        }
      : { key: entry.key, who: 'you', text: excerpt(words), from: entry.from }
    return (
      <div className={`chat-row chat-row--${mine ? 'you' : 'other'}`} id={entryElementId(entry.key)}>
        {sender && !mine && <Sender from={sender} avatar={avatar} inRoom />}
        {quoted && <Quote quoted={quoted} label={quotedName(quoted, agentLabel, principalId)} onGoTo={onGoTo} />}
        {entry.attachments.length > 0 && (
          <div className="chat-attachments">
            {entry.attachments.map(a => <Attachment key={a.attachmentId} attachment={a} onOpenImage={onOpenImage} reducedMotion={reducedMotion} />)}
          </div>
        )}
        {(entry.text !== '' || forwarded) && (
          <div className={`chat-bubble chat-bubble--${mine ? 'you' : 'other'}`}>
            {mine && <span className="chat-sr-only">You: </span>}{forwarded ? forwarded.note : entry.text}
            {forwarded && <ForwardedWords forwarded={forwarded} />}
            <ChatLinkPreview text={entry.text} />
          </div>
        )}
        <ReactionChips eventId={entry.key} reactions={reactions} principalId={principalId} onReact={onReact} />
        {(onReply || onReact || onForward || linkTo || onDelete || entry.at !== null || label) && (
          <div className="chat-meta">
            {onReply && <ReplyButton onReply={() => onReply({ key: entry.key, who: 'you', text: excerpt(words), from: entry.from })} />}
            {picker}
            <MessageMenu link={linkTo?.(entry.key)} onDelete={onDelete && (() => onDelete(entry.key))}
              onForward={onForward && passedOn.text !== '' ? () => onForward(passedOn) : undefined} />
            <Time at={entry.at} />{label && <span>{label}</span>}
          </div>
        )}
      </div>
    )
  }
  if (entry.type === 'agent') {
    const empty = entry.text.trim() === ''
    const reading = listening === 'loading' || listening === 'playing'
    const start = excerpt(entry.text) || attachmentWords(entry.attachments ?? [])
    return (
      <div className="chat-row chat-row--agent" id={entryElementId(entry.key)}>
        {sender && <Sender from={sender} avatar={avatar} inRoom={entry.from !== undefined} />}
        {quoted && <Quote quoted={quoted} label={quotedName(quoted, agentLabel, principalId)} onGoTo={onGoTo} />}
        {!empty && (
          <div className={`chat-bubble chat-bubble--agent chat-markdown${entry.interim ? ' chat-bubble--interim' : ''}`}>
            {!entry.from && <span className="chat-sr-only">Agent: </span>}
            <AgentMarkdown text={entry.text} copyCode />
            {!entry.interim && <ChatLinkPreview text={entry.text} />}
          </div>
        )}
        {entry.attachments && entry.attachments.length > 0 && (
          <div className="chat-attachments">
            {entry.attachments.map(a => <Attachment key={a.attachmentId} attachment={a} onOpenImage={onOpenImage} reducedMotion={reducedMotion} />)}
          </div>
        )}
        <ReactionChips eventId={entry.key} reactions={reactions} principalId={principalId} onReact={onReact} />
        {(entry.at !== null || entry.note || onReact || onForward || linkTo || onDelete || !empty) && (
          <div className="chat-meta">
            <Time at={entry.at} />
            {entry.note && <span>{entry.note}</span>}
            {!empty && onReply && <ReplyButton onReply={() => onReply({ key: entry.key, who: 'agent', text: excerpt(entry.text), from: entry.from })} />}
            {picker}
            {reading && onListen && <StopReadingButton loading={listening === 'loading'} onStop={() => onListen(entry.key, entry.text)} />}
            <MessageMenu text={empty ? undefined : entry.text} link={linkTo?.(entry.key)} onDelete={onDelete && (() => onDelete(entry.key))}
              onListen={!empty && !entry.interim && !reading && onListen ? () => onListen(entry.key, entry.text) : undefined}
              onForward={onForward && start !== '' ? () => onForward({ key: entry.key, who: 'agent', text: start, from: entry.from }) : undefined} />
            {listenFailed && <span className="chat-listen-failed" role="alert">Couldn’t read this aloud.</span>}
          </div>
        )}
      </div>
    )
  }
  return <div className={`chat-system chat-system--${entry.tone}`}>{entry.from && `${entry.from.name}: `}{entry.text}</div>
})

const PendingRow = memo(function PendingRow({ pending, onRetry, onDiscard, onRemoveReply, onGoTo, agentLabel, principalId }: {
  agentLabel: string
  principalId: string
  onGoTo: (key: string) => void
  pending: PendingSend
  onRetry: (submissionId: string) => void
  onDiscard: (submissionId: string) => void
  onRemoveReply?: (submissionId: string) => void
}) {
  const uploading = pending.files.some(f => f.attachmentId === null)
  return (
    <div className="chat-row chat-row--you">
      {pending.replyTo && <Quote quoted={pending.replyTo} label={quotedName(pending.replyTo, agentLabel, principalId)} onGoTo={onGoTo} />}
      {pending.files.length > 0 && (
        <div className="chat-attachments">
          {pending.files.map(f => (f.previewUrl
            ? <span key={f.id} className="chat-picture chat-picture--pending"><img src={f.previewUrl} alt={f.fileName} /></span>
            : <span key={f.id} className="chat-file"><Icon name="file" size={16} /><span className="chat-file-name">{f.fileName}</span></span>))}
        </div>
      )}
      {pending.text !== '' && (
        <div className={`chat-bubble chat-bubble--you${pending.status === 'failed' ? ' chat-bubble--failed' : ''}`}>
          <span className="chat-sr-only">You: </span>{pending.text}
        </div>
      )}
      {pending.status === 'sending' && <div className="chat-meta">{uploading ? 'Uploading…' : 'Sending…'}</div>}
      {pending.status === 'sent' && <div className="chat-meta">Sent</div>}
      {pending.status === 'failed' && (
        <div className="chat-meta chat-meta--error" role="alert">
          <span>{pending.problem}</span>
          {pending.canRemoveReply && onRemoveReply && (
            <button type="button" className="chat-link-btn" onClick={() => onRemoveReply(pending.submissionId)}>Remove reply</button>
          )}
          {pending.canRetry && (
            <button type="button" className="chat-link-btn" onClick={() => onRetry(pending.submissionId)}>Retry</button>
          )}
          <button type="button" className="chat-link-btn" onClick={() => onDiscard(pending.submissionId)}>Discard</button>
        </div>
      )}
    </div>
  )
})

/** Whether a running turn has a Stop: `sent` once it was pressed. */
export type StopState = 'offer' | 'sent' | null

const NO_TURNS: readonly TurnCard[] = []
const NO_CARDS: ReadonlyMap<string, boolean> = new Map()
const NONE_DELETED: ReadonlySet<string> = new Set()
const nothing = () => {}
const noAvatar = () => null

/**
 * The thread: what the conversation holds, in order, then what this page sent that the
 * conversation does not show yet, then the turns that have not ended. A person's words are plain
 * text; only what an agent wrote is read as Markdown. A line names the day wherever the day changes.
 */
export default function ChatTranscript({
  entries, turns = NO_TURNS, live = false, cards = NO_CARDS, onToggleCard = nothing, onGoTo = nothing,
  status, pending, onRetry, onDiscard, onRemoveReply, onReply, onForward, linkTo, onDelete, deleteAny = false, deleted = NONE_DELETED, reactions = NO_REACTIONS, onReact, agentLabel = 'Agent', agent, avatarOf = noAvatar, principalId = '', stopOf, onStop, canListen = false, now = Date.now(), reducedMotion,
}: {
  entries: Entry[]
  /** The turns whose ending these entries do not hold: one, or in a room one per agent. */
  turns?: readonly TurnCard[]
  /** They are running now. Otherwise their endings are below the stretch shown. */
  live?: boolean
  /** The turn cards the reader opened (true) or closed. Any other is open while its turn runs. */
  cards?: ReadonlyMap<string, boolean>
  onToggleCard?: (id: string, open: boolean) => void
  /** Bring the message with this `key` into view. */
  onGoTo?: (key: string) => void
  status: Record<string, SubmissionStatus>
  pending: PendingSend[]
  onRetry: (submissionId: string) => void
  onDiscard: (submissionId: string) => void
  onRemoveReply?: (submissionId: string) => void
  /** What the agent is called, for naming whose message a reply answers. */
  agentLabel?: string
  /** The agent a thread of its own is with: named once above each run of its messages. */
  agent?: Actor
  /** Where someone's picture is (#878), or null for none. */
  avatarOf?: (who: Actor) => string | null
  /** The person at this page: in a room (#877), what tells their messages from other people's. */
  principalId?: string
  /** In a room: whether a running turn has a Stop, and pressing it. */
  stopOf?: (turn: TurnCard) => StopState
  onStop?: (turn: TurnCard) => void
  /** Start a reply to a message. Absent where replying is not offered. */
  onReply?: (quoted: Quoted) => void
  /** Ask where to forward a message (#996). Absent where it is not offered. */
  onForward?: (message: Quoted) => void
  /** The link to the message with this `key` (#978), for Copy link. Absent where it is not offered. */
  linkTo?: (key: string) => string
  /** Ask to delete the message with this `key` (#986): the reader's own ones, or with `deleteAny` any. */
  onDelete?: (key: string) => void
  deleteAny?: boolean
  /** The messages known to be deleted, for what quotes one. */
  deleted?: ReadonlySet<string>
  /** What is on the messages (#878). */
  reactions?: Reactions
  /** Put an emoji on a message or take it off. Absent where reacting is not offered. */
  onReact?: OnReact
  /** The chat service reads replies aloud: each finished reply has Listen. */
  canListen?: boolean
  /** The moment "Today" is judged from. */
  now?: number
  /** Override prefers-reduced-motion (used in SSR tests). */
  reducedMotion?: boolean
}) {
  const prefersReducedMotion = usePrefersReducedMotion(reducedMotion)
  const { playback, toggle } = useListen(canListen)
  const byKey = useMemo(() => new Map(linesIn(entries, turns).map(entry => [entry.key, entry])), [entries, turns])
  const thread = useRef<HTMLDivElement>(null)
  const [lightbox, setLightbox] = useState<{ images: LightboxImage[]; index: number; opener: HTMLButtonElement } | null>(null)
  const openImage = useCallback<OpenImage>((attachment, opener) => {
    const attachments = new Map<string, AttachmentRef>()
    for (const entry of entries) {
      if (entry.type === 'you' || entry.type === 'agent') {
        for (const file of entry.attachments ?? []) attachments.set(file.attachmentId, file)
      }
    }
    // Read the loaded thumbnails in transcript order. Lazy images and gone files are not gallery
    // entries, and a pending upload still has no server-backed download.
    const loaded = new Map<string, LightboxImage>()
    for (const button of thread.current?.querySelectorAll<HTMLButtonElement>('button.chat-picture[data-attachment-id]') ?? []) {
      const id = button.dataset.attachmentId
      if (!id) continue
      const file = attachments.get(id)
      const image = button.querySelector('img')
      if (file && image?.complete && image.naturalWidth && !loaded.has(id)) {
        loaded.set(id, { ...file, width: image.naturalWidth, height: image.naturalHeight })
      }
    }
    const images = [...loaded.values()]
    const index = images.findIndex(file => file.attachmentId === attachment.attachmentId)
    if (index >= 0) setLightbox({ images, index, opener })
  }, [entries])

  // The message being read aloud or looked at was deleted: no more of it.
  useEffect(() => {
    if (playback.key !== null && deleted.has(playback.key)) toggle(playback.key, '')
    if (lightbox && deleted.size > 0 && !lightbox.opener.isConnected) setLightbox(null)
  }, [deleted, playback.key, toggle, lightbox])

  const deleteAgents = deleteAny ? onDelete : undefined
  const rows: ReactNode[] = []
  let day: number | null = null
  // In a thread with one agent: its messages follow each other, so the next one is not named again.
  let agentNamed = false
  for (const entry of entries) {
    if (entry.at !== null && dayKey(entry.at) !== day) {
      day = dayKey(entry.at)
      agentNamed = false
      rows.push(<div key={`day:${entry.key}`} className="chat-day" role="separator"><span>{dayLabel(entry.at, now)}</span></div>)
    }
    if (entry.type === 'turn') {
      rows.push(<TurnRow key={entry.key} turn={entry.turn} endedAt={entry.at} open={cards.get(entry.key) ?? false}
        onToggle={onToggleCard} onReply={onReply} onForward={onForward} linkTo={linkTo} onDelete={deleteAgents} reactions={reactions} principalId={principalId} onReact={onReact} agentLabel={agentLabel} />)
      continue
    }
    const sender = entry.from ?? (entry.type === 'agent' && !agentNamed ? agent : null) ?? null
    agentNamed = entry.type === 'agent'
    rows.push(
      <EntryRow key={entry.key} entry={entry} sender={sender} avatar={sender && avatarOf(sender)} quoted={quotedBy(entry, byKey, deleted)} onReply={onReply} onForward={onForward} linkTo={linkTo} onGoTo={onGoTo} agentLabel={agentLabel} principalId={principalId} onOpenImage={openImage}
        reactions={reactionsOn(reactions, entry.key)} onReact={onReact}
        onDelete={entry.type === 'you' && isMine(entry.from, principalId) ? onDelete : deleteAgents}
        label={entry.type === 'you' ? statusLabel(status[entry.submissionId]) : null}
        onListen={canListen && entry.type === 'agent' ? toggle : undefined}
        listening={playback.key === entry.key ? playback.phase : null} listenFailed={playback.failedKey === entry.key}
        reducedMotion={prefersReducedMotion} />,
    )
  }
  return (
    <>
      <div ref={thread} className="chat-transcript-entries">{rows}</div>
      {lightbox && <ImageLightbox images={lightbox.images} initialIndex={lightbox.index}
        opener={lightbox.opener} onClose={() => setLightbox(null)} />}
      {pending.map(p => (
        <PendingRow key={`pending:${p.submissionId}`} pending={p} onRetry={onRetry} onDiscard={onDiscard}
          onRemoveReply={onRemoveReply} onGoTo={onGoTo} agentLabel={agentLabel} principalId={principalId} />
      ))}
      {turns.map(turn => (live || turn.steps.length > 0) && (
        <TurnRow key={turn.agent?.id ?? ''} turn={live ? turn : { ...turn, partial: true }} live={live} open={cards.get(cardId(turn, live)) ?? live}
          onToggle={onToggleCard} onReply={onReply} onForward={onForward} linkTo={linkTo} onDelete={deleteAgents} reactions={reactions} principalId={principalId} onReact={onReact} agentLabel={agentLabel} stop={live && stopOf ? stopOf(turn) : null} onStop={onStop} />
      ))}
    </>
  )
}
