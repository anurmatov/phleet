import { useEffect, useSyncExternalStore } from 'react'
import { ChatActivityStore, seenKeyFor, type ChatActivity } from '../chatActivity'
import { apiFetch } from '../utils'

let store: ChatActivityStore | null = null
let activePrincipal = 'owner'

function storage(): Storage | null {
  try { return window.localStorage } catch { return null }
}

/** Discard cached chat activity and re-scope to a different principal (or sign-out). */
export function resetChatActivity(principalId: string): void {
  activePrincipal = principalId || 'owner'
  store = new ChatActivityStore({ fetch: apiFetch, storage: storage(), principalId: activePrincipal })
}

/** The page's one record of which chat threads moved on for the active principal. */
export function chatActivity(principalId?: string): ChatActivityStore {
  const next = principalId || activePrincipal
  if (!store || next !== activePrincipal) {
    activePrincipal = next
    store = new ChatActivityStore({ fetch: apiFetch, storage: storage(), principalId: activePrincipal })
  }
  return store
}

/** Which threads have moved on, re-rendering the caller when that changes. */
export function useChatActivity(principalId?: string): ChatActivity {
  const activity = chatActivity(principalId)
  return useSyncExternalStore(activity.subscribe, activity.snapshot)
}

/** How often the list of threads is read again while the page is in front. */
const REFRESH_MS = 60_000

/**
 * Keeps the record fresh while the page is open: read now, again every minute while the page is
 * visible, and when it comes back to the front. Also follows another tab marking a thread read.
 * Mounted once, by the app.
 */
export function useChatActivityRefresh(principalId = 'owner'): void {
  useEffect(() => {
    const activity = chatActivity(principalId)
    const seenKey = seenKeyFor(principalId)
    const refresh = () => {
      // A deployment without chat is asked once, not every minute.
      if (document.visibilityState === 'visible' && activity.snapshot().available !== false) void activity.refresh()
    }
    void activity.refresh()
    const timer = window.setInterval(refresh, REFRESH_MS)
    const onStorage = (event: StorageEvent) => { if (event.key === seenKey) activity.reloadSeen() }
    document.addEventListener('visibilitychange', refresh)
    window.addEventListener('storage', onStorage)
    return () => {
      window.clearInterval(timer)
      document.removeEventListener('visibilitychange', refresh)
      window.removeEventListener('storage', onStorage)
    }
  }, [principalId])
}
