import { createContext, useContext, useEffect, useState, useCallback, useRef, type ReactNode } from 'react'
import { apiGet } from '../utils'
import type { MemoryDoc } from '../types'

type MemoryPreview = Pick<MemoryDoc, 'title' | 'project' | 'type'> & { snippet: string }

function toPreview({ title, project, type, content }: MemoryDoc): MemoryPreview {
  const snippet = content.replace(/^---[ \t]*\r?\n[\s\S]*?\r?\n---[ \t]*(?:\r?\n|$)/, '')
    .slice(0, 4096)
    .replace(/!?(?:\[([^\]\n]*)\]\([^\n)]*\))/g, '$1')
    .replace(/<[^>\n]*>/g, '')
    .split(/\r?\n/)
    .map(line => line.replace(/^\s*(?:#{1,6}\s+|>\s*|[-*+]\s+|\d+\.\s+)/, '')
      .replace(/[`*_~]/g, '').trim())
    .filter(Boolean).slice(0, 4).join('\n')
  return { title, project, type, snippet: snippet.length > 240 ? snippet.slice(0, 239) + '…' : snippet }
}

interface MemoryIdCacheContextValue {
  /** Full UUIDs of all known memories. Empty set on load failure. */
  ids: Set<string>
  /** Refresh the cache (called after edit/delete mutations). */
  refresh: () => void
  getPreview: (id: string) => Promise<MemoryPreview | null>
}

const MemoryIdCacheContext = createContext<MemoryIdCacheContextValue>({
  ids: new Set(),
  refresh: () => {},
  getPreview: async () => null,
})

export function MemoryIdCacheProvider({ children }: { children: ReactNode }) {
  const previews = useRef(new Map<string, Promise<MemoryPreview | null>>())
  const [ids, setIds] = useState<Set<string>>(new Set())

  const load = useCallback(async (attempt = 0) => {
    try {
      const list = await apiGet<string[]>('/api/memory/ids')
      setIds(new Set(list.map(id => id.toLowerCase())))
    } catch {
      if (attempt === 0) {
        // One retry after 5s, then treat cache as empty (per spec)
        setTimeout(() => load(1), 5000)
      } else {
        console.warn('[MemoryIdCache] Failed to load memory IDs — memory links disabled')
      }
    }
  }, [])

  useEffect(() => { load() }, [load])

  const getPreview = useCallback((id: string) => {
    const cache = previews.current
    const existing = cache.get(id)
    if (existing) return existing
    const request: Promise<MemoryPreview | null> = apiGet<MemoryDoc>(`/api/memory/${encodeURIComponent(id)}`)
      .then(doc => cache.get(id) === request ? toPreview(doc) : null)
      .catch(() => {
        if (cache.get(id) === request) cache.delete(id)
        return null
      })
    cache.set(id, request)
    return request
  }, [])

  const refresh = useCallback(() => {
    previews.current.clear()
    void load()
  }, [load])

  return (
    <MemoryIdCacheContext.Provider value={{ ids, refresh, getPreview }}>
      {children}
    </MemoryIdCacheContext.Provider>
  )
}

export function useMemoryIdCache() {
  return useContext(MemoryIdCacheContext)
}
