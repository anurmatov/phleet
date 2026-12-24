import { useEffect, useState } from 'react'
import type { FormEvent } from 'react'
import { apiGet, apiSend, errorMessage } from '../utils'

const PATH = '/api/consultation/tokens'

interface TokenMetadata {
  id: string
  label: string
  agentIds: number[]
  mirrorTelegram: boolean
  telegramChatId: string | null
  createdAt: string
  lastUsedAt: string | null
  revokedAt: string | null
}

interface TokenList {
  tokens: TokenMetadata[]
  agents: { id: number; name: string; isEnabled: boolean }[]
}

export default function ConsultationTokensSection() {
  const [data, setData] = useState<TokenList>()
  const [label, setLabel] = useState('')
  const [agentIds, setAgentIds] = useState<number[]>([])
  const [mirror, setMirror] = useState(false)
  const [chatId, setChatId] = useState('')
  const [reveal, setReveal] = useState('')
  const [copied, setCopied] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')

  useEffect(() => {
    const controller = new AbortController()
    apiGet<TokenList>(PATH, { signal: controller.signal }).then(setData).catch(e => {
      if (!controller.signal.aborted) setError(errorMessage(e))
    })
    return () => controller.abort()
  }, [])

  async function create(e: FormEvent) {
    e.preventDefault()
    setError('')
    setBusy(true)
    setReveal('')
    setCopied('')
    try {
      const result = await apiSend<{ token: string; metadata: TokenMetadata }>(PATH, 'POST', {
        label, agentIds, mirrorTelegram: mirror, telegramChatId: mirror ? chatId.trim() : null,
      })
      setReveal(result.token)
      setData(previous => previous && { ...previous, tokens: [result.metadata, ...previous.tokens] })
      setLabel('')
      setAgentIds([])
      setMirror(false)
      setChatId('')
    } catch (e) { setError(errorMessage(e)) }
    finally { setBusy(false) }
  }

  async function revoke(id: string) {
    setError('')
    setBusy(true)
    setReveal('')
    try {
      await apiSend(`${PATH}/${encodeURIComponent(id)}`, 'DELETE')
      setData(previous => previous && { ...previous, tokens: previous.tokens.map(t => t.id === id ? { ...t, revokedAt: new Date().toISOString() } : t) })
    } catch (e) { setError(errorMessage(e)) }
    finally { setBusy(false) }
  }

  async function copy(value: string, what: string) {
    try {
      await navigator.clipboard.writeText(value)
      setCopied(what)
    } catch {
      setError('Clipboard unavailable. Select and copy the text manually.')
    }
  }

  const snippet = reveal && JSON.stringify({
    mcpServers: { consultation: { type: 'http', url: 'http://localhost:3300/mcp', headers: { Authorization: `Bearer ${reveal}` } } },
  }, null, 2)

  return (
    <section className="cred-section">
      <div className="cred-section-header"><h2 className="cred-section-title">Consultation tokens</h2></div>
      {error && <p role="alert">{error}</p>}
      <form onSubmit={create}>
        <label className="config-row">Label
          <input className="config-input" value={label} onChange={e => setLabel(e.target.value)} maxLength={120} required />
        </label>
        <label className="config-row">Target agents
          <select className="config-input" multiple value={agentIds.map(String)}
            onChange={e => setAgentIds(Array.from(e.target.selectedOptions, o => Number(o.value)))} required>
            {data?.agents.filter(a => a.isEnabled).map(a => <option value={a.id} key={a.id}>{a.name}</option>)}
          </select>
        </label>
        <label><input type="checkbox" checked={mirror} onChange={e => setMirror(e.target.checked)} /> Mirror to Telegram</label>
        {mirror && <label className="config-row">Telegram chat ID
          <input className="config-input" value={chatId} onChange={e => setChatId(e.target.value)} required />
        </label>}
        <div className="cred-card-actions">
          <button className="wfd-cancel-btn" disabled={busy || !data}>Create token</button>
        </div>
      </form>
      {reveal && <div className="cred-card">
        <p>Copy this token now. It won’t be shown again.</p>
        <input className="config-input" aria-label="New consultation token" value={reveal} readOnly />
        <button className="wfd-cancel-btn" onClick={() => void copy(reveal, 'token')}>Copy token</button>
        <label className="config-row">MCP client config (use a local endpoint or SSH tunnel)
          <textarea className="config-input" rows={9} value={snippet} readOnly />
        </label>
        <div className="cred-card-actions">
          <button className="wfd-cancel-btn" onClick={() => void copy(snippet, 'config')}>Copy MCP config</button>
          <button className="wfd-cancel-btn" onClick={() => { setReveal(''); setCopied('') }}>Done</button>
        </div>
        {copied && <span role="status">Copied {copied}</span>}
      </div>}
      {data && data.tokens.length > 0 && <div className="table-scroll"><table className="data-table">
        <thead><tr><th>Label</th><th>Agents</th><th>Telegram</th><th>Created</th><th>Last used</th><th>Status</th></tr></thead>
        <tbody>{data.tokens.map(t => <tr key={t.id}>
          <td>{t.label}</td>
          <td>{t.agentIds.map(id => data.agents.find(a => a.id === id)?.name ?? 'Removed agent').join(', ')}</td>
          <td>{t.mirrorTelegram ? t.telegramChatId : 'Off'}</td>
          <td>{new Date(t.createdAt).toLocaleString()}</td>
          <td>{t.lastUsedAt ? new Date(t.lastUsedAt).toLocaleString() : 'Never'}</td>
          <td>{t.revokedAt ? 'Revoked' : <button className="wfd-cancel-btn" disabled={busy}
            aria-label={`Revoke ${t.label}`} onClick={() => void revoke(t.id)}>Revoke</button>}</td>
        </tr>)}</tbody>
      </table></div>}
    </section>
  )
}
