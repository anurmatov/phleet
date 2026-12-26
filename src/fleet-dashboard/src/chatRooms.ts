// Rooms (#877): one conversation with several people and several agents.
//
// What this page works out for itself about one: who a message is for, whose turn is whose, and
// what to say when the chat service refuses a change. Who is in a room and who may stop what is
// decided by the chat service; nothing here grants anything.
//
// Free of JSX and of `window`, so `node --test` can run it.

import { linesOf } from './chatTranscript.ts'
import { PROTOCOL, errorCode } from './chatProtocol.ts'
import type { RoomInfo, ThreadSummary } from './chatProtocol'
import type { Transcript, TurnCard } from './chatTranscript'

/** What the chat service allows in one room; the owner is one of the people. */
export const ROOM_LIMITS = { title: 120, people: 20, agents: 10 } as const

export type RoomThread = ThreadSummary & { room: RoomInfo }

/** The rooms among the person's threads, the one that moved last first. */
export function roomsOf(threads: Readonly<Record<string, ThreadSummary>>): RoomThread[] {
  return Object.values(threads)
    .filter((thread): thread is RoomThread => thread.room !== undefined)
    .sort((a, b) => (b.lastActivityAt ?? 0) - (a.lastActivityAt ?? 0) || a.room.title.localeCompare(b.room.title))
}

/** Composer placeholder: reminds the writer how to wake agents in a multi-agent room (#902). */
export function composerPlaceholder(displayName: string, room?: Pick<RoomInfo, 'agents'>): string {
  return room && room.agents.length >= 2
    ? `Message ${displayName} — @name or @all to wake agents`
    : `Message ${displayName}`
}

/** Who is in a room, in a line: `agent1, agent2 · 3 people`. */
export function roomParticipants(room: RoomInfo): string {
  const people = room.members.length === 1 ? '1 person' : `${room.members.length} people`
  return room.agents.length > 0 ? `${room.agents.join(', ')} · ${people}` : people
}

/** Why a room was not created, changed, closed or muted, in words. */
export function roomProblem(httpStatus: number, body: unknown): string {
  const code = errorCode(body)
  if (httpStatus === 0) return 'The chat service did not answer.'
  if (code === 'member_unavailable') return 'Someone you picked no longer has access. Take them out and try again.'
  if (code === 'agent_unavailable') return 'An agent you picked has chat turned off. Take it out, or turn its chat on first.'
  if (code === 'conversation_not_found') return 'This room is closed.'
  if (httpStatus === 404) return 'The chat service has no rooms yet. Upgrade it first.'
  if (httpStatus === 401) return 'This browser is signed out of chat. Reload the page to sign in.'
  if (httpStatus === 403) return 'Only the owner can do this.'
  if (httpStatus === 429 || httpStatus >= 500) return 'The chat service is not available just now. Try again in a moment.'
  return `The chat service refused this (${code || `HTTP ${httpStatus}`}).`
}

/** The body of a change to a room: only what changed, because a list replaces the whole list. */
export function roomChange(room: RoomInfo | null, next: Pick<RoomInfo, 'title' | 'agents' | 'members'>) {
  const same = (a: readonly string[], b: readonly string[]) => a.length === b.length && a.every(name => b.includes(name))
  return {
    protocol: PROTOCOL,
    ...(room?.title === next.title ? {} : { title: next.title }),
    ...(room && same(room.members, next.members) ? {} : { memberIds: next.members }),
    ...(room && same(room.agents, next.agents) ? {} : { agentNames: next.agents }),
  }
}

// ── who a message is for ────────────────────────────────────────────────────

/** The `@name` being typed right before the caret: where its `@` is, and the part typed so far. */
export function mentionAt(text: string, caret: number): { at: number; typed: string } | null {
  const found = /(?:^|[^A-Za-z0-9_.+/@-])@([A-Za-z0-9_-]*)$/.exec(text.slice(0, Math.max(0, caret)))
  return found ? { at: caret - found[1].length - 1, typed: found[1] } : null
}

/** The room's agents a mention can still become; none once it can only be the one it names. */
export function mentionMatches(typed: string, agents: readonly string[]): string[] {
  const matches = agents.filter(agent => agent.toLowerCase().startsWith(typed.toLowerCase()))
  return matches.length === 1 && matches[0].length === typed.length ? [] : matches
}

/**
 * The agents a message was for, by the chat service's own rule (RoomRouting.cs): those it names with
 * `@name` or `@all` outside code; else the agent whose message it answers; else the room's only agent.
 */
export function addressees(text: string, agents: readonly string[], answers: string | null): string[] {
  const words = text
    .replace(/^ {0,3}(`{3,}|~{3,})[\s\S]*?(?:^ {0,3}\1[`~]*[ \t\r]*$|(?![\s\S]))/gm, ' ')
    .replace(/(?<!`)(`+)(?!`)[\s\S]+?(?<!`)\1(?!`)/g, ' ')
  const named = new Set<string>()
  for (const [, word] of words.matchAll(/(?<![A-Za-z0-9_.+/@-])@([A-Za-z0-9_-]+)(?![A-Za-z0-9_@-])/g)) {
    if (word.replace(/[-_]+$/, '').toLowerCase() === 'all') return [...new Set(agents)]
    // A name may itself end in - or _, and so may the words around it: "@agent1- look".
    for (let name = word; name !== ''; name = name.slice(0, -1)) {
      const agent = agents.find(a => a === name) ?? agents.find(a => a.toLowerCase() === name.toLowerCase())
      if (agent) { named.add(agent); break }
      if (!/[-_]$/.test(name)) break
    }
  }
  if (named.size > 0) return [...named]
  if (answers !== null && agents.includes(answers)) return [answers]
  return agents.length === 1 ? [agents[0]] : []
}

/**
 * Whether to offer Stop on a running turn. The owner stops any. A member stops a turn that answers
 * nobody but them, and the events do not say whom a turn answers. So each message in it is taken to
 * be the last one that was for that agent before the agent first mentioned it. What cannot be told is
 * offered: the chat service checks every Stop itself.
 */
export function mayStop(transcript: Transcript, turn: TurnCard, room: RoomInfo, principalId: string, isOwner: boolean): boolean {
  const lane = turn.agent && transcript.agents.get(turn.agent.id)
  if (!lane || !turn.submissionId) return false
  if (isOwner) return true

  const lines = linesOf(transcript).reverse()
  const agentOf = (key: string | undefined) => {
    const from = lines.find(line => line.key === key)?.from
    return from?.kind === 'agent' ? from.id : null
  }
  const answered = [turn.submissionId, ...(lane.attached[turn.submissionId] ?? []), ...lane.attachedToUnknown]
  return answered.every(submissionId => {
    const asked = lines.find(line => line.type === 'you' && line.seq < (lane.firstSeen[submissionId] ?? 0)
      && addressees(line.text, room.agents, agentOf(line.replyTo)).includes(lane.agent!.id))
    return !asked?.from || asked.from.id === principalId
  })
}
