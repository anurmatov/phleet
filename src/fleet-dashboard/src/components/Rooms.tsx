import { useEffect, useState, type FormEvent } from 'react'
import { isUnread } from '../chatActivity'
import { readRoom, type ChatAgent, type RoomInfo, type ThreadSummary } from '../chatProtocol'
import { ROOM_LIMITS, roomChange, roomParticipants, roomProblem, type RoomThread } from '../chatRooms'
import { agoLabel } from '../chatTranscript'
import { readUsers, type UserSummary } from '../session'
import { apiFetch } from '../utils'
import Icon from './Icon'
import Modal from './Modal'
import { SHARED_CONTEXT_WARNING } from './UsersView'

/** A change to a room (#877): null once the chat service made it, or why it did not, in words. */
export async function sendRoomChange(
  method: 'POST' | 'PATCH' | 'PUT' | 'DELETE', path: string, body: unknown, onRoom?: (room: ThreadSummary) => void,
): Promise<string | null> {
  let status = 0
  let answer: unknown = null
  try {
    const response = await apiFetch(path, {
      method, ...(body === null ? {} : { headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) }),
    })
    status = response.status
    try { answer = await response.json() } catch { /* no body, or not JSON: the status decides */ }
  } catch { /* nothing answered */ }
  if (status < 200 || status > 299) return roomProblem(status, answer)
  const room = readRoom(answer)
  if (room) onRoom?.(room)
  return null
}

export function roomPath(conversationId: string): string {
  return `/v1/rooms/${encodeURIComponent(conversationId)}`
}

/** The rooms the person is in, above the agents they can chat with. */
export function RoomsSection({ rooms, selected, seen, now, onChoose, onCreate }: {
  rooms: readonly RoomThread[]
  selected: string
  seen: Readonly<Record<string, number>>
  now: number
  onChoose: (ref: string) => void
  /** Absent for a member: only the owner makes rooms. */
  onCreate?: () => void
}) {
  if (rooms.length === 0 && !onCreate) return null
  return (
    <section className="chat-rooms" aria-label="Rooms">
      <div className="chat-agents-title chat-rooms-title">
        Rooms
        {onCreate && (
          <button type="button" className="icon-btn icon-btn-s" onClick={onCreate} aria-label="New room" title="New room">
            <Icon name="plus" size={16} />
          </button>
        )}
      </div>
      {rooms.map(({ agent: ref, room, ...thread }) => {
        const active = ref === selected
        const unread = !active && isUnread({ agent: ref, ...thread }, seen[ref])
        return (
          <button key={ref} type="button" onClick={() => onChoose(ref)} aria-current={active ? 'true' : undefined}
            className={`chat-agent chat-room${active ? ' active' : ''}${unread ? ' chat-agent--unread' : ''}`}>
            <Icon name="users" size={18} />
            <span className="chat-agent-text">
              <span className="chat-agent-name">{room.title}</span>
              <span className="chat-agent-caption">{roomParticipants(room)}</span>
            </span>
            {room.muted && <span className="chat-room-muted" title="Muted"><Icon name="muted" size={14} /><span className="chat-sr-only">Muted</span></span>}
            <span className="chat-agent-side">
              {thread.lastActivityAt !== null && <span className="chat-agent-ago">{agoLabel(thread.lastActivityAt, now)}</span>}
              {unread && <span className="chat-agent-new" title="New activity"><span className="chat-sr-only">New activity</span></span>}
            </span>
          </button>
        )
      })}
    </section>
  )
}

interface Choice { id: string; name: string; note: string }

/** What can be picked, and whoever is in the room already: leaving one of them out is a choice, not an accident. */
function withPresent(choices: Choice[], present: readonly string[], known: (id: string) => Choice): Choice[] {
  return [...choices, ...present.filter(id => !choices.some(choice => choice.id === id)).map(known)]
}

function Picks({ label, choices, selected, onChange }: {
  label: string
  choices: readonly Choice[]
  selected: readonly string[]
  onChange: (selected: string[]) => void
}) {
  return (
    <div className="users-agent-checks" role="group" aria-label={label}>
      {choices.map(({ id, name, note }) => (
        <label key={id} className="users-agent-check">
          <input type="checkbox" checked={selected.includes(id)}
            onChange={() => onChange(selected.includes(id) ? selected.filter(other => other !== id) : [...selected, id])} />
          <span>{name}</span>
          {note && <span className="device-row-meta">({note})</span>}
        </label>
      ))}
    </div>
  )
}

const NEW_ROOM: RoomInfo = { title: '', agents: [], members: [], muted: false }

/** Create a room, or change or close one. The owner only: the chat service refuses anyone else. */
export function RoomModal({ thread, agents, principalId, onClose, onSaved, onRoomClosed }: {
  /** The room to change; null for a new one. */
  thread: RoomThread | null
  /** The agents with chat turned on. */
  agents: readonly ChatAgent[]
  /** The owner, who is in every room. */
  principalId: string
  onClose: () => void
  onSaved: (room: ThreadSummary) => void
  onRoomClosed: (ref: string) => void
}) {
  const room = thread?.room ?? NEW_ROOM
  const [title, setTitle] = useState(room.title)
  const [members, setMembers] = useState(() => room.members.filter(id => id !== principalId))
  const [names, setNames] = useState(room.agents)
  const [users, setUsers] = useState<UserSummary[]>([])
  const [usersNote, setUsersNote] = useState('Loading people…')
  const [busy, setBusy] = useState(false)
  const [confirmClose, setConfirmClose] = useState(false)
  const [error, setError] = useState('')

  useEffect(() => {
    let left = false
    void (async () => {
      let read: UserSummary[] | null = null
      try {
        const response = await apiFetch('/api/auth/users')
        if (response.ok) read = readUsers(await response.json())
      } catch { /* said below */ }
      if (left) return
      setUsers(read ?? [])
      setUsersNote(read === null ? 'People could not be read. You can still change the rest.'
        : read.some(user => user.role === 'member' && !user.revokedAt) ? '' : 'No members yet. Add them on the Users page.')
    })()
    return () => { left = true }
  }, [])

  const people = withPresent(
    users.filter(user => user.role === 'member' && !user.revokedAt).map(user => ({ id: user.userId, name: user.displayName, note: '' })),
    room.members.filter(id => id !== principalId),
    id => {
      const user = users.find(other => other.userId === id)
      return { id, name: user?.displayName ?? id, note: user?.revokedAt ? 'revoked' : '' }
    },
  )
  const agentChoices = withPresent(
    agents.map(({ agentName, displayName }) => ({ id: agentName, name: displayName, note: displayName === agentName ? '' : agentName })),
    room.agents,
    id => ({ id, name: id, note: 'chat is off' }),
  )
  const tooMany = members.length + 1 > ROOM_LIMITS.people ? `A room has at most ${ROOM_LIMITS.people} people, you included.`
    : names.length > ROOM_LIMITS.agents ? `A room has at most ${ROOM_LIMITS.agents} agents.` : ''

  async function send(run: () => Promise<string | null>) {
    setBusy(true)
    setError('')
    const problem = await run()
    // Done: whoever opened the dialog has closed it.
    if (problem === null) return
    setBusy(false)
    setConfirmClose(false)
    setError(problem)
  }

  function save(event: FormEvent) {
    event.preventDefault()
    if (busy || !title.trim() || tooMany) return
    const body = roomChange(thread ? room : null, { title: title.trim(), agents: names, members: [principalId, ...members] })
    void send(() => sendRoomChange(thread ? 'PATCH' : 'POST', thread ? roomPath(thread.conversationId) : '/v1/rooms', body, onSaved))
  }

  function closeRoom(target: RoomThread) {
    void send(async () => {
      const problem = await sendRoomChange('DELETE', roomPath(target.conversationId), null)
      if (problem === null) onRoomClosed(target.agent)
      return problem
    })
  }

  const label = thread ? 'Edit room' : 'New room'
  return (
    <Modal label={label} overlayClassName="config-modal-overlay" className="config-modal" onClose={onClose}>
      <form className="room-form" onSubmit={save}>
        <div className="config-modal-header">
          <span className="config-modal-title">{label}</span>
          <button type="button" className="icon-btn" onClick={onClose} title="Close" aria-label="Close"><Icon name="close" /></button>
        </div>
        <div className="config-modal-body">
          <div className="config-row">
            <label className="config-label" htmlFor="room-title">Title</label>
            <input id="room-title" className="config-input" value={title} maxLength={ROOM_LIMITS.title} autoComplete="off" autoFocus
              onChange={event => setTitle(event.target.value)} />
          </div>
          <div className="config-row">
            <div className="config-label">People</div>
            {people.length > 0 && <Picks label="People" choices={people} selected={members} onChange={setMembers} />}
            {usersNote && <p className="cred-note" role="status">{usersNote}</p>}
          </div>
          <div className="config-row">
            <div className="config-label">Agents</div>
            <Picks label="Agents" choices={agentChoices} selected={names} onChange={setNames} />
            <p className="users-warning" role="note">
              {SHARED_CONTEXT_WARNING} Everyone in a room can use all of its agents, also those not assigned to them.
            </p>
          </div>
          {(error || tooMany) && <p className="cred-note cred-note-error" role="alert">{error || tooMany}</p>}
        </div>
        <div className="config-modal-footer">
          {thread && (confirmClose
            ? (
              <>
                <span className="room-close-note">Nobody can open it again.</span>
                <button type="button" className="btn btn-danger" disabled={busy} onClick={() => closeRoom(thread)}>Close for good</button>
                <button type="button" className="wfd-cancel-btn" onClick={() => setConfirmClose(false)}>Keep it</button>
              </>
            )
            : <button type="button" className="wfd-cancel-btn room-close" disabled={busy} onClick={() => setConfirmClose(true)}>Close room…</button>)}
          {!confirmClose && (
            <button type="submit" className="config-save-btn" disabled={busy || !title.trim() || tooMany !== ''}>
              {thread ? 'Save changes' : 'Create room'}
            </button>
          )}
        </div>
      </form>
    </Modal>
  )
}
