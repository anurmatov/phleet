import { useState } from 'react'
import type { ComponentProps } from 'react'
import type { MemoryListItem } from '../types'
import { apiSend, errorMessage } from '../utils'
import { useCatalogData, type Catalog, type Project } from '../projects'
import Icon from './Icon'
import ProjectContextsView from './ProjectContextsView'
import MemoryContentView from './MemoryContentView'

type Props = ComponentProps<typeof ProjectContextsView> & { project: string }
const tabs = ['Overview', 'Agents', 'Repositories', 'Context', 'Memory'] as const

function ProjectMemory({ name }: { name: string }) {
  const { data, loading, error, reload } = useCatalogData<MemoryListItem[]>('/api/memory')
  const [selected, select] = useState('')
  const entries = data?.filter(m => m.project?.toLowerCase() === name.toLowerCase()) ?? []
  if (selected) return <>
    <button className="btn" onClick={() => select('')}>← Project memories</button>
    <MemoryContentView id={selected} onDeleted={() => { select(''); reload() }} onSaved={reload} />
  </>
  if (error || loading || !entries.length)
    return <p className="hub-muted">{error || (loading ? 'Loading memories…' : 'No memories found for this project.')}</p>
  return entries.map(m => <button className="hub-row" key={m.id} onClick={() => select(m.id)}>
    <strong>{m.title}</strong><small>{m.type}</small><Icon name="chevronRight" />
  </button>)
}

function ProjectDetails({ project, catalog, state, sizeLimit, change, busy }: {
  project: Project, catalog: Catalog, busy: boolean,
  change: (action: string, value?: string) => Promise<boolean>
} & Pick<Props, 'state' | 'sizeLimit'>) {
  const [tab, setTab] = useState<typeof tabs[number]>('Overview')
  const [description, setDescription] = useState(project.description ?? '')
  const [archive, setArchive] = useState(false)
  const name = project.name
  const agents = tab === 'Agents'
  const assigned = agents ? project.agents : project.repositories
  const options = agents ? catalog.agents : catalog.repositories.map(r => r.name)
  const label = (key: string) => agents ? key : catalog.repositories.find(r => r.name === key)?.fullName ?? key
  function open(target: typeof tabs[number]) {
    if (target === 'Context' && state.expanded !== name) state.toggleExpanded(name)
    setTab(target)
  }
  return <>
    <a href="#projects" className="hub-link">← All projects</a>
    <div className="view-page-header">
      <h1 className="view-page-title">{name}</h1>
      {archive && <button className="btn" onClick={() => setArchive(false)}>Cancel</button>}
      <button className="btn" disabled={busy} onClick={() => {
        if (!archive) setArchive(true)
        else void change(project.isActive ? 'archive' : 'restore').then(() => setArchive(false))
      }}>{archive ? 'Confirm ' : ''}{project.isActive ? 'Archive' : 'Restore'}</button>
    </div>
    <div className="hub-tabs">
      {tabs.map(t => <button key={t} aria-pressed={t === tab} onClick={() => open(t)}>
        {t}{t === 'Agents' ? ' · ' + project.agents.length : t === 'Repositories' ? ' · ' + project.repositories.length : ''}
      </button>)}
    </div>
    {tab === 'Overview' && <>
      <section className="hub-panel">
        <h2>About this project</h2>
        <p className="hub-muted">The description is for your dashboard. Write the instructions agents receive under Context.</p>
        <textarea aria-label="Project description" rows={3} maxLength={500} value={description} onChange={e => setDescription(e.target.value)} />
        <button className="btn" disabled={busy || description === (project.description ?? '')} onClick={() => void change('describe', description)}>Save description</button>
      </section>
      <div className="hub-grid">
        <button className="hub-panel" onClick={() => open('Agents')}><Icon name="agents" /><h2>Agents</h2>
          <p>{project.agents.join(', ') || 'Assign agents to share context and memory.'}</p></button>
        <button className="hub-panel" onClick={() => open('Repositories')}><Icon name="repositories" /><h2>Repositories</h2>
          <p>{project.repositories.map(label).join(', ') || 'Optional · Link a repository when you need one.'}</p></button>
      </div>
    </>}
    {(agents || tab === 'Repositories') && <section className="hub-panel">
      <p className="hub-muted">{agents ? 'Assigning an agent gives it access to project memory and connected repositories. Reprovision for updated instructions.' :
        'Linking an active GitHub repository gives all project agents access. Unlinking removes access unless they share another active project.'}</p>
      {options.length === 0 && <p>No {agents ? 'agents' : 'repositories'} available.</p>}
      {options.map(key => {
        const on = assigned.includes(key)
        return <div className="hub-row" key={key}><strong>{label(key)}</strong>
          <button className="btn btn-s" disabled={busy} onClick={() => void change(agents ? (on ? 'unassign' : 'assign') : (on ? 'unlink' : 'link'), key)}>
            {agents ? (on ? 'Unassign' : 'Assign') : (on ? 'Unlink' : 'Link')}
          </button>
        </div>
      })}
      {!agents && <a className="hub-link" href={`#repositories/${encodeURIComponent(name)}`}>Import from GitHub →</a>}
    </section>}
    {tab === 'Context' && <ProjectContextsView state={state} sizeLimit={sizeLimit} only={name} />}
    {tab === 'Memory' && <ProjectMemory name={name} />}
  </>
}

export default function ProjectsView({ project, state, sizeLimit }: Props) {
  const { data, error, loading, reload } = useCatalogData<Catalog>('/api/projects')
  const [name, setName] = useState('')
  const [description, setDescription] = useState('')
  const [creating, setCreating] = useState(false)
  const [showArchived, setShowArchived] = useState(false)
  const [busy, setBusy] = useState(false)
  const [fault, setFault] = useState('')
  const selected = data?.projects.find(p => p.name === project)
  async function change(action: string, value?: string) {
    setBusy(true)
    setFault('')
    try {
      await apiSend('/api/projects', 'POST', { action, name: action === 'create' ? name : project, value })
      reload()
      state.reload()
      if (action === 'create') {
        setCreating(false)
        location.hash = 'projects/' + encodeURIComponent(name)
        setName('')
        setDescription('')
      }
      return true
    } catch (e) {
      setFault(errorMessage(e))
      return false
    } finally { setBusy(false) }
  }
  const list = data?.projects.filter(p => showArchived || p.isActive)
  return <div className="view-page hub">
    {(error || fault) && <p className="hub-error" role="alert">{error || fault}</p>}
    {project ? (selected && data ? <ProjectDetails key={project} project={selected} catalog={data} change={change} busy={busy || loading} state={state} sizeLimit={sizeLimit} /> :
      <p>{loading ? 'Loading project…' : 'Project unavailable.'} <a href="#projects">All projects</a></p>) : <>
      <div className="view-page-header">
        <h1 className="view-page-title">Projects</h1>
        <button className="btn" onClick={() => setShowArchived(!showArchived)}>{showArchived ? 'Hide archived' : 'Show archived'}</button>
        <button className="btn btn-primary" onClick={() => setCreating(!creating)}>{creating ? 'Cancel' : 'New project'}</button>
      </div>
      {creating && <form className="hub-panel" onSubmit={e => { e.preventDefault(); void change('create', description) }}>
        <label>Project name<input required maxLength={100} value={name} onChange={e => setName(e.target.value)} placeholder="weekend-trips" /></label>
        <label>Description (optional)<textarea rows={2} maxLength={500} value={description} onChange={e => setDescription(e.target.value)} /></label>
        <button className="btn btn-primary" disabled={busy || !/^[a-zA-Z0-9_-]+$/.test(name)}>Create project</button>
      </form>}
      {loading && !data && <p>Loading projects…</p>}
      {list?.length === 0 && <p className="hub-muted">Create a project for a shared goal. You can add agents, context and repositories later.</p>}
      <div className="hub-grid">{list?.map(p => <a className="hub-panel" href={`#projects/${encodeURIComponent(p.name)}`} key={p.name}>
        <h2><Icon name="contexts" /> {p.name} {!p.isActive && <small>Archived</small>}</h2>
        {p.description && <p>{p.description}</p>}
        <small>{p.agents.length} agents · {p.repositories.length} repos · Context v{p.currentVersion}</small>
      </a>)}</div>
      <a className="hub-link" href="#project-contexts">Browse all context versions →</a>
    </>}
  </div>
}
