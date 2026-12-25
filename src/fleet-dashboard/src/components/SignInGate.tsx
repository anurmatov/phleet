import { Fragment, useCallback, useEffect, useRef, useState, type FormEvent, type ReactNode } from 'react'
import { SIGNED_OUT_EVENT, apiFetch } from '../utils'
import {
  SESSION_VERSION_KEY, bumpSessionVersion, describeBrowser, extractSignInCode, readSession,
  signInCodeProblem, signInProblem, type ActiveSession, type SessionState,
} from '../session'
import { migrateLegacyOwnerChatStorage } from '../chatStorage'
import { clearChatMemory } from './ChatView'
import { resetChatActivity } from '../hooks/useChatActivity'
import { SessionContext } from '../context/SessionContext'
import BrandMark from './BrandMark'

type GateState = SessionState | { status: 'checking' }

function sessionStorageLike(): Storage | null {
  try { return window.localStorage } catch { return null }
}

function sessionKeyOf(state: ActiveSession): string {
  return state.status === 'signed-in' ? `${state.status}:${state.userId}:${state.role}` : 'open'
}

function sessionIdentityChanged(prev: GateState, next: SessionState): boolean {
  if (prev.status !== next.status) return true
  if (prev.status === 'signed-in' && next.status === 'signed-in') {
    return prev.userId !== next.userId || prev.role !== next.role
  }
  return false
}

async function fetchSession(): Promise<SessionState> {
  try {
    const response = await fetch('/api/auth/session', { credentials: 'same-origin' })
    let body: unknown = null
    try { body = await response.json() } catch { /* not JSON: readSession decides on the status */ }
    return readSession(response.status, body)
  } catch {
    return { status: 'unreachable', httpStatus: 0 }
  }
}

async function establishOpenSession(): Promise<void> {
  // Nothing is gated, but the chat service still wants a credential from this page. Asking
  // costs nothing and needs no token; a refusal changes nothing about what the page may do.
  try {
    await apiFetch('/api/auth/browser-session', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ deviceName: describeBrowser(navigator.userAgent) }),
    })
  } catch { /* the page loads either way */ }
}

interface HashSignInOutcome {
  session: SessionState
  inviteError: string
  /** Non-null when an invite `#signin=` link was opened in an already signed-in browser. */
  pendingInviteCode: string | null
}

// Single-flight guard for the one-time `#signin=` fragment so React StrictMode's double-effect
// mount never strips the code on the first pass and loses it on the second, or redeems it twice.
let pendingHashSignIn: Promise<HashSignInOutcome> | null = null

function takeSignInHash(): string | null {
  const code = extractSignInCode(window.location.hash)
  if (code) {
    window.history.replaceState(null, '', window.location.pathname + window.location.search)
  }
  return code
}

async function redeemSignInCode(code: string): Promise<{ session: SessionState; inviteError: string }> {
  try {
    // Plain fetch: a refusal here is an answer about the one-time code, not a revoked session.
    const response = await fetch('/api/auth/browser-session', {
      method: 'POST',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ code, deviceName: describeBrowser(navigator.userAgent) }),
    })
    if (!response.ok) {
      return { session: { status: 'signed-out' }, inviteError: signInCodeProblem(response.status) }
    }
    clearChatMemory()
    bumpSessionVersion(sessionStorageLike())
    return { session: await fetchSession(), inviteError: '' }
  } catch {
    return { session: { status: 'unreachable', httpStatus: 0 }, inviteError: '' }
  }
}

async function resolveWithSignInCode(code: string): Promise<HashSignInOutcome> {
  const current = await fetchSession()
  if (current.status === 'open') {
    await establishOpenSession()
    return { session: current, inviteError: '', pendingInviteCode: null }
  }
  if (current.status === 'signed-in') {
    // Never silently drop an invite opened in an already signed-in browser: hold the code in
    // memory and ask the user whether to sign out and continue with the invite.
    return { session: current, inviteError: '', pendingInviteCode: code }
  }
  if (current.status !== 'signed-out') {
    return { session: current, inviteError: '', pendingInviteCode: null }
  }
  const redeemed = await redeemSignInCode(code)
  return { ...redeemed, pendingInviteCode: null }
}

/**
 * Stands in front of the whole page. Nothing behind it is rendered, and so nothing behind it is
 * fetched, until the orchestrator says this browser is signed in or that it gates nothing.
 */
export default function SignInGate({ children, signedOut }: {
  children: ReactNode
  /** Shown beside the sign-in form, and only while signed out (#758: the secret intake code form). */
  signedOut?: ReactNode
}) {
  const [state, setState] = useState<GateState>({ status: 'checking' })
  const [inviteError, setInviteError] = useState('')
  const [pendingInviteCode, setPendingInviteCode] = useState<string | null>(null)
  const [switchingInvite, setSwitchingInvite] = useState(false)
  const [switchError, setSwitchError] = useState('')
  const stateRef = useRef<GateState>(state)
  const unmountedRef = useRef(false)
  useEffect(() => { stateRef.current = state }, [state])
  useEffect(() => {
    unmountedRef.current = false
    return () => { unmountedRef.current = true }
  }, [])

  // Monotonic sequence so delayed session responses never overwrite newer switches or rechecks.
  // Rechecks triggered while invite resolution or redemption is in flight are queued until it
  // settles so visibility/focus churn (e.g. mobile QR/link opens) never cancels or burns an invite.
  const checkSeqRef = useRef(0)
  const recheckLoopRef = useRef({ running: false, rerun: false })
  const inviteBusyRef = useRef(false)
  const queuedRecheckRef = useRef(false)

  const applySession = useCallback((next: SessionState, nextInviteError = '') => {
    const prev = stateRef.current
    if (next.status === 'signed-in' && next.userId === 'owner') {
      migrateLegacyOwnerChatStorage(sessionStorageLike())
    } else if (next.status === 'open') {
      migrateLegacyOwnerChatStorage(sessionStorageLike())
    }

    if (sessionIdentityChanged(prev, next)) {
      clearChatMemory()
      resetChatActivity(next.status === 'signed-in' ? next.userId : 'owner')
    }
    // Sync ref immediately so a queued recheck flushed right after settlement compares against
    // the freshly applied session rather than a pre-render snapshot.
    stateRef.current = next
    setInviteError(nextInviteError)
    setState(next)
  }, [])

  const triggerRecheck = useCallback(async () => {
    if (inviteBusyRef.current) {
      queuedRecheckRef.current = true
      return
    }
    checkSeqRef.current++
    recheckLoopRef.current.rerun = true
    if (recheckLoopRef.current.running) return
    recheckLoopRef.current.running = true
    try {
      while (recheckLoopRef.current.rerun && !unmountedRef.current) {
        if (inviteBusyRef.current) {
          queuedRecheckRef.current = true
          return
        }
        recheckLoopRef.current.rerun = false
        const mySeq = ++checkSeqRef.current
        const session = await fetchSession()
        if (unmountedRef.current) return
        if (inviteBusyRef.current) {
          queuedRecheckRef.current = true
          return
        }
        if (mySeq !== checkSeqRef.current || recheckLoopRef.current.rerun) continue
        if (session.status === 'unreachable') continue
        if (sessionIdentityChanged(stateRef.current, session)) {
          setPendingInviteCode(null)
          setSwitchError('')
          applySession(session, '')
        }
      }
    } finally {
      recheckLoopRef.current.running = false
    }
  }, [applySession])

  const flushQueuedRecheck = useCallback(() => {
    if (queuedRecheckRef.current && !inviteBusyRef.current && !unmountedRef.current) {
      queuedRecheckRef.current = false
      void triggerRecheck()
    }
  }, [triggerRecheck])

  const check = useCallback(async (acceptHash = false, isCancelled?: () => boolean) => {
    const seq = ++checkSeqRef.current
    if (acceptHash) {
      if (!pendingHashSignIn) {
        const code = takeSignInHash()
        if (code) pendingHashSignIn = resolveWithSignInCode(code)
      }
      if (pendingHashSignIn) {
        inviteBusyRef.current = true
        try {
          const result = await pendingHashSignIn
          pendingHashSignIn = null
          if (isCancelled?.() || unmountedRef.current) return
          setSwitchError('')
          setPendingInviteCode(result.pendingInviteCode)
          applySession(result.session, result.inviteError)
        } finally {
          inviteBusyRef.current = false
          flushQueuedRecheck()
        }
        return
      }
    }
    const session = await fetchSession()
    if (isCancelled?.() || seq !== checkSeqRef.current) return
    if (session.status === 'open') {
      await establishOpenSession()
      if (isCancelled?.() || seq !== checkSeqRef.current) return
    }
    applySession(session, '')
  }, [applySession, flushQueuedRecheck])

  useEffect(() => {
    let cancelled = false
    void check(true, () => cancelled)
    return () => { cancelled = true }
  }, [check])

  // Recheck `/api/auth/session` on 401s, cross-tab session-version bumps, and tab focus.
  // Invalidates any in-flight check and reruns if a switch arrives mid-request so stale responses
  // never overwrite a newer account state. Also catches same-document `#signin=` hash navigations.
  useEffect(() => {
    const onStorage = (event: StorageEvent) => {
      if (event.key === SESSION_VERSION_KEY) void triggerRecheck()
    }
    const onVisibility = () => {
      if (document.visibilityState === 'visible') void triggerRecheck()
    }
    const onHashChange = () => {
      const code = takeSignInHash()
      if (!code) return
      const current = stateRef.current
      if (current.status === 'signed-in') {
        setSwitchError('')
        setPendingInviteCode(code)
      } else if (current.status === 'signed-out') {
        inviteBusyRef.current = true
        setState({ status: 'checking' })
        void redeemSignInCode(code).then(result => {
          if (unmountedRef.current) return
          applySession(result.session, result.inviteError)
        }).finally(() => {
          inviteBusyRef.current = false
          flushQueuedRecheck()
        })
      }
    }
    window.addEventListener(SIGNED_OUT_EVENT, triggerRecheck)
    window.addEventListener('storage', onStorage)
    window.addEventListener('hashchange', onHashChange)
    document.addEventListener('visibilitychange', onVisibility)
    return () => {
      window.removeEventListener(SIGNED_OUT_EVENT, triggerRecheck)
      window.removeEventListener('storage', onStorage)
      window.removeEventListener('hashchange', onHashChange)
      document.removeEventListener('visibilitychange', onVisibility)
    }
  }, [applySession, flushQueuedRecheck, triggerRecheck])

  const signOut = useCallback(async (): Promise<boolean> => {
    try {
      const response = await apiFetch('/api/auth/browser-session', { method: 'DELETE' })
      // Only treat confirmed logout (2xx) or already-signed-out (401) as signed out.
      if (!response.ok && response.status !== 401) return false
    } catch {
      return false
    }
    checkSeqRef.current++
    clearChatMemory()
    resetChatActivity('owner')
    bumpSessionVersion(sessionStorageLike())
    setPendingInviteCode(null)
    setSwitchError('')
    setInviteError('')
    stateRef.current = { status: 'signed-out' }
    setState({ status: 'signed-out' })
    return true
  }, [])

  const continueWithInvite = useCallback(async () => {
    if (!pendingInviteCode || switchingInvite) return
    const code = pendingInviteCode
    inviteBusyRef.current = true
    setSwitchingInvite(true)
    setSwitchError('')
    try {
      let logoutResponse: Response
      try {
        logoutResponse = await apiFetch('/api/auth/browser-session', { method: 'DELETE' })
      } catch {
        setSwitchError('Could not reach the orchestrator to sign out of the current session. Try again.')
        return
      }
      if (!logoutResponse.ok && logoutResponse.status !== 401) {
        setSwitchError(`Could not sign out of the current session (HTTP ${logoutResponse.status}). Try again.`)
        return
      }
      clearChatMemory()
      resetChatActivity('owner')
      bumpSessionVersion(sessionStorageLike())
      const result = await redeemSignInCode(code)
      if (unmountedRef.current) return
      setPendingInviteCode(null)
      applySession(result.session, result.inviteError)
    } finally {
      setSwitchingInvite(false)
      inviteBusyRef.current = false
      flushQueuedRecheck()
    }
  }, [pendingInviteCode, switchingInvite, applySession, flushQueuedRecheck])

  if (state.status === 'signed-in' && pendingInviteCode) {
    const label = state.displayName || state.userId || 'current account'
    return (
      <div className="signin-shell">
        <div className="signin-card">
          <h1 className="signin-title"><BrandMark />phleet</h1>
          <p className="signin-note">
            This browser is already signed in as <strong>{label}</strong> ({state.role}).
            To open this invite link, sign out of the current session first.
          </p>
          {switchError && <p className="signin-error" role="alert">{switchError}</p>}
          <button className="config-save-btn" onClick={() => void continueWithInvite()} disabled={switchingInvite}>
            {switchingInvite ? 'Switching account…' : 'Sign out and continue with invite'}
          </button>
          <button
            className="wfd-cancel-btn signin-secondary-btn"
            onClick={() => { setPendingInviteCode(null); setSwitchError('') }}
            disabled={switchingInvite}
          >
            Keep current session
          </button>
        </div>
      </div>
    )
  }

  if (state.status === 'signed-in' || state.status === 'open') {
    const key = sessionKeyOf(state)
    return (
      <SessionContext.Provider value={{ session: state, signOut }}>
        <Fragment key={key}>{children}</Fragment>
      </SessionContext.Provider>
    )
  }

  return (
    <div className="signin-shell">
      <div className="signin-card">
        <h1 className="signin-title"><BrandMark />phleet</h1>
        {state.status === 'checking' && <p className="signin-note" role="status">Checking sign-in…</p>}
        {state.status === 'unreachable' && (
          <>
            <p className="signin-error" role="alert">
              {state.httpStatus === 0
                ? 'The orchestrator did not answer.'
                : `The orchestrator answered HTTP ${state.httpStatus}.`}
            </p>
            <button className="config-save-btn" onClick={() => { setState({ status: 'checking' }); void check() }}>
              Try again
            </button>
          </>
        )}
        {state.status === 'signed-out' && inviteError && (
          <>
            <p className="signin-error" role="alert">{inviteError}</p>
            <button
              type="button"
              className="wfd-cancel-btn signin-secondary-btn"
              onClick={() => setInviteError('')}
            >
              Owner? Sign in with orchestrator token
            </button>
          </>
        )}
        {state.status === 'signed-out' && !inviteError && (
          <SignInForm
            onSignedIn={() => {
              checkSeqRef.current++
              clearChatMemory()
              bumpSessionVersion(sessionStorageLike())
              setInviteError('')
              setState({ status: 'checking' })
              void check()
            }}
          />
        )}
      </div>
      {state.status === 'signed-out' && !inviteError && signedOut}
    </div>
  )
}

function SignInForm({ onSignedIn }: { onSignedIn: () => void }) {
  const [token, setToken] = useState('')
  const [deviceName, setDeviceName] = useState(() => describeBrowser(navigator.userAgent))
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)

  async function submit(event: FormEvent) {
    event.preventDefault()
    if (busy || !token.trim()) return
    setBusy(true)
    setError('')
    try {
      // Plain fetch: a refusal here is an answer about the token, not "this browser was signed out".
      const response = await fetch('/api/auth/browser-session', {
        method: 'POST',
        credentials: 'same-origin',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ token: token.trim(), deviceName }),
      })
      if (!response.ok) { setError(signInProblem(response.status)); return }
      // The token has done its one job. It is not kept anywhere on this page.
      setToken('')
      onSignedIn()
    } catch {
      setError('The orchestrator did not answer.')
    } finally {
      setBusy(false)
    }
  }

  return (
    <form onSubmit={submit}>
      <p className="signin-note">
        Sign this browser in with the orchestrator token (<code>ORCHESTRATOR_AUTH_TOKEN</code> in the
        deployment&rsquo;s <code>.env</code>). It is asked for once per browser.
      </p>
      <label className="signin-label" htmlFor="signin-token">Orchestrator token</label>
      <input id="signin-token" className="config-input signin-input" type="password" value={token}
        onChange={e => setToken(e.target.value)} autoComplete="off" spellCheck={false} autoFocus />
      <label className="signin-label" htmlFor="signin-device">Name for this browser</label>
      <input id="signin-device" className="config-input signin-input" value={deviceName} maxLength={64}
        onChange={e => setDeviceName(e.target.value)} autoComplete="off" />
      {error && <p className="signin-error" role="alert">{error}</p>}
      <button className="config-save-btn" type="submit" disabled={busy || !token.trim()}>
        {busy ? 'Signing in…' : 'Sign in'}
      </button>
    </form>
  )
}
