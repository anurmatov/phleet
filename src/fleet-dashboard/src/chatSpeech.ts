// Dictation and read-aloud in chat (#827), through the chat service's speech routes. Whole
// utterances only: a recording goes up when it is finished, and a reply is fetched as one MP3.
//
// Plain functions and one small player with the browser passed in, so `npm test` drives them
// with fakes. The component hooks are in ChatView.tsx and ChatTranscript.tsx.

type Fetch = (url: string, init?: RequestInit) => Promise<Response>

export const TRANSCRIBE_PATH = '/v1/speech/transcribe'
export const SYNTHESIZE_PATH = '/v1/speech/synthesize'
/** The longest text the chat service reads aloud, in UTF-16 units as it counts them. */
export const MAX_SPEECH_TEXT = 2000

export type Transcribed = { ok: true; text: string } | { ok: false; problem: string }

/** Send a finished recording to be written down. Never throws. */
export async function transcribe(fetch: Fetch, audio: Blob): Promise<Transcribed> {
  const failed: Transcribed = { ok: false, problem: 'Dictation failed. Try again.' }
  const form = new FormData()
  form.append('audio', audio, audio.type.includes('ogg') ? 'speech.ogg' : audio.type.includes('mp4') ? 'speech.m4a' : 'speech.webm')
  try {
    const response = await fetch(TRANSCRIBE_PATH, { method: 'POST', body: form })
    if (response.status === 413) return { ok: false, problem: 'That recording is too long to write down.' }
    if (!response.ok) return failed
    const body: unknown = await response.json()
    const text = body !== null && typeof body === 'object' ? (body as { text?: unknown }).text : undefined
    if (typeof text !== 'string') return failed
    return text.trim() === '' ? { ok: false, problem: 'Nothing was heard. Try again.' } : { ok: true, text: text.trim() }
  } catch {
    return failed
  }
}

/** The draft with dictated words added: after what is there, never in place of it. */
export function withDictation(draft: string, text: string): string {
  if (draft.trim() === '') return text
  return /\s$/.test(draft) ? draft + text : `${draft} ${text}`
}

/** What the browser said when the microphone could not be opened, in words. */
export function micProblem(error: unknown): string {
  const name = error !== null && typeof error === 'object' ? (error as { name?: unknown }).name : undefined
  if (name === 'NotAllowedError' || name === 'SecurityError') return 'Microphone access was denied.'
  if (name === 'NotFoundError') return 'No microphone was found.'
  return 'The microphone could not be opened.'
}

/** A reply as it is sent to be read: at most the first {@link MAX_SPEECH_TEXT} units, never half a character. */
export function speechText(reply: string): string {
  const text = reply.trim()
  if (text.length <= MAX_SPEECH_TEXT) return text
  const clipped = text.slice(0, MAX_SPEECH_TEXT)
  return /[\uD800-\uDBFF]$/.test(clipped) ? clipped.slice(0, -1) : clipped
}

/** An `<audio>` as the player uses it. */
export interface AudioLike {
  play(): Promise<void>
  pause(): void
  onended: ((event: Event) => unknown) | null
  onerror: ((event: Event | string) => unknown) | null
}

export interface SpeechDeps {
  fetch: Fetch
  createAudio(url: string): AudioLike
  createUrl(blob: Blob): string
  revokeUrl(url: string): void
}

/** Which reply is being read, if any, and the one that could not be. */
export interface Playback {
  key: string | null
  phase: 'idle' | 'loading' | 'playing'
  /** The reply that last failed to play. */
  failedKey: string | null
}

export const IDLE: Playback = { key: null, phase: 'idle', failedKey: null }

/**
 * Reads one reply at a time: starting another stops the first, and pressing the one playing stops
 * it. Every object URL is let go when its playback ends, stops or fails, and on dispose.
 */
export class SpeechPlayer {
  private playback: Playback = IDLE
  private generation = 0
  private audio: AudioLike | null = null
  private url: string | null = null
  private readonly deps: SpeechDeps
  private readonly onChange: (playback: Playback) => void

  constructor(deps: SpeechDeps, onChange: (playback: Playback) => void) {
    this.deps = deps
    this.onChange = onChange
  }

  get current(): Playback { return this.playback }

  /** Read this reply, or stop it when it is the one being read. */
  toggle(key: string, text: string): void {
    if (this.playback.key === key) { this.stop(); return }
    void this.play(key, text)
  }

  stop(): void {
    this.generation++
    this.release()
    this.set({ key: null, phase: 'idle', failedKey: null })
  }

  dispose(): void {
    this.generation++
    this.release()
  }

  private async play(key: string, text: string): Promise<void> {
    const generation = ++this.generation
    this.release()
    this.set({ key, phase: 'loading', failedKey: null })
    let audio: Blob | null = null
    try {
      const response = await this.deps.fetch(SYNTHESIZE_PATH, {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ text: speechText(text) }),
      })
      if (response.ok) audio = await response.blob()
    } catch { /* failed below */ }
    if (generation !== this.generation) return
    if (!audio || audio.size === 0) { this.fail(key); return }

    const url = this.deps.createUrl(audio)
    const element = this.deps.createAudio(url)
    this.url = url
    this.audio = element
    element.onended = () => { if (generation === this.generation) this.stop() }
    element.onerror = () => { if (generation === this.generation) this.fail(key) }
    this.set({ key, phase: 'playing', failedKey: null })
    try {
      await element.play()
    } catch {
      if (generation === this.generation) this.fail(key)
    }
  }

  private fail(key: string): void {
    this.generation++
    this.release()
    this.set({ key: null, phase: 'idle', failedKey: key })
  }

  private release(): void {
    if (this.audio) {
      this.audio.onended = null
      this.audio.onerror = null
      this.audio.pause()
      this.audio = null
    }
    if (this.url) {
      this.deps.revokeUrl(this.url)
      this.url = null
    }
  }

  private set(playback: Playback): void {
    this.playback = playback
    this.onChange(playback)
  }
}
