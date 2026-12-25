import { useEffect, useState } from 'react'
import type { useSkills } from '../hooks/useSkills'
import { sizeCell, utf8Bytes } from '../sizeMeter'
import { setSkillAssignment, skillPath, skillStatus, type SkillSummary, type SkillSyncResult } from '../skills'
import { apiGet, apiSend, errorMessage } from '../utils'
import FieldHint from './FieldHint'
import Icon from './Icon'
import MarkdownEditor from './MarkdownEditor'
import SizeCellView from './SizeCellView'
import SizeMeter from './SizeMeter'
import VersionCompare, { CompareButton, openFromRow } from './VersionCompare'

type Draft = { description: string; content: string }
type Version = Draft & { versionNumber: number; createdAt: string }
type Detail = { currentVersion: number; versions: Version[] }

const limit = 64 * 1024
const empty: Draft = { description: '', content: '' }
const validSlug = (value: string) => /^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$/.test(value)
const fits = ({ description, content }: Draft) => description.trim() !== '' &&
  !/[\p{Cc}\u2028\u2029]/u.test(description) && utf8Bytes(content) <= limit
const syncFeedback = (result: SkillSyncResult, fallback: string) =>
  result.sync?.map(s => `${s.agent}: ${skillStatus(s.status)}`).join(' · ') || fallback

function SkillFields({ draft, change, disabled, rows }: {
  draft: Draft; change: (next: Draft) => void; disabled: boolean; rows: number
}) {
  return <>
    <label className="wfd-form-row config-label">
      Trigger
      <input className="config-input" maxLength={160} disabled={disabled}
        value={draft.description} onChange={e => change({ ...draft, description: e.target.value })} />
    </label>
    <div className="config-label">Playbook Markdown</div>
    <MarkdownEditor className="instr-editor" aria-label="Playbook Markdown" rows={rows} disabled={disabled}
      value={draft.content} onChange={e => change({ ...draft, content: e.target.value })} />
    <SizeMeter text={draft.content} limit={limit} kind="skill" />
  </>
}

function SkillDetail({ skill, agents, reload, archiving }: {
  skill: SkillSummary; agents: string[]; reload: () => void; archiving: boolean
}) {
  const [detail, setDetail] = useState<Detail | null>(null)
  const [draft, setDraft] = useState<Draft | null>(null)
  const [chosen, setChosen] = useState<number | null>(null)
  const [rollback, setRollback] = useState<number | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [feedback, setFeedback] = useState('')
  const path = skillPath(skill.name)

  useEffect(() => {
    let current = true
    apiGet<Detail>(path).then(value => { if (current) setDetail(value) })
      .catch(e => { if (current) setError(errorMessage(e)) })
    return () => { current = false }
  }, [path, skill.currentVersion])

  const current = detail?.versions.find(v => v.versionNumber === detail.currentVersion)
  const edit = draft ?? current ?? empty
  const dirty = !!current && (edit.description !== current.description || edit.content !== current.content)
  const disabled = !skill.isActive || busy || archiving || detail?.currentVersion !== skill.currentVersion

  async function mutate(write: () => Promise<SkillSyncResult>, success: string, newVersion = false) {
    setBusy(true)
    setError('')
    setFeedback('')
    setRollback(null)
    try {
      const result = await write()
      setFeedback(syncFeedback(result, success))
      reload()
      if (newVersion) setDraft(null)
    } catch (e) {
      setError(errorMessage(e))
    } finally {
      setBusy(false)
    }
  }

  const assigned = skill.agents ?? []
  const agentNames = [...new Set([...agents, ...assigned])].sort()
  return <div className="instr-detail">
    {!detail && !error && <div className="config-loading">Loading…</div>}
    {detail && <div className="instr-body">
      <div className="instr-editor-col">
        <SkillFields draft={edit} change={setDraft} disabled={disabled} rows={20} />
        <div className="instr-save-row">
          <button className="config-save-btn" disabled={disabled || !dirty || !fits(edit)}
            onClick={() => void mutate(() => apiSend(path, 'PATCH', {
              description: edit.description, content: edit.content,
            }), 'Saved', true)}>Save</button>
          <button className="wfd-cancel-btn" disabled={disabled || !dirty} onClick={() => setDraft(null)}>Revert</button>
        </div>
      </div>
      <div className="instr-history-col">
        <div className="config-field">
          <div className="config-label">Assigned agents</div>
          {agentNames.length === 0 && <p>No agents available.</p>}
          {agentNames.map(agent => <label key={agent} className="config-field config-field-checkbox">
            <input type="checkbox" disabled={disabled} checked={assigned.includes(agent)}
              onChange={e => {
                const add = e.target.checked
                void mutate(() => setSkillAssignment(agent, skill.name, add), 'Assignment saved')
              }} />
            {agent}
          </label>)}
        </div>
        <div className="config-label">Version history</div>
        <div className="instr-version-list">
          {detail.versions.map(v => {
            const isCurrent = v.versionNumber === detail.currentVersion
            return <div key={v.versionNumber} className={`instr-version-item${isCurrent ? ' current' : ''}`}
              onClick={e => openFromRow(e, () => setChosen(v.versionNumber))}>
              <div className="instr-version-header">
                <span className="instr-version-num">v{v.versionNumber}</span>
                {isCurrent && <span className="instr-current-badge">current</span>}
                <CompareButton version={v.versionNumber} onOpen={() => setChosen(v.versionNumber)} />
                {skill.isActive && !isCurrent && <button
                  className={`instr-rollback-btn${rollback === v.versionNumber ? ' confirming' : ''}`}
                  disabled={disabled} onBlur={() => setRollback(null)} onClick={e => {
                    e.stopPropagation()
                    if (rollback === v.versionNumber)
                      void mutate(() => apiSend(`${path}/rollback`, 'POST', { version: v.versionNumber }), 'Rolled back', true)
                    else setRollback(v.versionNumber)
                  }}>{rollback === v.versionNumber ? 'confirm rollback?' : 'rollback'}</button>}
              </div>
              <div className="instr-version-meta">{v.createdAt}</div>
              <div className="instr-version-reason">{v.description}</div>
            </div>
          })}
        </div>
      </div>
      {chosen !== null && <VersionCompare name={skill.name} current={detail.currentVersion} chosen={chosen}
        versions={detail.versions.map(v => ({
          number: v.versionNumber, content: v.content, when: v.createdAt, reason: v.description,
        }))} format="text" onClose={() => setChosen(null)} />}
    </div>}
    {error && <p role="alert" className="config-feedback config-feedback-error">{error}</p>}
    {feedback && <p role="status" className="config-feedback config-feedback-success">{feedback}</p>}
  </div>
}

export default function SkillsView({ agents, catalog }: { agents: string[]; catalog: ReturnType<typeof useSkills> }) {
  const [selection, setSelection] = useState('')
  const [showArchived, setShowArchived] = useState(false)
  const [showNew, setShowNew] = useState(false)
  const [slug, setSlug] = useState('')
  const [draft, setDraft] = useState<Draft>(empty)
  const [confirm, setConfirm] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [feedback, setFeedback] = useState('')
  const { items, loading, reload } = catalog
  const active = items.filter(s => s.isActive)
  const archived = items.length - active.length
  const displayed = showArchived ? items : active

  async function mutate(archive?: string) {
    setBusy(true)
    setConfirm('')
    setError('')
    setFeedback('')
    try {
      if (archive) {
        const result = await apiSend<SkillSyncResult>(skillPath(archive), 'DELETE')
        setFeedback(syncFeedback(result, `Archived ${archive}`))
      } else {
        await apiSend('/api/skills', 'POST', { name: slug, ...draft })
        setSelection(slug)
        setShowNew(false)
        setSlug('')
        setDraft(empty)
      }
      reload()
    } catch (e) {
      setError(errorMessage(e))
    } finally {
      setBusy(false)
    }
  }

  return <div className="view-page">
    <div className="view-page-header">
      <h1 className="view-page-title">Skills <span className="section-count">{active.length} active · {archived} archived</span></h1>
      <div style={{ display: 'flex', gap: 8, alignItems: 'center' }}>
        {archived > 0 && <button className="wfd-cancel-btn" aria-pressed={showArchived}
          onClick={() => setShowArchived(s => !s)}>{showArchived ? 'Hide archived' : `Show archived (${archived})`}</button>}
        <button className="icon-btn completed-refresh-btn" disabled={loading} onClick={reload}
          title="Refresh skills" aria-label="Refresh skills"><Icon name="refresh" /></button>
        <button className={`btn view-page-action${showNew ? '' : ' btn-primary'}`} disabled={busy}
          onClick={() => { setShowNew(s => !s); setError('') }}>
          {showNew ? 'Cancel' : <><Icon name="plus" size={16} />New skill</>}
        </button>
      </div>
    </div>
    {showNew && <form className="wfd-new-form" onSubmit={e => { e.preventDefault(); void mutate() }}>
      <div className="wfd-new-form-title">New skill</div>
      <div className="wfd-new-form-fields">
        <div className="wfd-form-row">
          <label className="config-label" htmlFor="new-skill-slug">Slug</label>
          <FieldHint>Use lowercase letters, numbers and hyphens (e.g. <code>review-patch</code>).</FieldHint>
          <input id="new-skill-slug" className="config-input" maxLength={64} required disabled={busy}
            value={slug} onChange={e => setSlug(e.target.value)} />
          {slug && !validSlug(slug) && <div className="wfd-field-error">Start and end with a lowercase letter or number.</div>}
        </div>
        <div className="wfd-form-row"><SkillFields draft={draft} change={setDraft} disabled={busy} rows={8} /></div>
      </div>
      <div className="wfd-new-form-actions">
        <button className="config-save-btn" disabled={busy || !validSlug(slug) || !fits(draft)}>Create</button>
        <button className="wfd-cancel-btn" type="button" disabled={busy}
          onClick={() => { setShowNew(false); setError('') }}>Cancel</button>
      </div>
    </form>}
    {(catalog.error || error) && <p role="alert" className="config-feedback config-feedback-error">{error || catalog.error}</p>}
    {feedback && <p role="status" className="config-feedback config-feedback-success">{feedback}</p>}
    {loading && items.length === 0 && <div className="view-empty">Loading…</div>}
    {!loading && !catalog.error && displayed.length === 0 && <div className="view-empty">No {showArchived ? '' : 'active '}skills.</div>}
    <div className="instructions-list">
      {displayed.map(skill => {
        const open = selection === skill.name
        const assigned = skill.agents ?? []
        return <div key={skill.name} className={`instr-row${!skill.isActive ? ' wfd-row-inactive' : ''}`}>
          <div className="instr-header" onClick={() => { setSelection(open ? '' : skill.name); setConfirm('') }}>
            <button className="instr-name skill-name" aria-expanded={open}>
              {skill.name}
              <span className="skill-trigger" title={skill.description ?? undefined}>{skill.description}</span>
            </button>
            <span className="instr-meta">
              <span className="instr-version">v{skill.currentVersion}</span>
              <span className="instr-total">{skill.totalVersions ?? '—'} versions</span>
              <span className={`wfd-active-badge ${skill.isActive ? 'active' : 'inactive'}`}>{skill.isActive ? 'active' : 'archived'}</span>
              <span className="instr-agents" title={assigned.join(', ')}>{assigned.length} agent{assigned.length !== 1 ? 's' : ''}</span>
              <SizeCellView cell={sizeCell(skill.currentBytes, undefined)} />
            </span>
            {skill.isActive && <div className="wfd-row-actions" onClick={e => e.stopPropagation()}>
              <button className={`wfd-toggle-btn${confirm === skill.name ? ' confirming' : ''}`} disabled={busy}
                onBlur={() => setConfirm('')} onClick={() => {
                  if (confirm === skill.name) void mutate(skill.name)
                  else setConfirm(skill.name)
                }}>{confirm === skill.name ? 'confirm archive?' : 'archive'}</button>
            </div>}
            <span className={`history-toggle${open ? ' open' : ''}`}><Icon name="chevronDown" size={18} /></span>
          </div>
          {open && <SkillDetail skill={skill} agents={agents} reload={reload} archiving={busy} />}
        </div>
      })}
    </div>
  </div>
}
