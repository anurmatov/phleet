import { memo, useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import AgentMarkdown from './AgentMarkdown'
import CopyButton from './CopyButton'
import Icon from './Icon'
import ImageLightbox, { type LightboxImage } from './ImageLightbox'
import {
  attachmentWords, dayKey, dayLabel, excerpt, quotedBy, statusLabel, timeLabel, type Entry, type Quoted, type SubmissionStatus,
} from '../chatTranscript'
import { attachmentContentPath, attachmentViewer, type AttachmentRef } from '../chatProtocol'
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

/** What a message answers: who wrote it and how it starts. Pressing it goes to that message. */
function Quote({ quoted, agentLabel }: { quoted: Quoted; agentLabel: string }) {
  const label = quoted.who === 'you' ? 'You' : agentLabel
  if (quoted.text === '') return <div className="chat-quote chat-quote--gone">In reply to an earlier message</div>
  return (
    <button type="button" className="chat-quote" title="Go to this message"
      onClick={() => {
        const target = document.getElementById(entryElementId(quoted.key))
        if (!target) return
        target.scrollIntoView({ block: 'center', behavior: 'smooth' })
        target.classList.remove('chat-row--flash')
        // Reading a layout property between the two makes the browser start the animation again.
        void target.offsetWidth
        target.classList.add('chat-row--flash')
      }}>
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

/** Read a reply aloud, or stop reading it. */
function ListenButton({ phase, failed, onToggle }: { phase: Playback['phase'] | null; failed: boolean; onToggle: () => void }) {
  const active = phase === 'loading' || phase === 'playing'
  return (
    <>
      <button type="button" className={`copy-btn chat-listen-btn${active ? ' chat-listen-btn--on' : ''}`} onClick={onToggle}
        aria-label={active ? 'Stop reading' : 'Listen to reply'} title={active ? 'Stop' : 'Listen'} aria-pressed={active}>
        <Icon name={active ? 'stop' : 'speaker'} size={14} />
        {phase === 'loading' ? 'Loading…' : phase === 'playing' ? 'Stop' : 'Listen'}
      </button>
      {failed && <span className="chat-listen-failed" role="alert">Couldn’t read this aloud.</span>}
    </>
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

const EntryRow = memo(function EntryRow({ entry, label, quoted, onReply, agentLabel, onOpenImage, onListen, listening = null, listenFailed = false, reducedMotion = false }: {
  entry: Entry
  label: string | null
  quoted: Quoted | null
  onReply?: (quoted: Quoted) => void
  agentLabel: string
  onOpenImage: OpenImage
  /** Read a finished reply aloud. Absent where read-aloud is not offered. */
  onListen?: (key: string, text: string) => void
  /** Where reading this reply stands, when it is the one being read. */
  listening?: Playback['phase'] | null
  listenFailed?: boolean
  reducedMotion?: boolean
}) {
  if (entry.type === 'you') {
    const words = entry.text.trim() !== '' ? entry.text : attachmentWords(entry.attachments)
    return (
      <div className="chat-row chat-row--you" id={entryElementId(entry.key)}>
        {quoted && <Quote quoted={quoted} agentLabel={agentLabel} />}
        {entry.attachments.length > 0 && (
          <div className="chat-attachments">
            {entry.attachments.map(a => <Attachment key={a.attachmentId} attachment={a} onOpenImage={onOpenImage} reducedMotion={reducedMotion} />)}
          </div>
        )}
        {entry.text !== '' && (
          <div className="chat-bubble chat-bubble--you">
            <span className="chat-sr-only">You: </span>{entry.text}
          </div>
        )}
        {(onReply || entry.at !== null || label) && (
          <div className="chat-meta">
            {onReply && <ReplyButton onReply={() => onReply({ key: entry.key, who: 'you', text: excerpt(words) })} />}
            <Time at={entry.at} />{label && <span>{label}</span>}
          </div>
        )}
      </div>
    )
  }
  if (entry.type === 'agent') {
    const empty = entry.text.trim() === ''
    return (
      <div className="chat-row chat-row--agent" id={entryElementId(entry.key)}>
        {!empty && (
          <div className={`chat-bubble chat-bubble--agent chat-markdown${entry.interim ? ' chat-bubble--interim' : ''}`}>
            <span className="chat-sr-only">Agent: </span>
            <AgentMarkdown text={entry.text} copyCode />
          </div>
        )}
        {entry.attachments && entry.attachments.length > 0 && (
          <div className="chat-attachments">
            {entry.attachments.map(a => <Attachment key={a.attachmentId} attachment={a} onOpenImage={onOpenImage} reducedMotion={reducedMotion} />)}
          </div>
        )}
        {(entry.at !== null || entry.note || !empty) && (
          <div className="chat-meta">
            <Time at={entry.at} />
            {entry.note && <span>{entry.note}</span>}
            {!empty && <CopyButton text={entry.text} label="Copy reply" />}
            {!empty && !entry.interim && onListen && (
              <ListenButton phase={listening} failed={listenFailed} onToggle={() => onListen(entry.key, entry.text)} />
            )}
            {!empty && onReply && <ReplyButton onReply={() => onReply({ key: entry.key, who: 'agent', text: excerpt(entry.text) })} />}
          </div>
        )}
      </div>
    )
  }
  return <div className={`chat-system chat-system--${entry.tone}`}>{entry.text}</div>
})

const PendingRow = memo(function PendingRow({ pending, onRetry, onDiscard, onRemoveReply, agentLabel }: {
  agentLabel: string
  pending: PendingSend
  onRetry: (submissionId: string) => void
  onDiscard: (submissionId: string) => void
  onRemoveReply?: (submissionId: string) => void
}) {
  const uploading = pending.files.some(f => f.attachmentId === null)
  return (
    <div className="chat-row chat-row--you">
      {pending.replyTo && <Quote quoted={pending.replyTo} agentLabel={agentLabel} />}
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

/**
 * The thread: what the conversation holds, in order, then what this page sent that the
 * conversation does not show yet. The person's own words are plain text; only the agent's replies
 * are read as Markdown. A line names the day wherever the day changes.
 */
export default function ChatTranscript({
  entries, status, pending, onRetry, onDiscard, onRemoveReply, onReply, agentLabel = 'Agent', canListen = false, now = Date.now(), reducedMotion,
}: {
  entries: Entry[]
  status: Record<string, SubmissionStatus>
  pending: PendingSend[]
  onRetry: (submissionId: string) => void
  onDiscard: (submissionId: string) => void
  onRemoveReply?: (submissionId: string) => void
  /** What the agent is called, for naming whose message a reply answers. */
  agentLabel?: string
  /** Start a reply to a message. Absent where replying is not offered. */
  onReply?: (quoted: Quoted) => void
  /** The chat service reads replies aloud: each finished reply has Listen. */
  canListen?: boolean
  /** The moment "Today" is judged from. */
  now?: number
  /** Override prefers-reduced-motion (used in SSR tests). */
  reducedMotion?: boolean
}) {
  const prefersReducedMotion = usePrefersReducedMotion(reducedMotion)
  const { playback, toggle } = useListen(canListen)
  const byKey = useMemo(() => new Map(entries.map(entry => [entry.key, entry])), [entries])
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

  const rows: ReactNode[] = []
  let day: number | null = null
  for (const entry of entries) {
    if (entry.at !== null && dayKey(entry.at) !== day) {
      day = dayKey(entry.at)
      rows.push(<div key={`day:${entry.key}`} className="chat-day" role="separator"><span>{dayLabel(entry.at, now)}</span></div>)
    }
    rows.push(
      <EntryRow key={entry.key} entry={entry} quoted={quotedBy(entry, byKey)} onReply={onReply} agentLabel={agentLabel} onOpenImage={openImage}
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
          onRemoveReply={onRemoveReply} agentLabel={agentLabel} />
      ))}
    </>
  )
}
