// Principal-scoped browser storage for chat drafts, dictation flags, last-opened agent, and seen
// positions. Keeps owner and member state separate when accounts switch in one browser.

export const LEGACY_LAST_AGENT_KEY = 'fleet.chat.lastAgent'
export const LEGACY_SEEN_KEY = 'fleet.chat.seen'
export const LEGACY_DRAFT_PREFIX = 'fleet.chat.draft.'
export const LEGACY_DICTATED_PREFIX = 'fleet.chat.dictated.'

export type ChatStorageLike = Pick<Storage, 'getItem' | 'setItem' | 'removeItem' | 'key' | 'length'> | null

export function scopedLastAgentKey(principalId: string): string {
  return `fleet.chat.${principalId}.lastAgent`
}

export function scopedSeenKey(principalId: string): string {
  return `fleet.chat.${principalId}.seen`
}

export function scopedDraftKey(principalId: string, agentName: string): string {
  return `fleet.chat.${principalId}.draft.${agentName}`
}

export function scopedDictatedKey(principalId: string, agentName: string): string {
  return `fleet.chat.${principalId}.dictated.${agentName}`
}

/**
 * Migrates legacy unscoped chat keys (`fleet.chat.*`) to `fleet.chat.owner.*` once, removing each
 * legacy key immediately after copying. Must only run for the `owner` principal; members never
 * inherit or touch legacy owner drafts.
 */
export function migrateLegacyOwnerChatStorage(storage: ChatStorageLike): void {
  if (!storage) return
  try {
    const keys: string[] = []
    for (let i = 0; i < storage.length; i++) {
      const k = storage.key(i)
      if (k !== null) keys.push(k)
    }

    const move = (from: string, to: string) => {
      const value = storage.getItem(from)
      if (value !== null) {
        if (storage.getItem(to) === null) storage.setItem(to, value)
        storage.removeItem(from)
      }
    }

    for (const k of keys) {
      if (k === LEGACY_LAST_AGENT_KEY) {
        move(k, scopedLastAgentKey('owner'))
      } else if (k === LEGACY_SEEN_KEY) {
        move(k, scopedSeenKey('owner'))
      } else if (k.startsWith(LEGACY_DRAFT_PREFIX)) {
        const agent = k.slice(LEGACY_DRAFT_PREFIX.length)
        if (agent) move(k, scopedDraftKey('owner', agent))
      } else if (k.startsWith(LEGACY_DICTATED_PREFIX)) {
        const agent = k.slice(LEGACY_DICTATED_PREFIX.length)
        if (agent) move(k, scopedDictatedKey('owner', agent))
      }
    }
  } catch { /* storage unavailable */ }
}

export function readScopedDraft(storage: Pick<Storage, 'getItem'> | null, principalId: string, agentName: string): string {
  try { return storage?.getItem(scopedDraftKey(principalId, agentName)) ?? '' } catch { return '' }
}

export function writeScopedDraft(
  storage: Pick<Storage, 'setItem' | 'removeItem'> | null, principalId: string, agentName: string, text: string,
): void {
  try {
    const key = scopedDraftKey(principalId, agentName)
    if (text === '') storage?.removeItem(key)
    else storage?.setItem(key, text)
  } catch { /* kept for this page only */ }
}

export function readScopedDictated(storage: Pick<Storage, 'getItem'> | null, principalId: string, agentName: string): boolean {
  try { return storage?.getItem(scopedDictatedKey(principalId, agentName)) === '1' } catch { return false }
}

export function writeScopedDictated(
  storage: Pick<Storage, 'setItem' | 'removeItem'> | null, principalId: string, agentName: string, dictated: boolean,
): void {
  try {
    const key = scopedDictatedKey(principalId, agentName)
    if (dictated) storage?.setItem(key, '1')
    else storage?.removeItem(key)
  } catch { /* kept for this page only */ }
}

export function readScopedLastAgent(storage: Pick<Storage, 'getItem'> | null, principalId: string): string {
  try { return storage?.getItem(scopedLastAgentKey(principalId)) ?? '' } catch { return '' }
}

export function writeScopedLastAgent(
  storage: Pick<Storage, 'setItem'> | null, principalId: string, agentName: string,
): void {
  try { storage?.setItem(scopedLastAgentKey(principalId), agentName) } catch { /* a convenience only */ }
}
