import { useEffect, useState } from 'react'
import { agentSkillsPath, setSkillAssignment, skillStatus, type SkillAssignment } from '../skills'
import { apiGet, errorMessage } from '../utils'
import type { useSkills } from '../hooks/useSkills'
import FieldHint from './FieldHint'

export default function AgentSkillsPanel({ agent, catalog }: {
  agent: string; catalog: ReturnType<typeof useSkills>
}) {
  const [assignment, setAssignment] = useState<SkillAssignment | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')

  useEffect(() => {
    let current = true
    apiGet<SkillAssignment>(agentSkillsPath(agent)).then(value => { if (current) setAssignment(value) })
      .catch(e => { if (current) setError(errorMessage(e)) })
    return () => { current = false }
  }, [agent])

  async function toggle(slug: string, add: boolean) {
    if (!assignment) return
    setBusy(true)
    setError('')
    try {
      const result = await setSkillAssignment(agent, slug, add)
      setAssignment({
        assigned: add ? [...assignment.assigned, slug] : assignment.assigned.filter(s => s !== slug),
        status: result.sync?.find(s => s.agent === agent)?.status ?? 'not_synced',
      })
      catalog.reload()
    } catch (e) {
      setError(errorMessage(e))
    } finally {
      setBusy(false)
    }
  }

  const active = catalog.items.filter(s => s.isActive)
  return <>
    <FieldHint>Changes save immediately and apply on the next turn without reprovisioning once <code>/app/skills</code> is mounted.</FieldHint>
    {(catalog.error || error) && <p role="alert" className="config-feedback config-feedback-error">{error || catalog.error}</p>}
    {!assignment && !error && <div className="config-loading">Loading assignments…</div>}
    {assignment && <>
      <p role="status">{skillStatus(assignment.status)}</p>
      {catalog.loading && <div className="config-loading">Loading skills…</div>}
      {!catalog.loading && !catalog.error && active.length === 0 && <p>No active skills.</p>}
      {active.map(skill => <div className="config-field" key={skill.name}>
        <label className="config-field config-field-checkbox">
          <input type="checkbox" checked={assignment.assigned.includes(skill.name)} disabled={busy || catalog.loading}
            onChange={e => void toggle(skill.name, e.target.checked)} />
          <span className="config-label">{skill.name}</span>
        </label>
        <FieldHint>{skill.description}</FieldHint>
      </div>)}
    </>}
  </>
}
