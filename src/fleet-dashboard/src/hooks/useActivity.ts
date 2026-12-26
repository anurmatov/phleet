import { useEffect, useMemo, useState, useSyncExternalStore } from 'react'
import { ActivityFeed, type ActivityDeps, type ActivityFilter, type ActivityLayout, type ActivityState } from '../activityFeed'
import { apiGet } from '../utils'

const browser: ActivityDeps = {
  get: apiGet,
  openSocket: handlers => {
    const proto = location.protocol === 'https:' ? 'wss' : 'ws'
    const ws = new WebSocket(`${proto}://${location.host}/ws/activity`)
    ws.onopen = () => handlers.open()
    ws.onmessage = event => handlers.message(event.data as string)
    ws.onclose = () => handlers.close()
    return () => {
      ws.onopen = ws.onmessage = ws.onclose = null
      ws.close()
    }
  },
  schedule: (fn, ms) => {
    const timer = setTimeout(fn, ms)
    return () => clearTimeout(timer)
  },
  now: Date.now,
  random: Math.random,
}

export interface Activity {
  state: ActivityState
  toggle: (id: number) => void
  loadMore: () => Promise<void>
  trim: () => void
}

/** The activity feed under one filter, read and followed for as long as the calling page is shown. */
export function useActivity(filter: ActivityFilter, agent: string, layout: ActivityLayout): Activity {
  const feed = useMemo(() => new ActivityFeed({ filter, agent }, browser, layout), [filter, agent, layout])
  useEffect(() => {
    feed.open()
    return () => feed.close()
  }, [feed])
  const state = useSyncExternalStore(feed.subscribe, feed.snapshot)
  // Who is at work does not depend on the filter, so it stays while the feed is read under another one.
  const [working, setWorking] = useState(state.working)
  if (!state.loading && working !== state.working) setWorking(state.working)
  return { state: { ...state, working }, toggle: feed.toggle, loadMore: feed.loadMore, trim: feed.trim }
}
