import { useCallback, useEffect, useState } from 'react'
import { apiSend, errorMessage } from '../utils'
import { accessUrl, github, installUrl, useCatalogData, type ActionRequest, type Connection } from '../projects'
import Icon from './Icon'
import Modal from './Modal'
import { GitHubPicker } from './GitHubPicker'

interface Registration { state: string, url: string, manifest: Record<string, unknown> }

function ConnectForm({ replace, connected, close }: {
  replace?: number, connected: () => void, close: () => void
}) {
  const [manual, setManual] = useState(!!replace)
  const [org, setOrg] = useState('')
  const [appId, setAppId] = useState(replace?.toString() ?? '')
  const [pem, setPem] = useState('')
  const [registration, setRegistration] = useState<Registration>()
  const [busy, setBusy] = useState(false)
  const [fault, setFault] = useState('')

  useEffect(() => {
    if (!registration || typeof BroadcastChannel === 'undefined') return
    const channel = new BroadcastChannel('phleet-github')
    channel.onmessage = e => { if (e.data?.state === registration.state) connected() }
    return () => channel.close()
  }, [registration, connected])

  async function submit() {
    setBusy(true)
    setFault('')
    try {
      if (manual) {
        await apiSend(github + '/connect', 'POST', { appId, privateKeyPem: pem, replaceAppId: replace })
        setPem('')
        connected()
      } else {
        setRegistration(await apiSend<Registration>(github + '/manifest', 'POST', { origin: location.origin, organization: org }))
      }
    } catch (e) { setFault(errorMessage(e)) }
    finally { setBusy(false) }
  }

  return <section className="hub-panel">
    {!replace && <div className="hub-tabs">
      <button aria-pressed={!manual} onClick={() => { setManual(false); setFault('') }}>Create an app</button>
      <button aria-pressed={manual} onClick={() => { setManual(true); setFault('') }}>Use existing app</button>
    </div>}
    {manual ? <>
      <h2>{replace ? 'Reconnect this app' : 'Connect an existing GitHub App'}</h2>
      <label>App ID<input inputMode="numeric" disabled={!!replace} value={appId} onChange={e => setAppId(e.target.value.trim())} /></label>
      <label key="private-key">Private key (.pem)<input type="file" accept=".pem" onChange={async e => {
        const file = e.target.files?.[0]
        setPem('')
        if (!file) return
        if (file.size > 16384) { setFault('Choose a PEM file up to 16 KiB.'); return }
        try { setPem(await file.text()); setFault('') } catch { setFault('Could not read this file.') }
      }} /></label>
      <label>Or paste the private key<textarea rows={3} autoComplete="off" spellCheck={false} value={pem} onChange={e => setPem(e.target.value)} /></label>
      <p className="hub-muted">Phleet checks the key with GitHub before saving. A replacement key must belong to the same app.</p>
    </> : <>
      <h2>Create a private GitHub App</h2>
      <p>GitHub will ask you to confirm the app name and choose repositories. You own the app. Phleet saves the key on your host.</p>
      <label key="organization">Organization login (optional)<input value={org} placeholder="Leave blank for a personal account" onChange={e => {
        setRegistration(undefined); setOrg(e.target.value)
      }} /></label>
      <p className="hub-muted">Requests write access to contents, issues and pull requests, plus read access to checks, commit statuses and Actions.</p>
    </>}
    {fault && <p className="hub-error" role="alert">{fault}</p>}
    {registration && !manual ? <>
      <form action={registration.url} method="post" target="_blank" rel="noopener noreferrer">
        <input type="hidden" name="manifest" value={JSON.stringify(registration.manifest)} />
        <button type="submit" className="btn btn-primary">Continue on GitHub <Icon name="external" size={16} /></button>
      </form>
      <p className="hub-muted">Keep this tab open. Complete registration and installation in the new tab within 30 minutes.</p>
      <button className="btn" onClick={connected}>I’ve finished · Sync</button>
    </> : <div className="hub-actions">
      <button className="btn btn-primary" disabled={busy || (manual && (!appId || !pem.trim()))} onClick={() => void submit()}>
        {busy ? 'Checking…' : manual ? 'Verify and connect' : 'Prepare GitHub App'}</button>
      <button className="btn" onClick={close}>Cancel</button>
    </div>}
  </section>
}

function OwnerAction({ id, apps, changed }: { id: string, apps: Connection[], changed: () => void }) {
  const url = '/api/integrations/requests/' + encodeURIComponent(id)
  const { data, error, reload } = useCatalogData<ActionRequest>(url)
  const [selected, setSelected] = useState('')
  const [busy, setBusy] = useState(false)
  const [fault, setFault] = useState('')
  if (!data || error) return <p role="status">{error || 'Opening request…'}</p>
  const appId = data.appId ?? Number(selected || apps[0]?.appId)
  const source = apps.find(c => c.appId === appId)
  const [account, repo] = data.repository?.split('/') ?? []
  const installation = source?.installations.find(i => i.account.toLowerCase() === account?.toLowerCase())
  const remove = data.action === 'disconnect'
  async function finish(cancel: boolean) {
    setFault(''); setBusy(true)
    try {
      await apiSend(url, 'POST', { appId, cancel })
      reload()
      changed()
    } catch (e) { setFault(errorMessage(e)) }
    finally { setBusy(false) }
  }

  const title = ({ connect: 'Connect GitHub', access: 'Grant repository access', create: 'Create and connect a repository',
    reconnect: 'Reconnect GitHub', disconnect: 'Disconnect GitHub' } as Record<string, string>)[data.action]
  return <section className="hub-panel hub-request">
    <h2>{title}</h2>
    <p className="hub-muted">Requested by {data.requestedBy ?? 'your agent'}</p>
    <p>{data.repository || (data.appId ? 'GitHub App ' + data.appId : 'GitHub connection')}{data.project && ' · Project ' + data.project}</p>
    {data.status !== 'pending' ? <p role="status">Request {data.status}.</p> : <>
      <small>Expires {new Date(data.expiresAt).toLocaleString()}</small>
      {data.action === 'create' && repo && <a className="hub-link" href={'https://github.com/new?' + new URLSearchParams({ owner: account, name: repo })}
        target="_blank" rel="noreferrer">Create {data.repository} on GitHub ↗</a>}
      {!data.appId && apps.length > 0 && <label>Connection<select value={selected || appId} onChange={e => setSelected(e.target.value)}>
        {apps.map(c => <option key={c.appId} value={c.appId}>{c.name}</option>)}
      </select></label>}
      {!source ? <p>Connect the requested GitHub App below, then return here.</p> : remove ?
        <p>Disconnect {source.name} from Phleet? Running agents may retain earlier credentials until reprovisioned. This leaves the app installed on GitHub.</p> :
        <>
          {data.action === 'reconnect' && <p>Use Reconnect below to replace the app’s private key, then verify.</p>}
          {source.slug && <a className="hub-link" target="_blank" rel="noreferrer" href={installation ? accessUrl(installation) : installUrl(source)}>
            {installation ? 'Manage repository access' : 'Install the app'} on GitHub ↗
          </a>}
          <p>{data.repository ? 'Verification will register this repository' + (data.project ? ' and link it to the project.' : '.') : 'Verification checks installed repository access.'}</p>
        </>}
      <div className="hub-actions">
        <button className={remove ? 'btn btn-danger' : 'btn btn-primary'} disabled={busy || !source} onClick={() => void finish(false)}>
          {remove ? 'Disconnect and notify agent' : 'Verify and notify agent'}</button>
        <button className="btn" disabled={busy} onClick={() => void finish(true)}>Decline</button>
      </div>
      {fault && <p role="alert" className="hub-error">{fault}</p>}
    </>}
  </section>
}

function GitHubPanel({ onChanged, requestId = '', wizard = false }: {
  onChanged: () => void, requestId?: string, wizard?: boolean
}) {
  const { data, error, loading, reload } = useCatalogData<Connection[]>(github)
  const [add, setAdd] = useState<number | null>(null)
  const [dismissed, setDismissed] = useState(false)
  const [confirm, setConfirm] = useState<{ id: number, action: 'disconnect' | 'activate' }>()
  const [busy, setBusy] = useState(false)
  const [notice, setNotice] = useState('')
  const apps = data ?? []
  const changed = useCallback(() => { reload(); onChanged() }, [reload, onChanged])
  // Opening GitHub keeps the current wizard and its selected provider in this tab.
  useEffect(() => {
    function onReturn() { if (document.visibilityState === 'visible') reload() }
    document.addEventListener('visibilitychange', onReturn)
    return () => document.removeEventListener('visibilitychange', onReturn)
  }, [reload])
  async function apply() {
    if (!confirm) return
    setBusy(true)
    try {
      if (confirm.action === 'activate') await apiSend(`${github}/${confirm.id}/activate`, 'POST')
      else await apiSend(`${github}/${confirm.id}`, 'DELETE')
      setNotice(confirm.action === 'activate' ? 'Default saved. Reprovision existing agents to pick up changes.' : 'Disconnected from Phleet.')
      setConfirm(undefined)
      changed()
    } catch (e) { setNotice(errorMessage(e)) }
    finally { setBusy(false) }
  }
  return <>
    {requestId && <OwnerAction id={requestId} apps={apps} changed={changed} />}
    <div className="hub-actions">
      <h2>GitHub Apps</h2>
      <button className="btn" onClick={reload} disabled={loading}><Icon name="refresh" size={15} />{loading ? 'Syncing…' : 'Sync'}</button>
      {(apps.length > 0 || dismissed) && <button className="btn btn-primary" onClick={() => setAdd(0)}>Add connection</button>}
    </div>
    {error && <p className="hub-error" role="alert">{error}</p>}
    {notice && <p role="status">{notice}</p>}
    {(add !== null || (data && !apps.length && !dismissed)) && <ConnectForm key={add ?? 0} replace={add || undefined}
      connected={() => { setAdd(null); changed() }} close={() => { setAdd(null); setDismissed(true) }} />}
    {apps.map(app => {
      const count = app.installations.reduce((n, i) => n + i.repositories.length, 0)
      return <section className="hub-panel" key={app.appId}>
        <div className="hub-actions">
          <h2>{app.name}</h2>
          {app.primary && <small>Agent default</small>}
          <span className={'hub-badge' + (!count ? ' muted' : '')}>{app.error ? 'Unverified' : count ? 'Connected' : 'Needs repository access'}</span>
        </div>
        {app.error && <p role="alert">{app.error}</p>}
        {!app.error && !count && <p>Install the app on GitHub, choose the repositories you want to share and return to this tab.</p>}
        {app.installations.map(i => <div className="hub-row" key={i.id}>
          <strong>{i.account}</strong><small>{i.suspended ? 'Suspended' : i.repositories.length + ' repositories'}</small>
          <a href={accessUrl(i)} target="_blank" rel="noreferrer">Manage access ↗</a>
        </div>)}
        <div className="hub-actions">
          {app.slug && <a className="btn" target="_blank" rel="noreferrer" href={installUrl(app)}>Install on GitHub ↗</a>}
          {!apps.some(c => c.primary) && count > 0 && <button className="btn btn-primary"
            onClick={() => setConfirm({ id: app.appId, action: 'activate' })}>Use for agents</button>}
          <button className="btn" onClick={() => setAdd(app.appId)}>Reconnect</button>
          <button className="btn btn-quiet" onClick={() => setConfirm({ id: app.appId, action: 'disconnect' })}>Disconnect</button>
        </div>
        {confirm?.id === app.appId && <div className="hub-confirm">
          <p>{confirm.action === 'disconnect' ? 'Remove this connection from Phleet? Repositories and projects stay. Reprovision running agents and revoke the key on GitHub to retire it.' :
            'Use this app for agent Git commands? Agents with the GitHub App Env Refs receive credentials on provision. Use a secret binding to keep the key outside their containers. Project membership alone grants no GitHub access.'}</p>
          <div className="hub-actions"><button className="btn" disabled={busy} onClick={() => setConfirm(undefined)}>Cancel</button>
            <button className="btn btn-primary" disabled={busy} onClick={() => void apply()}>Confirm {confirm.action}</button></div>
        </div>}
      </section>
    })}
    {apps.length > 0 && <p className="hub-muted">After changing access on GitHub, select Sync. The agent default is separate from repository imports.</p>}
    {apps.length > 0 && (wizard ? <GitHubPicker apps={apps} /> : <a className="hub-link" href="#repositories">Choose repositories to import →</a>)}
  </>
}

export function IntegrationsView({ requestId, onChanged }: { requestId: string, onChanged: () => void }) {
  return <div className="view-page hub">
    <h1 className="view-page-title">Integrations</h1>
    <p className="hub-muted">Connect a personal account or an organization using a GitHub App you own.</p>
    <GitHubPanel requestId={requestId} onChanged={onChanged} />
  </div>
}

export function ConnectGitHubModal({ onClose, onConnected }: {
  onClose: () => void, onConnected: (msg: string) => void
}) {
  return <Modal label="Connect GitHub App" overlayClassName="config-modal-overlay" className="config-modal hub-modal" onClose={onClose}>
    <div className="config-modal-header"><span className="config-modal-title">Connect GitHub App</span>
      <button className="icon-btn" aria-label="Close" onClick={onClose}><Icon name="close" /></button></div>
    <div className="config-modal-body hub">
      <p className="hub-muted">Register an app, install it on GitHub and sync. Choose “Use for agents” to set the default for Git commands.</p>
      <GitHubPanel wizard onChanged={() => onConnected('GitHub settings updated')} />
    </div>
    <div className="config-modal-footer"><button className="btn btn-primary" onClick={onClose}>Done</button></div>
  </Modal>
}
