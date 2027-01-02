import { useEffect, useRef, useState } from 'react'
import { createPortal } from 'react-dom'
import { useSession } from '../context/SessionContext'
import { frameState, pollDelay } from '../macDisplay'
import { apiFetch, apiGet } from '../utils'
import Icon from './Icon'
import Modal from './Modal'

const title = 'Live Mac Display'
const waiting = 'Waiting for Mac sharing'

export default function MacDisplay() {
  const { session } = useSession()
  const owner = session.status === 'signed-in' && session.authRequired && session.role === 'owner' && session.kind === 'browser'
  const [enabled, setEnabled] = useState(false)
  const [open, setOpen] = useState(false)
  const [view, setView] = useState<string>(waiting)
  const lastStart = useRef(-Infinity)

  useEffect(() => {
    if (!owner) return
    const controller = new AbortController()
    apiGet<{ enabled: boolean }>('/api/mac-display', { signal: controller.signal, cache: 'no-store' })
      .then(result => setEnabled(result.enabled === true))
      .catch(() => { /* Optional on older installations. */ })
    return () => controller.abort()
  }, [owner])

  useEffect(() => {
    if (!owner || !open) return
    let timer: number | undefined
    let pending: AbortController | undefined
    let disposed = false
    let url: string | undefined

    function show(next: string | Blob) {
      if (url) URL.revokeObjectURL(url)
      url = typeof next === 'string' ? undefined : URL.createObjectURL(next)
      setView(url ?? String(next))
    }

    function schedule() {
      window.clearTimeout(timer)
      const delay = pollDelay(!disposed, !document.hidden, !!pending, lastStart.current, performance.now())
      if (delay !== null) timer = window.setTimeout(poll, delay)
    }

    async function poll() {
      if (disposed || document.hidden || pending) return
      lastStart.current = performance.now()
      const controller = new AbortController()
      pending = controller
      const signal = AbortSignal.any([controller.signal, AbortSignal.timeout(5000)])
      try {
        const response = await apiFetch('/api/mac-display/frame', { signal, cache: 'no-store', redirect: 'error' })
        const state = frameState(response.status, response.headers.get('Content-Type'), response.headers.get('X-Frame-Sequence'))
        const next = state === 'frame' ? await response.blob() : state
        if (!controller.signal.aborted && !document.hidden) show(next)
      } catch {
        if (!controller.signal.aborted) show('Mac unavailable')
      } finally {
        pending = undefined
        schedule()
      }
    }

    function visibility() {
      if (document.hidden) {
        pending?.abort()
        show(waiting)
      }
      schedule()
    }
    document.addEventListener('visibilitychange', visibility)
    schedule()
    return () => {
      disposed = true
      document.removeEventListener('visibilitychange', visibility)
      window.clearTimeout(timer)
      pending?.abort()
      if (url) URL.revokeObjectURL(url)
    }
  }, [owner, open])

  if (!owner || !enabled) return null
  function close() { setOpen(false); setView(waiting) }
  return <>
    <button className="icon-btn" title={title} aria-label={title} onClick={() => setOpen(true)}>
      <Icon name="system" />
    </button>
    {open && createPortal(
      <Modal label={title} overlayClassName="config-modal-overlay" className="config-modal config-modal-sectioned" onClose={close}>
        <div className="config-modal-header">
          <span className="config-modal-title">{title}</span>
          <button className="icon-btn" aria-label="Close display" onClick={close}><Icon name="close" /></button>
        </div>
        {view.startsWith('blob:')
          ? <img src={view} alt="Shared Mac display" style={{ width: '100%', minHeight: 0, flex: 1, objectFit: 'contain' }}
              onError={() => setView('Mac unavailable')} />
          : <p role="status" style={{ margin: 'auto' }}>{view}</p>}
      </Modal>, document.body)}
  </>
}
