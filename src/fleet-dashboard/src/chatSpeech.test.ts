import { test } from 'node:test'
import assert from 'node:assert/strict'
import {
  IDLE, MAX_SPEECH_TEXT, SYNTHESIZE_PATH, SpeechPlayer, TRANSCRIBE_PATH, micProblem, speechText, transcribe, withDictation,
  type AudioLike, type Playback, type SpeechDeps,
} from './chatSpeech.ts'

type Call = { url: string; init?: RequestInit }

function fetchAnswering(answer: (call: Call) => Response | Promise<Response>) {
  const calls: Call[] = []
  const fetch = async (url: string, init?: RequestInit) => {
    const call = { url, init }
    calls.push(call)
    return answer(call)
  }
  return { fetch, calls }
}

const json = (status: number, body: unknown) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

// ── dictation ───────────────────────────────────────────────────────────────

test('a recording goes up as the multipart `audio` part and comes back as trimmed words', async () => {
  const { fetch, calls } = fetchAnswering(() => json(200, { protocol: 'fleet.conversation.v1', text: '  hello there ' }))
  const result = await transcribe(fetch, new Blob(['abc'], { type: 'audio/webm;codecs=opus' }))

  assert.deepEqual(result, { ok: true, text: 'hello there' })
  assert.equal(calls[0].url, TRANSCRIBE_PATH)
  assert.equal(calls[0].init?.method, 'POST')
  const form = calls[0].init?.body as FormData
  const audio = form.get('audio') as File
  assert.equal(audio.name, 'speech.webm')
  assert.equal(await audio.text(), 'abc')
})

test('a failed dictation is a short sentence, never an exception', async () => {
  const blob = new Blob(['x'], { type: 'audio/ogg' })
  assert.deepEqual(await transcribe(fetchAnswering(() => json(413, { code: 'payload_too_large' })).fetch, blob),
    { ok: false, problem: 'That recording is too long to write down.' })
  assert.deepEqual(await transcribe(fetchAnswering(() => json(502, { code: 'executor_error' })).fetch, blob),
    { ok: false, problem: 'Dictation failed. Try again.' })
  assert.deepEqual(await transcribe(fetchAnswering(() => { throw new TypeError('offline') }).fetch, blob),
    { ok: false, problem: 'Dictation failed. Try again.' })
  assert.deepEqual(await transcribe(fetchAnswering(() => json(200, { nope: 1 })).fetch, blob),
    { ok: false, problem: 'Dictation failed. Try again.' })
  assert.deepEqual(await transcribe(fetchAnswering(() => json(200, { text: '  ' })).fetch, blob),
    { ok: false, problem: 'Nothing was heard. Try again.' })
})

test('dictated words join the draft after what is there', () => {
  assert.equal(withDictation('', 'hello'), 'hello')
  assert.equal(withDictation('   ', 'hello'), 'hello')
  assert.equal(withDictation('Please', 'check this'), 'Please check this')
  assert.equal(withDictation('Line one\n', 'two'), 'Line one\ntwo')
})

test('a microphone that will not open says why in words', () => {
  assert.equal(micProblem(Object.assign(new Error('x'), { name: 'NotAllowedError' })), 'Microphone access was denied.')
  assert.equal(micProblem({ name: 'NotFoundError' }), 'No microphone was found.')
  assert.equal(micProblem(new Error('other')), 'The microphone could not be opened.')
  assert.equal(micProblem(null), 'The microphone could not be opened.')
})

// ── read-aloud ──────────────────────────────────────────────────────────────

test('a long reply is read from its start, cut at the limit and never through a character', () => {
  assert.equal(speechText('  short  '), 'short')
  assert.equal(speechText('a'.repeat(MAX_SPEECH_TEXT + 50)).length, MAX_SPEECH_TEXT)
  const emoji = 'a'.repeat(MAX_SPEECH_TEXT - 1) + '😀tail'
  assert.equal(speechText(emoji), 'a'.repeat(MAX_SPEECH_TEXT - 1))
})

class FakeAudio implements AudioLike {
  playing = false
  paused = false
  onended: ((event: Event) => unknown) | null = null
  onerror: ((event: Event | string) => unknown) | null = null
  readonly url: string
  readonly refuse: boolean
  constructor(url: string, refuse = false) { this.url = url; this.refuse = refuse }
  async play() { if (this.refuse) throw new Error('NotAllowedError'); this.playing = true }
  pause() { this.paused = true; this.playing = false }
  end() { this.playing = false; this.onended?.(new Event('ended')) }
}

function player(options: { answer?: (call: Call) => Response | Promise<Response>; refusePlay?: boolean } = {}) {
  const audios: FakeAudio[] = []
  const revoked: string[] = []
  const states: Playback[] = []
  let made = 0
  const { fetch, calls } = fetchAnswering(options.answer ?? (() => new Response(new Uint8Array([0x49, 0x44, 0x33]), { status: 200, headers: { 'Content-Type': 'audio/mpeg' } })))
  const deps: SpeechDeps = {
    fetch,
    createAudio: url => { const audio = new FakeAudio(url, options.refusePlay); audios.push(audio); return audio },
    createUrl: () => `blob:${++made}`,
    revokeUrl: url => { revoked.push(url) },
  }
  const speech = new SpeechPlayer(deps, state => states.push(state))
  return { speech, audios, revoked, states, calls }
}

const settle = () => new Promise(resolve => setTimeout(resolve, 0))

test('Listen fetches the reply as audio and plays it; it ending lets the audio go', async () => {
  const { speech, audios, revoked, states, calls } = player()
  speech.toggle('e1', '**Done.**')
  assert.deepEqual(speech.current, { key: 'e1', phase: 'loading', failedKey: null })
  await settle()

  assert.equal(calls[0].url, SYNTHESIZE_PATH)
  assert.equal(calls[0].init?.method, 'POST')
  assert.deepEqual(JSON.parse(calls[0].init?.body as string), { text: '**Done.**' })
  assert.deepEqual(speech.current, { key: 'e1', phase: 'playing', failedKey: null })
  assert.equal(audios[0].playing, true)

  audios[0].end()
  assert.deepEqual(speech.current, IDLE)
  assert.deepEqual(revoked, ['blob:1'])
  assert.deepEqual(states.map(s => s.phase), ['loading', 'playing', 'idle'])
})

test('pressing the reply being read stops it and lets its audio go', async () => {
  const { speech, audios, revoked } = player()
  speech.toggle('e1', 'one')
  await settle()
  speech.toggle('e1', 'one')

  assert.deepEqual(speech.current, IDLE)
  assert.equal(audios[0].paused, true)
  assert.deepEqual(revoked, ['blob:1'])
})

test('starting another reply stops the first', async () => {
  const { speech, audios, revoked } = player()
  speech.toggle('e1', 'one')
  await settle()
  speech.toggle('e2', 'two')
  assert.equal(audios[0].paused, true)
  assert.deepEqual(revoked, ['blob:1'])
  await settle()

  assert.deepEqual(speech.current, { key: 'e2', phase: 'playing', failedKey: null })
  assert.equal(audios.length, 2)
  // The first one's late end changes nothing.
  audios[0].onended?.(new Event('ended'))
  assert.equal(speech.current.key, 'e2')
})

test('a reply stopped while it loads is never played', async () => {
  let release: (response: Response) => void = () => {}
  const { speech, audios } = player({ answer: () => new Promise<Response>(resolve => { release = resolve }) })
  speech.toggle('e1', 'one')
  await settle()
  speech.stop()
  release(new Response(new Uint8Array([1]), { status: 200 }))
  await settle()

  assert.deepEqual(speech.current, IDLE)
  assert.equal(audios.length, 0)
})

test('audio that could not be had or played marks that reply as failed', async () => {
  const refused = player({ answer: () => json(502, { code: 'executor_error' }) })
  refused.speech.toggle('e1', 'one')
  await settle()
  assert.deepEqual(refused.speech.current, { key: null, phase: 'idle', failedKey: 'e1' })
  assert.equal(refused.audios.length, 0)

  const blocked = player({ refusePlay: true })
  blocked.speech.toggle('e2', 'two')
  await settle()
  assert.deepEqual(blocked.speech.current, { key: null, phase: 'idle', failedKey: 'e2' })
  assert.deepEqual(blocked.revoked, ['blob:1'])
})

test('closing the thread mid-reply stops it and lets its audio go', async () => {
  const { speech, audios, revoked } = player()
  speech.toggle('e1', 'one')
  await settle()
  speech.dispose()

  assert.equal(audios[0].paused, true)
  assert.deepEqual(revoked, ['blob:1'])
})
