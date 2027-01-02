import { useEffect, useRef, useState, type FormEvent } from 'react'
import type { CloudProvider } from '../setupWizard'
import { apiGet, apiSend } from '../utils'
import Modal from './Modal'

type Stage = 'starting' | 'paste' | 'device' | 'checking' | 'saved' | 'broadcast' | 'publicationFailed' | 'failed' | 'cancelled' | 'expired'
type Attempt = { id: string; stage: Stage; url?: string | null; userCode?: string | null }
const route = '/api/setup/providers/relogin'
const terminal = (s: Stage) => ['broadcast', 'publicationFailed', 'failed', 'cancelled', 'expired'].includes(s)
const statusText: Record<Stage, string> = {
  starting: 'Starting provider sign-in…',
  paste: 'Sign in with the provider, then paste its authorization code.',
  device: 'Enter the one-time code on the provider page.',
  checking: 'Checking sign-in…',
  saved: 'Credentials saved. Broadcasting update…',
  broadcast: 'Credentials saved. Update broadcast.',
  publicationFailed: 'Credentials saved, but the update was not broadcast. Try Check & sync.',
  failed: 'Sign-in did not complete. Try again or use the host command.',
  cancelled: 'Sign-in cancelled.',
  expired: 'Sign-in expired. Start again to get a new code.',
}

const cancel = (id: string) => apiSend(`${route}/${id}`, 'DELETE').catch(() => {})

export default function ProviderRelogin({ provider, profile, label, buttonText = 'Re-login', disabled = false, onChanged, onRetry }: {
  provider: CloudProvider
  /** A named credential profile (#817); omitted for the provider's default login. */
  profile?: string
  label: string
  buttonText?: string
  disabled?: boolean
  onChanged: () => void
  onRetry: () => void
}) {
  const [attempt, setAttempt] = useState<Attempt | null>(null)
  const [starting, setStarting] = useState(false)
  const [error, setError] = useState('')
  const [submitting, setSubmitting] = useState(false)
  const mounted = useRef(false)
  const id = attempt?.id

  useEffect(() => {
    mounted.current = true
    return () => { mounted.current = false }
  }, [])

  useEffect(() => {
    if (!id) return
    const abort = new AbortController()
    let timer: ReturnType<typeof setTimeout>
    let last: Stage | undefined
    async function poll() {
      try {
        const next = await apiGet<Attempt>(`${route}/${id}`, { signal: abort.signal })
        if (abort.signal.aborted) return
        if (next.stage !== last && ['saved', 'broadcast', 'publicationFailed'].includes(next.stage)) onChanged()
        last = next.stage
        setAttempt(next)
        if (!terminal(next.stage)) timer = setTimeout(() => void poll(), 1000)
      } catch {
        if (!abort.signal.aborted) {
          setError('Unable to read sign-in status. Close and try again.')
        }
      }
    }
    timer = setTimeout(() => void poll(), 0)
    return () => {
      abort.abort()
      clearTimeout(timer)
      if (!last || !terminal(last)) void cancel(id)
    }
  }, [id, onChanged])

  async function start() {
    setStarting(true)
    setError('')
    try {
      const next = await apiSend<Attempt>(route, 'POST', profile ? { provider, profile } : { provider })
      if (mounted.current) setAttempt(next)
      else await cancel(next.id)
    } catch {
      if (mounted.current) setError('Browser sign-in is unavailable or another sign-in is in progress. You can use the host command instead.')
    } finally {
      if (mounted.current) setStarting(false)
    }
  }

  async function submit(e: FormEvent<HTMLFormElement>) {
    e.preventDefault()
    if (!id || submitting) return
    const input = e.currentTarget
    const code = new FormData(input).get('code')
    input.reset()
    setSubmitting(true)
    setError('')
    try {
      await apiSend(`${route}/${id}/code`, 'POST', { code })
      setAttempt(a => a?.id === id && a.stage === 'paste' ? { id, stage: 'checking' } : a)
    } catch {
      setError('The code was not accepted. Check the prompt and try again.')
    } finally {
      setSubmitting(false)
    }
  }

  function close() {
    setAttempt(null)
    setError('')
  }

  return (
    <>
      <button type="button" className="wfd-cancel-btn" disabled={disabled || starting || !!attempt} onClick={() => void start()}>
        {buttonText}
      </button>
      {!attempt && error && <p className="cred-test-result failed" role="status">{error}</p>}
      {attempt && (
        <Modal label={`${buttonText} to ${label}`} overlayClassName="config-modal-overlay" className="config-modal" onClose={close}>
          <div className="config-modal-header"><h2>{buttonText} to {label}</h2></div>
          <div className="config-modal-body">
            <p role="status">{statusText[attempt.stage]}</p>
            {attempt.url && <p><a href={attempt.url} target="_blank" rel="noopener noreferrer">Open provider sign-in</a></p>}
            {attempt.userCode && <p><code>{attempt.userCode}</code></p>}
            {attempt.stage === 'paste' && (
              <form onSubmit={e => void submit(e)}>
                <label>Authorization code <input name="code" type="password" autoComplete="off" maxLength={2048} required /></label>
                <button type="submit" className="wfd-cancel-btn" disabled={submitting}>Submit code</button>
              </form>
            )}
            {error && <p className="cred-test-result failed" role="status">{error}</p>}
          </div>
          <div className="config-modal-footer">
            {attempt.stage === 'publicationFailed' && <button type="button" className="wfd-cancel-btn" onClick={() => { close(); onRetry() }}>Check &amp; sync</button>}
            <button type="button" className="wfd-cancel-btn" onClick={close}>
              {terminal(attempt.stage) || attempt.stage === 'saved' ? 'Close' : 'Cancel'}
            </button>
          </div>
        </Modal>
      )}
    </>
  )
}
