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
  signInError: string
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

async function redeemSignInCode(code: string): Promise<{ session: SessionState; signInError: string }> {
  try {
    // Plain fetch: a refusal here is an answer about the one-time code, not a revoked session.
    const response = await fetch('/api/auth/browser-session', {
      method: 'POST',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ code, deviceName: describeBrowser(navigator.userAgent) }),
    })
    if (!response.ok) {
      return { session: { status: 'signed-out' }, signInError: signInCodeProblem(response.status) }
    }
    clearChatMemory()
    bumpSessionVersion(sessionStorageLike())
    return { session: await fetchSession(), signInError: '' }
  } catch {
    return { session: { status: 'unreachable', httpStatus: 0 }, signInError: '' }
  }
}

async function resolveWithSignInCode(code: string): Promise<HashSignInOutcome> {
  const current = await fetchSession()
  if (current.status === 'open') {
    await establishOpenSession()
    return { session: current, signInError: '', pendingInviteCode: null }
  }
  if (current.status === 'signed-in') {
    // Never silently drop an invite opened in an already signed-in browser: hold the code in
    // memory and ask the user whether to sign out and continue with the invite.
    return { session: current, signInError: '', pendingInviteCode: code }
  }
  if (current.status !== 'signed-out') {
    return { session: current, signInError: '', pendingInviteCode: null }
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
  const [signInError, setSignInError] = useState('')
  const [pendingInviteCode, setPendingInviteCode] = useState<string | null>(null)
  const [switchingInvite, setSwitchingInvite] = useState(false)
  const stateRef = useRef<GateState>(state)
  useEffect(() => { stateRef.current = state }, [state])

  const applySession = useCallback((next: SessionState, nextError = '') => {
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
    setSignInError(nextError)
    setState(next)
  }, [])

  const check = useCallback(async (acceptHash = false, isCancelled?: () => boolean) => {
    if (acceptHash) {
      if (!pendingHashSignIn) {
        const code = takeSignInHash()
        if (code) pendingHashSignIn = resolveWithSignInCode(code)
      }
      if (pendingHashSignIn) {
        const result = await pendingHashSignIn
        if (isCancelled?.()) return
        pendingHashSignIn = null
        setPendingInviteCode(result.pendingInviteCode)
        applySession(result.session, result.signInError)
        return
      }
    }
    const session = await fetchSession()
    if (isCancelled?.()) return
    if (session.status === 'open') {
      await establishOpenSession()
      if (isCancelled?.()) return
    }
    applySession(session, '')
  }, [applySession])

  useEffect(() => {
    let cancelled = false
    void check(true, () => cancelled)
    return () => { cancelled = true }
  }, [check])

  // Recheck `/api/auth/session` on 401s, cross-tab session-version bumps, and tab focus.
  // Applies sign-outs AND userId/role switches, clearing prior in-memory chat state.
  useEffect(() => {
    let pending = false
    const recheck = async () => {
      if (pending) return
      pending = true
      try {
        const session = await fetchSession()
        if (session.status === 'unreachable') return
        if (sessionIdentityChanged(stateRef.current, session)) {
          setPendingInviteCode(null)
          applySession(session, '')
        }
      } finally { pending = false }
    }
    const onStorage = (event: StorageEvent) => {
      if (event.key === SESSION_VERSION_KEY) void recheck()
    }
    const onVisibility = () => {
      if (document.visibilityState === 'visible') void recheck()
    }
    window.addEventListener(SIGNED_OUT_EVENT, recheck)
    window.addEventListener('storage', onStorage)
    document.addEventListener('visibilitychange', onVisibility)
    return () => {
      window.removeEventListener(SIGNED_OUT_EVENT, recheck)
      window.removeEventListener('storage', onStorage)
      document.removeEventListener('visibilitychange', onVisibility)
    }
  }, [applySession])

  const signOut = useCallback(async () => {
    try { await apiFetch('/api/auth/browser-session', { method: 'DELETE' }) } catch { /* recheck decides */ }
    clearChatMemory()
    resetChatActivity('owner')
    bumpSessionVersion(sessionStorageLike())
    setPendingInviteCode(null)
    setSignInError('')
    setState({ status: 'signed-out' })
  }, [])

  const continueWithInvite = useCallback(async () => {
    if (!pendingInviteCode || switchingInvite) return
    const code = pendingInviteCode
    setSwitchingInvite(true)
    try {
      try { await apiFetch('/api/auth/browser-session', { method: 'DELETE' }) } catch { /* proceed to redeem */ }
      clearChatMemory()
      resetChatActivity('owner')
      bumpSessionVersion(sessionStorageLike())
      const result = await redeemSignInCode(code)
      setPendingInviteCode(null)
      applySession(result.session, result.signInError)
    } finally {
      setSwitchingInvite(false)
    }
  }, [pendingInviteCode, switchingInvite, applySession])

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
          <button className="config-save-btn" onClick={() => void continueWithInvite()} disabled={switchingInvite}>
            {switchingInvite ? 'Switching account…' : 'Sign out and continue with invite'}
          </button>
          <button
            className="wfd-cancel-btn signin-secondary-btn"
            onClick={() => setPendingInviteCode(null)}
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
        {state.status === 'signed-out' && (
          <SignInForm
            initialError={signInError}
            onSignedIn={() => {
              clearChatMemory()
              bumpSessionVersion(sessionStorageLike())
              setSignInError('')
              setState({ status: 'checking' })
              void check()
            }}
          />
        )}
      </div>
      {state.status === 'signed-out' && signedOut}
    </div>
  )
}

function SignInForm({ initialError, onSignedIn }: { initialError?: string; onSignedIn: () => void }) {
  const [token, setToken] = useState('')
  const [deviceName, setDeviceName] = useState(() => describeBrowser(navigator.userAgent))
  const [error, setError] = useState(initialError ?? '')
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
