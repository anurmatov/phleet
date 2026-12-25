import { useEffect, useState } from 'react'
import { apiGet, apiSend, errorMessage } from '../utils'

type Skill = { name: string; description: string; currentVersion: number; isActive: boolean }
type Version = { versionNumber: number; description: string; content: string }
type Detail = { name: string; currentVersion: number; isActive: boolean; versions: Version[] }
type Assignment = { assigned: string[]; status: string }
type SyncResult = { sync?: { agent: string; status: string }[] }

const labels: Record<string, string> = {
  synced: 'Synced', rollout_required: 'Rollout required', not_running: 'Container unavailable',
  not_synced: 'Not synced',
}
const skillPath = (name: string) => `/api/skills/${encodeURIComponent(name)}`
const agentPath = (name: string) => `/api/agents/${encodeURIComponent(name)}/skills`

export default function SkillsView({ agents }: { agents: string[] }) {
  const [skills, setSkills] = useState<Skill[]>([])
  const [selection, setSelection] = useState('')
  const [detail, setDetail] = useState<Detail | null>(null)
  const [name, setName] = useState('')
  const [description, setDescription] = useState('')
  const [content, setContent] = useState('')
  const [agent, setAgent] = useState('')
  const [assignment, setAssignment] = useState<Assignment | null>(null)
  const [revision, setRevision] = useState(0)
  const [detailRevision, setDetailRevision] = useState(0)
  const [busy, setBusy] = useState(false)
  const [notice, setNotice] = useState('')
  const [error, setError] = useState('')

  useEffect(() => {
    let current = true
    apiGet<Skill[]>('/api/skills').then(value => { if (current) setSkills(value) })
      .catch(e => { if (current) setError(errorMessage(e)) })
    return () => { current = false }
  }, [revision])

  useEffect(() => {
    let current = true
    setDetail(null)
    if (selection) apiGet<Detail>(skillPath(selection)).then(value => {
      if (!current) return
      const active = value.versions.find(v => v.versionNumber === value.currentVersion)
      setDetail(value)
      setDescription(active?.description ?? '')
      setContent(active?.content ?? '')
    }).catch(e => { if (current) setError(errorMessage(e)) })
    return () => { current = false }
  }, [detailRevision, selection])

  useEffect(() => {
    let current = true
    setAssignment(null)
    if (agent) apiGet<Assignment>(agentPath(agent)).then(value => { if (current) setAssignment(value) })
      .catch(e => { if (current) setError(errorMessage(e)) })
    return () => { current = false }
  }, [agent, revision])

  async function mutate(path: string, method: 'POST' | 'PATCH' | 'PUT' | 'DELETE', body?: unknown) {
    setBusy(true)
    setError('')
    setNotice('')
    try {
      const result = await apiSend<SyncResult>(path, method, body)
      setNotice(result.sync?.map(s => `${s.agent}: ${labels[s.status] ?? s.status}`).join(' · ') || 'Saved')
      setRevision(n => n + 1)
      if (path.startsWith('/api/skills/')) setDetailRevision(n => n + 1)
      if (path === '/api/skills' && method === 'POST') setSelection(name)
    } catch (e) {
      setError(errorMessage(e))
    } finally {
      setBusy(false)
    }
  }

  return <section aria-label="Skills">
    <h2>Skills</h2>
    {error && <p role="alert">{error}</p>}
    {notice && <p role="status">{notice}</p>}
    <fieldset disabled={busy} className="config-section">
      <legend>Playbooks</legend>
      <label>Skill <select value={selection} onChange={e => {
        setSelection(e.target.value)
        if (!e.target.value) { setName(''); setDescription(''); setContent('') }
      }}>
        <option value="">New skill</option>
        {skills.map(s => <option key={s.name} value={s.name}>{s.name}{!s.isActive ? ' (archived)' : ''}</option>)}
      </select></label>
      {(!selection || detail?.name === selection) && <form onSubmit={e => {
        e.preventDefault()
        void mutate(selection ? skillPath(selection) : '/api/skills', selection ? 'PATCH' : 'POST',
          selection ? { description, content } : { name, description, content })
      }}>
        {!selection && <label className="config-row">Slug <input required maxLength={64} value={name} onChange={e => setName(e.target.value)} /></label>}
        <label className="config-row">Trigger <input required maxLength={160} value={description} onChange={e => setDescription(e.target.value)} /></label>
        <label className="config-row">Playbook Markdown <textarea rows={10} value={content} onChange={e => setContent(e.target.value)} /></label>
        <button type="submit" disabled={detail?.isActive === false} className="config-save-btn">Save skill</button>
      </form>}
      {detail && <div>
        {detail.isActive && <button type="button" onClick={() => {
          if (window.confirm(`Archive ${detail.name} and remove it from all agents?`))
            void mutate(skillPath(detail.name), 'DELETE')
        }}>Archive skill</button>}
        {detail.versions.map(v => <details key={v.versionNumber}>
          <summary>Version {v.versionNumber}{v.versionNumber === detail.currentVersion ? ' (current)' : ''}</summary>
          <p>{v.description}</p><pre style={{ whiteSpace: 'pre-wrap' }}>{v.content}</pre>
          {detail.isActive && v.versionNumber !== detail.currentVersion && <button type="button"
            onClick={() => void mutate(`${skillPath(detail.name)}/rollback`, 'POST', { version: v.versionNumber })}>Roll back to this version</button>}
        </details>)}
      </div>}
    </fieldset>
    <fieldset disabled={busy} className="config-section">
      <legend>Agent assignments</legend>
      <label>Agent <select value={agent} onChange={e => setAgent(e.target.value)}>
        <option value="">Select an agent</option>
        {agents.map(a => <option key={a}>{a}</option>)}
      </select></label>
      {assignment && <>
        <p>{labels[assignment.status] ?? assignment.status}</p>
        {skills.filter(s => s.isActive).map(skill => {
          const assigned = assignment.assigned.includes(skill.name)
          return <label className="config-row" key={skill.name}>
            <input type="checkbox" checked={assigned} onChange={() => void mutate(
              `${agentPath(agent)}/${encodeURIComponent(skill.name)}`, assigned ? 'DELETE' : 'PUT')} />
            {skill.name}
          </label>
        })}
      </>}
    </fieldset>
  </section>
}
