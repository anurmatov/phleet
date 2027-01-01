import type { Page, WebSocketRoute } from '@playwright/test'

// A substituted chat service (Fleet.Comms as the page reaches it under /v1/) and the
// orchestrator's list of who can be chatted with. Installed after FakeFleet, whose own /v1/ answer
// is "no such route". Only what the page uses is here.

const PROTOCOL = 'fleet.conversation.v1'

export interface ChatCall { method: string; path: string; body: unknown; headers: Record<string, string>; search: string }

/** A four-pixel-square PNG: what every file in this chat service turns out to be. */
export const PIXEL = Buffer.from(
  'iVBORw0KGgoAAAANSUhEUgAAAAQAAAAECAIAAAAmkwkpAAAAEElEQVR42mOwO98HRwzEcQCXMhmxeFRE8wAAAABJRU5ErkJggg==',
  'base64',
)

/** A room (#877) as the chat service keeps it. */
export interface FakeRoom {
  title: string; agents: string[]; members: string[]; muted: boolean
  /** Who has a picture (#878). */
  participants?: Array<{ kind: string; id: string; avatarVersion?: string }>
}

export class FakeChat {
  /** By conversation id. A room's events are in `events` under the same id. */
  rooms: Record<string, FakeRoom> = {}
  /** Who is at the page: the writer of what it sends to a room. */
  me = { id: 'owner', name: 'Owner' }
  /** Answers the next change of a room with this refusal instead. */
  roomRefusal: { status: number; code: string } | null = null
  agents: Array<{ agentName: string; displayName: string; replySupported?: boolean; avatarVersion?: string }> = [{ agentName: 'alpha', displayName: 'Alpha', replySupported: true }, { agentName: 'beta', displayName: 'Beta', replySupported: true }]
  /** By conversation id (`c-<agent>`), in seq order. */
  events: Record<string, Array<Record<string, unknown>>> = {}
  calls: ChatCall[] = []
  /** Whether the chat service has the file routes. */
  filesOn = true
  /** The speech routes the chat service has (#827), and what dictation hears. */
  speech = { stt: false, tts: false }
  heard = 'dictated words'
  speechFails = false
  /** While set, a window read (#833) waits for it: a slow answer, released by the test. */
  aroundGate: Promise<void> | null = null
  /** While set, a further page of search matches (#833) waits for it. */
  searchGate: Promise<void> | null = null
  /** Answers the next change of a reaction (#878) with this refusal instead. */
  reactionRefusal: { status: number; code: string } | null = null
  /** While set, opening a conversation waits for it. */
  openGate: Promise<void> | null = null
  /** Answers the next forward (#996) with this refusal instead; with `sent`, after it was sent all the same. */
  forwardRefusal: { status: number; code: string; sent?: boolean } | null = null
  private forwarded = new Set<string>()
  /** While set, a deletion (#986) waits for it. */
  deleteGate: Promise<void> | null = null
  /** File downloads that never answer, so a player is looked at before it can fail to play (#847). */
  heldFiles = new Set<string>()
  /** File downloads the chat service no longer has: `410`. */
  goneFiles = new Set<string>()
  private sockets: Record<string, WebSocketRoute> = {}
  private uploads: Record<string, { kind: string; contentType: string; byteSize: number; fileName: string }> = {}
  private reserved = 0

  writes(method: string, match: RegExp): ChatCall[] {
    return this.calls.filter(c => c.method === method && match.test(c.path))
  }

  /** Appends an event to a conversation and, when the page is attached to it, streams it. */
  push(agent: string, kind: string, submissionId: string, payload: Record<string, unknown> = {}, emittedAt = new Date().toISOString()) {
    return this.append(`c-${agent}`, kind, submissionId, payload, emittedAt)
  }

  /** The same in a room, where every event says who wrote it: an agent by its name, or a person. */
  pushRoom(id: string, by: string | { id: string; name: string }, kind: string, submissionId: string, payload: Record<string, unknown> = {}) {
    const actor = typeof by === 'string' ? { kind: 'agent', id: by, name: by } : { kind: 'user', ...by }
    return this.append(id, kind, submissionId, payload, new Date().toISOString(), actor)
  }

  /** Someone puts an emoji on the message with this event id, or takes it off (#878). No event when nothing changes. */
  react(id: string, eventId: string, emoji: string, action: 'add' | 'remove', actor: { kind: 'user' | 'agent'; id: string; name: string }) {
    const has = (this.reactionsOf(id)[eventId] ?? []).some(r => r.emoji === emoji && r.actors.some(a => a.kind === actor.kind && a.id === actor.id))
    if (has !== (action === 'add')) this.append(id, 'reaction.updated', '', { targetEventId: eventId, emoji, action, actor }, new Date().toISOString())
  }

  /** What is on the messages of a conversation now, by event id: only those with something on them. */
  private reactionsOf(id: string) {
    const on: Record<string, Array<{ emoji: string; actors: Array<{ kind: string; id: string; name: string }> }>> = {}
    for (const event of this.events[id] ?? []) {
      if (event.kind !== 'reaction.updated') continue
      const { targetEventId, emoji, action, actor } = event.payload as { targetEventId: string; emoji: string; action: string; actor: { kind: string; id: string; name: string } }
      const list = (on[targetEventId] ??= [])
      const chip = list.find(r => r.emoji === emoji) ?? { emoji, actors: [] }
      if (!list.includes(chip)) list.push(chip)
      chip.actors = chip.actors.filter(a => a.kind !== actor.kind || a.id !== actor.id)
      if (action === 'add') chip.actors.push(actor)
      on[targetEventId] = list.filter(r => r.actors.length > 0)
      if (on[targetEventId].length === 0) delete on[targetEventId]
    }
    return on
  }

  /** The connection drops, as it does when the network goes: the page reconnects by itself. */
  async disconnect(id: string) {
    const socket = this.sockets[id]
    delete this.sockets[id]
    await socket?.close({ code: 1001 })
  }

  /** Closes a room, or takes the person at the page out of it. */
  async dropRoom(id: string) {
    delete this.rooms[id]
    await this.sockets[id]?.close({ code: 4403 })
  }

  /**
   * A message is deleted (#986) as the chat service does it: its seq stays empty, the end of a turn
   * stays without its words, and the news of it comes after everything.
   */
  remove(id: string, eventId: string) {
    const { seq, kind } = this.events[id].find(e => e.eventId === eventId)!
    this.events[id] = this.events[id].flatMap(e => {
      if ((e.payload as { targetEventId?: string }).targetEventId === eventId) return []
      if (e.eventId !== eventId) return e
      return kind === 'turn.final' ? { ...e, eventId: `${id}-end${seq as number}`, payload: { text: '', completion: 'idle', reactionOnly: true } } : []
    })
    this.append(id, 'event.deleted', '', { conversationId: id, eventId, seq }, new Date().toISOString())
  }

  /** The seq of the newest event of a conversation. A deleted message leaves a hole, so not how many there are. */
  private lastSeq(id: string): number {
    return Number(this.events[id]?.[this.events[id].length - 1]?.seq ?? 0)
  }

  private append(id: string, kind: string, submissionId: string, payload: Record<string, unknown>, emittedAt: string, actor?: unknown) {
    const list = (this.events[id] ??= [])
    const seq = this.lastSeq(id) + 1
    const event = {
      protocol: PROTOCOL, eventId: `${id}-e${seq}`, seq, emittedAt, kind,
      identity: { principalId: 'owner', role: 'owner', channelId: 'client', conversationId: id, submissionId, attempt: 1 },
      payload,
      ...(actor ? { actor } : {}),
    }
    list.push(event)
    this.sockets[id]?.send(JSON.stringify(event))
    return seq
  }

  private listed(id: string): Record<string, unknown> {
    const list = this.events[id] ?? []
    return {
      conversationId: id, agent: '', externalRef: id, nextSeq: this.lastSeq(id) + 1, retainedFloorSeq: 1,
      lastActivityAt: (list[list.length - 1]?.emittedAt as string | undefined) ?? new Date().toISOString(),
      kind: 'room', ...this.rooms[id],
    }
  }

  async install(page: Page) {
    await page.route('**/api/chat/agents', route => route.fulfill({ json: { available: true, agents: this.agents } }))
    await page.routeWebSocket(/\/v1\/conversations\/[^/]+\/stream/, ws => {
      const url = new URL(ws.url())
      const id = url.pathname.split('/')[3]
      this.sockets[id] = ws
      ws.send(JSON.stringify({ protocol: PROTOCOL, kind: 'hello', conversationId: id }))
      // As the real stream does: what was appended since the page's catch-up read comes first.
      const after = Number(url.searchParams.get('afterSeq'))
      for (const event of this.events[id] ?? []) if (Number(event.seq) > after) ws.send(JSON.stringify(event))
    })
    await page.route('**/v1/**', async route => {
      const request = route.request()
      const url = new URL(request.url())
      const method = request.method()
      const path = decodeURIComponent(url.pathname)
      let body: unknown
      try { body = request.postDataJSON() } catch { body = request.postDataBuffer()?.length ?? null }
      this.calls.push({ method, path, body, headers: request.headers(), search: url.search })

      const json = (status: number, value: Record<string, unknown>) => route.fulfill({ status, json: { protocol: PROTOCOL, ...value } })

      if (method === 'GET' && path === '/v1/session') {
        return json(200, { principalId: 'owner', limits: { inboundTextBytes: 32768, catchUpLimitDefault: 200, catchUpLimitMax: 1000 }, speech: this.speech })
      }
      if (method === 'POST' && path === '/v1/speech/transcribe') {
        if (!this.speech.stt) return route.fulfill({ status: 404, body: '' })
        return this.speechFails ? json(502, { code: 'executor_error' }) : json(200, { text: this.heard })
      }
      if (method === 'POST' && path === '/v1/speech/synthesize') {
        if (!this.speech.tts) return route.fulfill({ status: 404, body: '' })
        if (this.speechFails) return json(502, { code: 'executor_error' })
        return route.fulfill({ status: 200, contentType: 'audio/mpeg', headers: { 'Cache-Control': 'no-store' }, body: Buffer.from('ID3fake') })
      }
      if (method === 'GET' && path === '/v1/conversations') {
        return json(200, {
          conversations: Object.entries(this.events).filter(([id]) => id.startsWith('c-')).map(([conversationId, list]): Record<string, unknown> => {
            // The newest thing someone said, as the chat service finds it: not progress, not a notice.
            const said = [...list].reverse().find(e => ['submission.text', 'turn.final', 'turn.message'].includes(e.kind as string))
            return {
              conversationId, agent: conversationId.slice(2), externalRef: 'main', nextSeq: this.lastSeq(conversationId) + 1, retainedFloorSeq: 1,
              lastActivityAt: (list[list.length - 1]?.emittedAt as string | undefined) ?? new Date().toISOString(),
              ...(said ? { lastMessage: { from: said.kind === 'submission.text' ? 'user' : 'agent', text: (said.payload as { text: string }).text } } : {}),
            }
          }).concat(Object.keys(this.rooms).map(id => this.listed(id))),
        })
      }
      const roomPath = path.match(/^\/v1\/rooms(?:\/([^/]+))?(\/mute)?$/)
      if (roomPath) {
        const wanted = body as { title?: string; memberIds?: string[]; agentNames?: string[]; muted?: boolean } | null
        const refusal = this.roomRefusal
        this.roomRefusal = null
        if (refusal) return json(refusal.status, { code: refusal.code })
        const id = roomPath[1] ?? `R${Object.keys(this.rooms).length + 1}`
        const held = this.rooms[id]
        if (method !== 'POST' && !held) return json(404, { code: 'conversation_not_found' })
        if (roomPath[2]) { held.muted = wanted?.muted === true; return route.fulfill({ status: 204 }) }
        if (method === 'DELETE') { await this.dropRoom(id); return route.fulfill({ status: 204 }) }
        this.rooms[id] = {
          title: wanted?.title ?? held.title, agents: wanted?.agentNames ?? held.agents, members: wanted?.memberIds ?? held.members,
          muted: held?.muted ?? false,
        }
        return json(method === 'POST' ? 201 : 200, { room: this.listed(id) })
      }
      if (method === 'POST' && path === '/v1/conversations') {
        if (this.openGate) await this.openGate
        const agent = (body as { agent: string }).agent
        this.events[`c-${agent}`] ??= []
        return json(200, { conversationId: `c-${agent}`, agent, nextSeq: this.lastSeq(`c-${agent}`) + 1, retainedFloorSeq: 1 })
      }
      let m = path.match(/^\/v1\/conversations\/([^/]+)\/events$/)
      if (method === 'GET' && m) {
        if (!m[1].startsWith('c-') && !this.rooms[m[1]]) return json(404, { code: 'conversation_not_found' })
        const list = this.events[m[1]] ?? []
        const page = (value: Record<string, unknown>) => json(200, { ...value, reactions: this.reactionsOf(m![1]), reactionsAsOfSeq: this.lastSeq(m![1]) })
        // A window around one seq (#833) or event (#978): half the limit below it, the rest from it.
        const aroundEventId = url.searchParams.get('aroundEventId')
        if (aroundEventId !== null || url.searchParams.has('aroundSeq')) {
          if (this.aroundGate) await this.aroundGate
          const named = list.find(e => e.eventId === aroundEventId)
          if (aroundEventId !== null && !named) return json(404, { code: 'event_not_found' })
          const around = Number(named?.seq ?? url.searchParams.get('aroundSeq'))
          const limit = Number(url.searchParams.get('limit') ?? 200)
          const below = list.filter(e => (e.seq as number) < around)
          const from = list.filter(e => (e.seq as number) >= around)
          const older = below.slice(below.length - Math.min(below.length, Math.floor(limit / 2)))
          const newer = from.slice(0, limit - Math.floor(limit / 2))
          const window = [...older, ...newer]
          return page({
            events: window, nextAfterSeq: window.length ? window[window.length - 1].seq as number : around - 1,
            hasMore: from.length > newer.length, hasOlder: below.length > older.length, hasNewer: from.length > newer.length,
          })
        }
        // Backwards (#832): the newest page below beforeSeq, oldest first.
        if (url.searchParams.has('beforeSeq')) {
          const before = Number(url.searchParams.get('beforeSeq'))
          const below = list.filter(e => (e.seq as number) < before)
          const events = below.slice(-Number(url.searchParams.get('limit') ?? 200))
          return page({ events, nextAfterSeq: before - 1, hasMore: below.length > events.length })
        }
        const after = Number(url.searchParams.get('afterSeq'))
        const rest = list.filter(e => (e.seq as number) > after)
        const events = rest.slice(0, Number(url.searchParams.get('limit') ?? rest.length))
        return page({ events, nextAfterSeq: 0, hasMore: rest.length > events.length })
      }
      m = path.match(/^\/v1\/conversations\/([^/]+)\/events\/([^/]+)\/reactions$/)
      if ((method === 'PUT' || method === 'DELETE') && m) {
        const refusal = this.reactionRefusal
        this.reactionRefusal = null
        if (refusal) return json(refusal.status, { code: refusal.code })
        const emoji = method === 'PUT' ? (body as { emoji: string }).emoji : url.searchParams.get('emoji')!
        this.react(m[1], m[2], emoji, method === 'PUT' ? 'add' : 'remove', { kind: 'user', ...this.me })
        return json(200, { eventId: m[2], reactions: this.reactionsOf(m[1])[m[2]] ?? [], reactionsAsOfSeq: this.lastSeq(m[1]) })
      }
      // Deleting a message (#986): the owner anyone's, everyone else their own.
      m = path.match(/^\/v1\/conversations\/([^/]+)\/events\/([^/]+)$/)
      if (method === 'DELETE' && m) {
        if (this.deleteGate) await this.deleteGate
        const message = this.events[m[1]]?.find(e => e.eventId === m![2])
        if (!message) return json(404, { code: 'event_not_found' })
        if (this.me.id !== 'owner' && (message.actor as { id: string }).id !== this.me.id) return json(403, { code: 'unauthorized' })
        this.remove(m[1], m[2])
        return route.fulfill({ status: 204 })
      }
      // Search (#833), as the chat service matches: the message kinds, case-insensitive, newest first.
      m = path.match(/^\/v1\/conversations\/([^/]+)\/search$/)
      if (method === 'GET' && m) {
        if (this.searchGate && url.searchParams.has('beforeSeq')) await this.searchGate
        const q = (url.searchParams.get('q') ?? '').trim().toLowerCase()
        const before = Number(url.searchParams.get('beforeSeq') ?? Number.MAX_SAFE_INTEGER)
        const limit = Number(url.searchParams.get('limit') ?? 20)
        const found = (this.events[m[1]] ?? [])
          .filter(e => ['submission.text', 'turn.final', 'turn.message'].includes(e.kind as string) && (e.seq as number) < before)
          .filter(e => String((e.payload as { text?: string }).text ?? '').toLowerCase().includes(q))
          .reverse()
        const page = found.slice(0, limit)
        return json(200, {
          matches: page.map(e => ({ seq: e.seq, eventId: e.eventId, kind: e.kind, emittedAt: e.emittedAt, snippet: (e.payload as { text: string }).text })),
          hasMore: found.length > page.length,
        })
      }
      m = path.match(/^\/v1\/conversations\/([^/]+)\/submissions$/)
      if (method === 'POST' && m) {
        const sent = body as { submissionId: string; text: string; replyToEventId?: string; attachments?: Array<{ attachmentId: string }> }
        const attachments = (sent.attachments ?? []).map(a => ({ attachmentId: a.attachmentId, ...this.uploads[a.attachmentId] }))
        const payload = {
          text: sent.text, ...(attachments.length ? { attachments } : {}), ...(sent.replyToEventId ? { replyToEventId: sent.replyToEventId } : {}),
        }
        // In a room the event carries an id of the service's own, never the sender's.
        const seq = this.rooms[m[1]]
          ? this.pushRoom(m[1], this.me, 'submission.text', `msg-${this.lastSeq(m[1]) + 1}`, payload)
          : this.append(m[1], 'submission.text', sent.submissionId, payload, new Date().toISOString())
        return json(201, { submissionId: sent.submissionId, acceptedSeq: seq })
      }
      // Forwarding (#996): the words and files of one message, as a message of this conversation. Once per id.
      m = path.match(/^\/v1\/conversations\/([^/]+)\/forwards$/)
      if (method === 'POST' && m) {
        const refusal = this.forwardRefusal
        this.forwardRefusal = null
        const wanted = body as { submissionId: string; sourceConversationId: string; sourceEventId: string; note?: string }
        const source = this.events[wanted.sourceConversationId]?.find(e => e.eventId === wanted.sourceEventId)
        if (!source) return json(404, { code: 'event_not_found' })
        if ((!refusal || refusal.sent) && !this.forwarded.has(wanted.submissionId)) {
          this.forwarded.add(wanted.submissionId)
          const { text, attachments, forwarded } = source.payload as { text: string; attachments?: unknown[]; forwarded?: { fromKind: string; fromName: string; note?: string } }
          const words = forwarded?.note ? text.slice(forwarded.note.length + 2) : text
          const fromUser = source.kind === 'submission.text'
          const payload = {
            text: [wanted.note, words].filter(Boolean).join('\n\n'), ...(attachments ? { attachments } : {}),
            forwarded: {
              ...(forwarded ?? {
                fromKind: fromUser ? 'user' : 'agent',
                fromName: (source.actor as { name: string } | undefined)?.name ?? (fromUser ? this.me.name : wanted.sourceConversationId.slice(2)),
              }), note: wanted.note,
            },
          }
          if (this.rooms[m[1]]) this.pushRoom(m[1], this.me, 'submission.text', `msg-${this.lastSeq(m[1]) + 1}`, payload)
          else this.append(m[1], 'submission.text', wanted.submissionId, payload, new Date().toISOString())
        }
        if (refusal) return json(refusal.status, { code: refusal.code })
        return json(201, { submissionId: wanted.submissionId, acceptedSeq: this.lastSeq(m[1]) })
      }
      m = path.match(/^\/v1\/conversations\/([^/]+):cancel$/)
      if (method === 'POST' && m) return json(200, {})
      m = path.match(/^\/v1\/conversations\/[^/]+\/attachments$/)
      if (method === 'POST' && m) {
        if (!this.filesOn) return route.fulfill({ status: 404, body: '' })
        const wanted = body as { kind: string; contentType: string; byteSize: number; fileName: string }
        const attachmentId = `att-${++this.reserved}`
        // As the chat service records them: a picture keeps its type, a file never keeps the one it claimed.
        this.uploads[attachmentId] = wanted.kind === 'file'
          ? { kind: 'other', contentType: 'application/octet-stream', byteSize: wanted.byteSize, fileName: wanted.fileName }
          : { kind: 'image', contentType: wanted.contentType, byteSize: wanted.byteSize, fileName: wanted.fileName }
        return json(201, { attachmentId, uploadUrl: `/v1/attachments/${attachmentId}/content`, uploadToken: `token-${attachmentId}`, maxBytes: 8388608 })
      }
      m = path.match(/^\/v1\/attachments\/([^/]+)\/content$/)
      if (method === 'PUT' && m) return json(201, { attachmentId: m[1], state: 'sealed' })
      if (method === 'GET' && m && this.goneFiles.has(m[1])) return json(410, { code: 'attachment_gone' })
      if (method === 'GET' && m && this.heldFiles.has(m[1])) return
      if (method === 'GET' && m) return route.fulfill({ status: 200, contentType: 'image/png', body: PIXEL })
      return json(404, { code: 'not_found' })
    })
  }
}
