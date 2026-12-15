import { useState } from 'react'
import { github, useCatalogData, type Catalog, type Connection, type GitHubRepo, type ProjectRepo } from '../projects'
import { apiSend, errorMessage } from '../utils'

export function accessStatus(apps: Connection[], repo: ProjectRepo) {
  if (!repo.gitHubAppId) return 'Manual'
  const app = apps.find(c => c.appId === repo.gitHubAppId)
  if (!app) return 'Disconnected'
  if (app.error) return 'Unverified'
  const installation = app.installations.find(i => i.id === repo.gitHubInstallationId)
  if (installation?.suspended) return 'Suspended'
  const remote = installation?.repositories.find(r => r.id === repo.gitHubRepositoryId)
  if (!remote) return 'Access lost'
  return remote.fullName === repo.fullName ? app.name + ' · ' + remote.defaultBranch : 'Renamed · Import again'
}

export function GitHubPicker({ apps, project, onImported }: {
  apps: Connection[], project?: string, onImported?: () => void
}) {
  const catalog = useCatalogData<Catalog>('/api/projects')
  const [query, setQuery] = useState('')
  const [filter, setFilter] = useState('')
  const [target, setTarget] = useState(project ?? '')
  const [busy, setBusy] = useState(false)
  const [message, setMessage] = useState('')
  const [pending, setPending] = useState('')
  const [limit, setLimit] = useState(20)
  const sources = apps.flatMap(app => app.installations.map(installation => ({
    key: app.appId + '/' + installation.id, app, installation,
  })))
  const matches = sources.filter(s => !filter || s.key === filter).flatMap(s => s.installation.repositories
    .filter(r => r.fullName.toLowerCase().includes(query.toLowerCase())).map(repo => ({ ...s, repo })))
  async function add(appId: number, installationId: number, repo: GitHubRepo) {
    setBusy(true); setMessage('')
    try {
      const saved = await apiSend<ProjectRepo>(github + '/import', 'POST', {
        appId, installationId, repositoryId: repo.id, project: target || null,
      })
      setMessage(`${saved.fullName} registered${target ? ' in ' + target : ''}.`)
      catalog.reload()
      onImported?.()
    } catch (e) { setMessage(errorMessage(e)) }
    finally { setBusy(false); setPending('') }
  }

  if (!sources.length) return null
  return <section className="hub-panel">
    <h2>Import from GitHub</h2>
    <p className="hub-muted">Choose an installation and optionally link a project. Importing keeps your local alias and archive status. Agents assigned to the project gain access to its connected repositories.</p>
    <div className="hub-actions">
      <select aria-label="GitHub installation" value={filter} onChange={e => setFilter(e.target.value)}>
        <option value="">All installations</option>
        {sources.map(s => <option key={s.key} value={s.key}>{s.app.name} · {s.installation.account}</option>)}
      </select>
      <select aria-label="Link project" value={target} onChange={e => setTarget(e.target.value)}>
        <option value="">No project</option>
        {catalog.data?.projects.filter(p => p.isActive).map(p => <option key={p.name}>{p.name}</option>)}
      </select>
    </div>
    {target && <p className="hub-muted">Agents in {target} · {catalog.data?.projects.find(p => p.name === target)?.agents.join(', ') || 'None assigned yet'}</p>}
    <input type="search" aria-label="Search GitHub repositories" placeholder="Search owner/repository" value={query} onChange={e => setQuery(e.target.value)} />
    {catalog.error && <p role="alert">{catalog.error}</p>}
    {message && <p role="status">{message}</p>}
    {!matches.length && <p>No accessible repositories match.</p>}
    {matches.slice(0, limit).map(({ key, app, installation, repo }) => {
      const id = key + '/' + repo.id
      const byId = catalog.data?.repositories.find(r => r.gitHubRepositoryId === repo.id)
      const byName = catalog.data?.repositories.find(r => r.fullName.toLowerCase() === repo.fullName.toLowerCase())
      const conflict = byName && (byName.gitHubRepositoryId != null ? byName.gitHubRepositoryId !== repo.id : !!byId)
      const saved = byId ?? byName
      const same = saved?.gitHubRepositoryId === repo.id && saved.gitHubAppId === app.appId &&
        saved.gitHubInstallationId === installation.id && saved.fullName === repo.fullName
      const linked = same && (!target || catalog.data?.projects.some(p => p.name === target && p.repositories.includes(saved.name)))
      const switchApp = !!saved?.gitHubAppId && !same
      return <div className="hub-row" key={id}>
        <div><strong>{repo.fullName}</strong><small>{app.name} · {repo.private ? 'Private' : 'Public'} · {repo.defaultBranch}{repo.archived && ' · Archived on GitHub'}</small></div>
        <button className="btn btn-s" disabled={conflict || linked || busy || !catalog.data}
          onClick={() => { if (switchApp && pending !== id) setPending(id); else void add(app.appId, installation.id, repo) }}>
          {conflict ? 'Name conflict' : linked ? 'Imported' : switchApp ? pending === id ? 'Confirm change' : 'Change connection' : same ? 'Link' : 'Import'}
        </button>
      </div>
    })}
    {matches.length > limit && <button className="btn" onClick={() => setLimit(limit + 20)}>Show more</button>}
  </section>
}
