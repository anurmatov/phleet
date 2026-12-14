import { useEffect, useState, type ChangeEvent } from 'react'
import { apiFetch } from '../utils'
import { intakeProblem, type IntakeProposal } from '../secretIntake'
import BrandMark from './BrandMark'

type Load = { status: 'loading' } | { status: 'ready'; proposal: IntakeProposal } | { status: 'refused'; message: string }
type Save = { status: 'idle' } | { status: 'saving' } | { status: 'saved'; envKeyName: string } | { status: 'failed'; message: string }
type Answer = { status: number; body: Record<string, unknown> | null }

const MAX_FILE_BYTES = 16 * 1024

async function post(url: string, body: unknown): Promise<Answer> {
  const response = await apiFetch(url, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
    cache: 'no-store',
    referrerPolicy: 'no-referrer',
  })
  let parsed: Record<string, unknown> | null = null
  try { parsed = await response.json() } catch { /* no body */ }
  return { status: response.status, body: parsed }
}

function failure({ status, body }: Answer): string {
  const message = intakeProblem(status, typeof body?.error === 'string' ? body.error : null)
  if (status !== 503 || typeof body?.bindingSaved !== 'boolean') return message
  // Past the point of no return: say exactly what is on disk, so it can be repaired.
  return `${message} Binding saved: ${body.bindingSaved ? 'yes' : 'no'}. Value saved: ${body.valueSaved ? 'yes' : 'no'}. `
    + 'It is not in force, and this link cannot be used again.'
}

/** What the agent proposed, exactly as it will be saved. */
export function IntakeProposalView({ proposal }: { proposal: IntakeProposal }) {
  const ssh = proposal.kind === 'ssh_key'
  return (
    <>
      <p className="signin-note">
        <strong>{proposal.requestedBy}</strong> proposes a new secret. An agent chose these destinations:
        check each one yourself, and save only if you recognize all of them.
      </p>
      <dl className="intake-proposal">
        <dt>Key</dt><dd className="mono">{proposal.envKeyName}</dd>
        <dt>Kind</dt><dd>{ssh ? 'SSH private key (used for signing only)' : 'Static value'}</dd>
        <dt>{ssh ? 'SSH logins' : 'Sent only to'}</dt>
        <dd>{proposal.hosts.map(host => <div key={host} className="mono">{host}</div>)}</dd>
        {!ssh && proposal.headerName && <><dt>In header</dt><dd className="mono">{proposal.headerName}</dd></>}
        {ssh && <><dt>Host keys</dt><dd>{proposal.knownHosts.map(line => <div key={line} className="mono intake-host-key">{line}</div>)}</dd></>}
        <dt>Agents may attach it</dt><dd>{proposal.agentAttachable ? 'Yes, by this exact name' : 'No, only you'}</dd>
        <dt>Link expires</dt><dd>{new Date(proposal.expiresAt).toLocaleString()}</dd>
      </dl>
    </>
  )
}

/**
 * The page an intake link opens, behind sign-in. It shows the proposal and saves a value only on an
 * explicit Save. Nothing is attached to an agent or reprovisioned.
 */
export default function SecretIntakePage({ token }: { token: string | null }) {
  const [load, setLoad] = useState<Load>(token ? { status: 'loading' } : { status: 'refused', message: intakeProblem(404) })
  const [value, setValue] = useState('')
  const [save, setSave] = useState<Save>({ status: 'idle' })

  useEffect(() => {
    if (!token) return
    let cancelled = false
    post('/api/secret-intake/preview', { token })
      .then(answer => {
        if (cancelled) return
        setLoad(answer.status === 200 && answer.body
          ? { status: 'ready', proposal: answer.body as unknown as IntakeProposal }
          : { status: 'refused', message: failure(answer) })
      })
      .catch(() => { if (!cancelled) setLoad({ status: 'refused', message: intakeProblem(0) }) })
    return () => { cancelled = true }
  }, [token])

  async function onSave() {
    if (!token || !value) return
    setSave({ status: 'saving' })
    try {
      const answer = await post('/api/secret-intake/redeem', { token, value })
      if (answer.status === 201) {
        setValue('')
        setSave({ status: 'saved', envKeyName: String(answer.body?.envKeyName ?? '') })
      } else {
        setSave({ status: 'failed', message: failure(answer) })
      }
    } catch {
      setSave({ status: 'failed', message: intakeProblem(0) })
    }
  }

  async function onFile(event: ChangeEvent<HTMLInputElement>) {
    const file = event.target.files?.[0]
    event.target.value = ''
    if (!file) return
    if (file.size > MAX_FILE_BYTES) {
      setSave({ status: 'failed', message: 'That file is larger than a private key can be (16 KiB).' })
      return
    }
    setValue(await file.text())
  }

  const ssh = load.status === 'ready' && load.proposal.kind === 'ssh_key'
  return (
    <div className="signin-shell">
      <div className="signin-card">
        <h1 className="signin-title"><BrandMark />Approve a secret</h1>
        {load.status === 'loading' && <p className="signin-note" role="status">Loading the proposal…</p>}
        {load.status === 'refused' && <p className="signin-error" role="alert">{load.message}</p>}
        {load.status === 'ready' && save.status === 'saved' && (
          <p className="signin-note" role="status">
            Saved <span className="mono">{save.envKeyName}</span>. It is not attached to any agent: attach it and
            reprovision from the dashboard when you choose.
          </p>
        )}
        {load.status === 'ready' && save.status !== 'saved' && (
          <>
            <IntakeProposalView proposal={load.proposal} />
            <label className="signin-label" htmlFor="intake-value">{ssh ? 'Private key' : 'Value'}</label>
            {ssh ? (
              <>
                <textarea id="intake-value" className="config-input signin-input mono" rows={6} value={value}
                  autoComplete="off" spellCheck={false} onChange={e => setValue(e.target.value)} />
                <input type="file" aria-label="Read the private key from a file" onChange={e => void onFile(e)} />
              </>
            ) : (
              <input id="intake-value" className="config-input signin-input" type="password" value={value}
                autoComplete="off" spellCheck={false} onChange={e => setValue(e.target.value)} />
            )}
            {save.status === 'failed' && <p className="signin-error" role="alert">{save.message}</p>}
            <button className="config-save-btn" disabled={!value || save.status === 'saving'} onClick={() => void onSave()}>
              {save.status === 'saving' ? 'Saving…' : 'Save'}
            </button>
          </>
        )}
      </div>
    </div>
  )
}
