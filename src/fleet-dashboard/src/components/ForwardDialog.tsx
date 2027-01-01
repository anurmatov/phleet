import { useEffect, useRef, useState, type FormEvent } from 'react'
import {
  MAX_FORWARD_NOTE_CHARS, errorCode, forwardBody, forwardProblem, forwardsPath, newIdentifier, openBody, readOpen,
  type ChatAgent, type Refusal,
} from '../chatProtocol'
import type { RoomThread } from '../chatRooms'
import { apiFetch } from '../utils'
import Modal from './Modal'

/** The message to pass on: where it is, and how it starts. */
export interface Forwarding { conversationId: string; eventId: string; who: string; text: string }

/** One chat it can go to. An agent's may not exist yet, so it is opened first. */
interface Target { ref: string; name: string; note: string; conversationId?: string }

async function post(path: string, body: unknown): Promise<{ refusal: Refusal; body: unknown }> {
  let httpStatus = 0
  let answer: unknown = null
  try {
    const response = await apiFetch(path, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) })
    httpStatus = response.status
    try { answer = await response.json() } catch { /* no body, or not JSON: the status decides */ }
  } catch { /* nothing answered */ }
  return { refusal: { httpStatus, code: errorCode(answer) }, body: answer }
}

/** Forward one message to a room or an agent, with a note or without (#996). */
export default function ForwardDialog({ message, rooms, agents, clientInstanceId, onClose, onForwarded }: {
  message: Forwarding
  /** As in the chat list. */
  rooms: readonly RoomThread[]
  agents: readonly ChatAgent[]
  clientInstanceId: string
  onClose: () => void
  onForwarded: (name: string) => void
}) {
  const targets: Target[] = [
    ...rooms.map(({ agent, room, conversationId }) => ({ ref: agent, name: room.title, note: 'room', conversationId })),
    ...agents.map(({ agentName, displayName }) => ({ ref: agentName, name: displayName, note: displayName === agentName ? '' : agentName })),
  ]
  const [chosen, setChosen] = useState('')
  const [note, setNote] = useState('')
  // Kept for as long as the same thing is sent, so trying again cannot send it twice.
  const [submissionId, setSubmissionId] = useState(() => newIdentifier())
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const target = targets.find(({ ref }) => ref === chosen)
  // The page can take the dialog away while a chat is being opened: nothing is sent after that.
  const gone = useRef(false)
  useEffect(() => {
    gone.current = false
    return () => { gone.current = true }
  }, [])

  async function send(event: FormEvent) {
    event.preventDefault()
    if (busy || !target) return
    setBusy(true)
    setError('')
    let { conversationId } = target
    if (!conversationId) {
      const opened = await post('/v1/conversations', openBody(target.ref, clientInstanceId))
      if (gone.current) return
      conversationId = (opened.refusal.httpStatus === 200 && readOpen(opened.body)) || undefined
      if (!conversationId) { setBusy(false); setError(forwardProblem(opened.refusal)); return }
    }
    const { refusal } = await post(forwardsPath(conversationId), forwardBody(submissionId, message.conversationId, message.eventId, note))
    setBusy(false)
    if (refusal.httpStatus >= 200 && refusal.httpStatus <= 299) onForwarded(target.name)
    else setError(forwardProblem(refusal))
  }

  return (
    // Not closed by hand while it is being sent: opened again, it would be sent as another message.
    <Modal label="Forward message" overlayClassName="ct-overlay" className="ct-confirm chat-forward" onClose={() => { if (!busy) onClose() }}>
      <form onSubmit={send}>
        <h2>Forward message</h2>
        <div className="chat-quote chat-forward-message">
          <span className="chat-quote-who">{message.who}</span>
          <span className="chat-quote-text">{message.text}</span>
        </div>
        <div className="chat-forward-targets" role="radiogroup" aria-label="Forward to">
          {targets.map(({ ref, name, note: about }) => (
            <label key={ref} className="chat-forward-target">
              <input type="radio" name="forward-to" checked={ref === chosen} disabled={busy}
                onChange={() => { setChosen(ref); setSubmissionId(newIdentifier()) }} />
              <span>{name}</span>
              {about && <span className="device-row-meta">({about})</span>}
            </label>
          ))}
        </div>
        <textarea className="config-input chat-forward-note" rows={2} value={note} maxLength={MAX_FORWARD_NOTE_CHARS} disabled={busy}
          aria-label="Note" placeholder="Add a note (optional)"
          onChange={event => { setNote(event.target.value); setSubmissionId(newIdentifier()) }} />
        {error && <p className="chat-forward-error" role="alert">{error}</p>}
        <div className="ct-buttons">
          <button type="button" className="btn" disabled={busy} onClick={onClose}>Cancel</button>
          <button type="submit" className="btn btn-primary" disabled={busy || !target}>{busy ? 'Forwarding…' : 'Forward'}</button>
        </div>
      </form>
    </Modal>
  )
}
