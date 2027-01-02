// Keep the start-to-start limit across visibility changes and rapid reopens.
export function pollDelay(open: boolean, visible: boolean, busy: boolean, lastStart: number, now: number) {
  return open && visible && !busy ? Math.max(0, Math.ceil(lastStart + 500 - now)) : null
}

export function frameState(status: number, type: string | null, sequence: string | null) {
  if (status === 204) return 'Waiting for Mac sharing'
  return status === 200 && type === 'image/jpeg' && sequence && /^\d+$/.test(sequence)
    ? 'frame' : 'Mac unavailable'
}
