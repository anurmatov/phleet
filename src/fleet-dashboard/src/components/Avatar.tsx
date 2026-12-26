import { useRef, useState } from 'react'
import { avatarColor, initialsOf, removeAvatar, uploadAvatar, type AvatarChange, type AvatarOwner } from '../avatar'
import { browserJpegEncoder } from '../chatFiles'
import { apiFetch } from '../utils'

/**
 * The picture of a person or an agent, or their initials on a colour of their own while there is
 * none or it cannot be read. Always beside the name, so it says nothing to assistive technology,
 * and the initials are drawn rather than written: they are not copied or searched as words.
 */
export default function Avatar({ kind, id, name, src, size = 32 }: AvatarOwner & {
  name: string
  /** Where the picture is (avatar.ts), or null for none. */
  src: string | null
  size?: number
}) {
  // By address: a new picture is tried again after an old one failed.
  const [failed, setFailed] = useState<string | null>(null)
  const shown = src !== null && src !== failed
  return (
    <span className={`avatar avatar-${avatarColor({ kind, id })}`} aria-hidden="true"
      data-initials={shown ? undefined : initialsOf(name)} style={{ width: size, height: size, fontSize: Math.round(size * 0.4) }}>
      {shown && <img src={src} alt="" onError={() => setFailed(src)} />}
    </span>
  )
}

/** Set or replace someone's picture, and take it off. */
export function AvatarControls({ path, name, version, onChanged }: {
  /** Where the picture is written: `avatarPath`, or `OWN_AVATAR_PATH`. */
  path: string
  /** Whose picture, for the buttons' names. */
  name: string
  version: string | null | undefined
  onChanged?: (version: string | null) => void
}) {
  const [busy, setBusy] = useState(false)
  const [problem, setProblem] = useState('')
  const picker = useRef<HTMLInputElement>(null)

  async function change(work: Promise<AvatarChange>) {
    setBusy(true)
    setProblem('')
    const result = await work
    setBusy(false)
    if (result.ok) onChanged?.(result.version)
    else setProblem(result.problem)
  }

  return (
    <span className="avatar-controls">
      <input ref={picker} type="file" accept="image/png,image/jpeg,image/webp" hidden aria-label={`Picture file for ${name}`}
        onChange={event => {
          const file = event.target.files?.[0]
          // Emptied so that picking the same file again is a change again.
          event.target.value = ''
          if (file) void change(uploadAvatar(path, file, browserJpegEncoder, apiFetch))
        }} />
      <button type="button" className="cred-action-btn" disabled={busy} onClick={() => picker.current?.click()}
        aria-label={`${version ? 'Change' : 'Add'} picture of ${name}`}>
        {busy ? 'Saving…' : version ? 'Change picture' : 'Add picture'}
      </button>
      {version && (
        <button type="button" className="cred-action-btn" disabled={busy} onClick={() => void change(removeAvatar(path, apiFetch))}
          aria-label={`Remove picture of ${name}`}>Remove picture</button>
      )}
      {problem && <span className="avatar-problem" role="alert">{problem}</span>}
    </span>
  )
}
