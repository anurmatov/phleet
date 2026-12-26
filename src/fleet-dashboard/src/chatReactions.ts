// The emoji on each message of a thread (#878), held beside the transcript rather than in it: they
// change after the message was written, and one message can be on the page twice (the live end and
// a stretch jumped to).
//
// They arrive two ways that can overtake each other. A page of history says how the reactions of
// every message on it stood at one seq, a message without any included. A `reaction.updated` event
// says that one person put one emoji on, or took it off, at its own seq. So each message remembers
// the seq its page spoke for, and each reaction the seq of its last change: whatever is older than
// what is held changes nothing, in whatever order it lands.

import { readActor } from './chatProtocol.ts'
import type { Actor, CatchUpPage, Reaction, WireEvent } from './chatProtocol'

/** One actor's one emoji. A taken-off one is kept, so a page read before that cannot bring it back. */
interface Held {
  seq: number
  on: boolean
  emoji: string
  actor: Actor
}

interface MessageReactions {
  /** The seq a page last spoke for this message at; 0 when none has. */
  asOf: number
  /** By actor and emoji, in the order they were put on. */
  held: ReadonlyMap<string, Held>
  /** What is on the message now. */
  shown: readonly Reaction[]
}

/** By the message's event id. */
export type Reactions = ReadonlyMap<string, MessageReactions>

export const NO_REACTIONS: Reactions = new Map()
const NONE: readonly Reaction[] = []

/** The kinds that are messages, and so can carry reactions. */
const MESSAGE_KINDS: ReadonlySet<string> = new Set(['submission.text', 'turn.final', 'turn.message', 'turn.recovered_answer'])

/** What the picker offers. Any other emoji shows as a chip once someone has used it. */
export const QUICK_REACTIONS = ['👍', '❤️', '😂', '🎉', '👀', '🙏', '✅', '👎'] as const

const keyOf = (actor: Actor, emoji: string) => `${actor.kind}/${actor.id}/${emoji}`

/** The held reactions as chips: one per emoji, in the order each first appeared. */
function chips(held: ReadonlyMap<string, Held>): readonly Reaction[] {
  const byEmoji = new Map<string, Actor[]>()
  for (const { on, emoji, actor } of held.values()) {
    if (on) byEmoji.set(emoji, [...(byEmoji.get(emoji) ?? []), actor])
  }
  return byEmoji.size === 0 ? NONE : [...byEmoji].map(([emoji, actors]) => ({ emoji, actors }))
}

/** The reactions on one message, in the order they are shown. The same array until they change. */
export function reactionsOn(reactions: Reactions, eventId: string): readonly Reaction[] {
  return reactions.get(eventId)?.shown ?? NONE
}

/**
 * How one message's reactions stood at `asOfSeq`: all of them, so what is not named is not on it.
 * Only changes made after that seq outlive it.
 */
export function applySnapshot(reactions: Reactions, eventId: string, on: readonly Reaction[], asOfSeq: number): Reactions {
  const next = new Map(reactions)
  return snapshot(next, eventId, on, asOfSeq) ? next : reactions
}

/** The `reaction.updated` events among these. */
export function applyChanges(reactions: Reactions, events: readonly WireEvent[]): Reactions {
  if (!events.some(event => event.kind === 'reaction.updated')) return reactions
  const next = new Map(reactions)
  // Every one of them is applied, whatever the one before it did.
  return events.filter(event => change(next, event)).length > 0 ? next : reactions
}

/** A page of history: every message on it as it stood, then the changes the page itself carries. */
export function applyPage(reactions: Reactions, page: Pick<CatchUpPage, 'events' | 'reactions' | 'reactionsAsOfSeq'>): Reactions {
  const { reactionsAsOfSeq: asOfSeq } = page
  // Null from a chat service without reactions: nothing was said about any message.
  if (asOfSeq === null) return reactions
  const next = new Map(reactions)
  const messages = page.events.filter(event => MESSAGE_KINDS.has(event.kind)
    && snapshot(next, event.eventId, page.reactions.get(event.eventId) ?? NONE, asOfSeq))
  return applyChanges(messages.length > 0 ? next : reactions, page.events)
}

/** Into a map this module owns; whether it changed anything. */
function snapshot(into: Map<string, MessageReactions>, eventId: string, on: readonly Reaction[], asOfSeq: number): boolean {
  const before = into.get(eventId)
  if (before && asOfSeq <= before.asOf) return false
  const held = new Map<string, Held>()
  for (const { emoji, actors } of on) {
    for (const actor of actors) held.set(keyOf(actor, emoji), { seq: asOfSeq, on: true, emoji, actor })
  }
  for (const [key, later] of before?.held ?? []) if (later.seq > asOfSeq) held.set(key, later)
  into.set(eventId, { asOf: asOfSeq, held, shown: chips(held) })
  return true
}

/** The same for one event. */
function change(into: Map<string, MessageReactions>, event: WireEvent): boolean {
  const read = event.kind === 'reaction.updated' ? readChange(event) : null
  if (!read) return false
  const { eventId, ...entry } = read
  const before = into.get(eventId)
  const asOf = before?.asOf ?? 0
  const key = keyOf(entry.actor, entry.emoji)
  if (entry.seq <= Math.max(asOf, before?.held.get(key)?.seq ?? 0)) return false
  const held = new Map(before?.held)
  // Taken out first, so one put on again goes to the end, as the chat service lists it.
  held.delete(key)
  held.set(key, entry)
  into.set(eventId, { asOf, held, shown: chips(held) })
  return true
}

function readChange({ seq, payload }: WireEvent): (Held & { eventId: string }) | null {
  const { targetEventId, emoji, action } = payload
  const actor = readActor(payload.actor)
  if (typeof targetEventId !== 'string' || typeof emoji !== 'string' || !emoji || !actor) return null
  if (action !== 'add' && action !== 'remove') return null
  return { eventId: targetEventId, seq, on: action === 'add', emoji, actor }
}
