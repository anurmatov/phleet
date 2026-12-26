// Sign-in, as this page sees it (docs/sign-in.md).
//
// The page holds no token. A signed-in browser carries an HttpOnly session cookie that script
// cannot read, the browser sends it by itself to this origin, and every write adds one header
// (`X-Fleet-Request`) that a page on another site cannot add.

/** Every write from this page carries it; the orchestrator refuses a cookie-authenticated write without it. */
export const REQUEST_HEADER = 'X-Fleet-Request'

/** Bumped in localStorage on sign-in / sign-out so other open tabs recheck `/api/auth/session`. */
export const SESSION_VERSION_KEY = 'fleet.auth.sessionVersion'

export type UserRole = 'owner' | 'member'

export type SessionState =
  /** Signed in: the page may load. */
  | {
      status: 'signed-in'
      kind: string
      userId: string
      displayName: string
      role: UserRole
      allowedAgents: string[] | null
      deviceId: string
      authRequired: boolean
      /** The version of their picture (#878); null for none. */
      avatarVersion: string | null
    }
  /** The orchestrator asks for sign-in and this browser has none. */
  | { status: 'signed-out' }
  /** The orchestrator gates nothing. The page may load; it asks for a session only to have one for chat. */
  | { status: 'open' }
  /** No answer that can be read. Shown as itself, never as "signed out". */
  | { status: 'unreachable'; httpStatus: number }

export type ActiveSession = Extract<SessionState, { status: 'signed-in' | 'open' }>

export function bumpSessionVersion(storage: Pick<Storage, 'setItem'> | null): void {
  try {
    storage?.setItem(SESSION_VERSION_KEY, `${Date.now()}:${Math.random().toString(36).slice(2)}`)
  } catch { /* storage disabled: current tab still updates */ }
}

function text(value: unknown): string {
  return typeof value === 'string' ? value : ''
}

function stringArray(value: unknown): string[] | null {
  if (!Array.isArray(value)) return null
  const out: string[] = []
  for (const item of value) {
    if (typeof item !== 'string' || item.length === 0) return null
    out.push(item)
  }
  return out
}

/** What `GET /api/auth/session` said. */
export function readSession(httpStatus: number, body: unknown): SessionState {
  const fields = (body && typeof body === 'object' ? body : {}) as Record<string, unknown>

  if (httpStatus === 401) return { status: 'signed-out' }
  // An orchestrator from before sign-in has no such route. It gates reads on nothing, so the page
  // loads as it always did on one.
  if (httpStatus === 404) return { status: 'open' }
  if (httpStatus !== 200) return { status: 'unreachable', httpStatus }

  if (fields.signedIn === true) {
    const userId = text(fields.userId)
    let role: UserRole
    let allowedAgents: string[] | null = null

    if (fields.role === 'owner') {
      role = 'owner'
    } else if (fields.role === 'member') {
      const parsed = stringArray(fields.allowedAgents)
      if (!userId || parsed === null) return { status: 'signed-out' }
      role = 'member'
      allowedAgents = parsed
    } else if (fields.role === undefined || fields.role === null) {
      // Rolling-upgrade compatibility: accept missing role as owner ONLY for the seeded owner.
      // Never let authRequired === false override a signed-in non-owner missing a role.
      if (userId !== 'owner') return { status: 'signed-out' }
      role = 'owner'
    } else {
      return { status: 'signed-out' }
    }

    return {
      status: 'signed-in',
      kind: text(fields.kind),
      userId,
      displayName: text(fields.displayName),
      role,
      allowedAgents,
      deviceId: text(fields.deviceId),
      authRequired: fields.authRequired !== false,
      avatarVersion: text(fields.avatarVersion) || null,
    }
  }
  return fields.authRequired === false ? { status: 'open' } : { status: 'signed-out' }
}

/** Why a sign-in attempt did not work, in words for the person who typed the token. */
export function signInProblem(httpStatus: number): string {
  switch (httpStatus) {
    case 401: return 'That token was not accepted.'
    case 409: return 'This fleet already has the most devices it allows. Revoke one from a signed-in browser, or wait for an unused browser session to lapse.'
    case 429: return 'Too many attempts. Wait a minute and try again.'
    case 503: return 'The orchestrator could not check the token just now. Try again.'
    default: return `Sign-in failed (HTTP ${httpStatus}).`
  }
}

/**
 * Extracts a one-time CLI sign-in code from a URL fragment (`#signin=<code>`).
 * Leaves normal view hashes (`#agents`, `#chat/agent1`) and malformed values untouched.
 */
export function extractSignInCode(hash: string): string | null {
  const match = /^#signin=([A-Za-z0-9_-]{16,128})$/.exec(hash.trim())
  return match ? match[1] : null
}

/** Why a one-time `#signin=` link was refused. */
export function signInCodeProblem(httpStatus: number): string {
  if (httpStatus === 401) {
    return 'That sign-in link has expired or was already used. Ask the fleet owner for a fresh invite link or QR code.'
  }
  return signInProblem(httpStatus)
}

/** Builds a browser one-time sign-in URL from an origin and code. */
export function buildWebInviteUrl(origin: string, code: string): string {
  return `${origin.replace(/\/+$/, '')}/#signin=${code}`
}

export interface UserSummary {
  userId: string
  displayName: string
  role: UserRole
  createdAt: string
  revokedAt: string | null
  allowedAgents: string[] | null
  activeDeviceCount: number
  /** The version of their picture (#878); null for none. */
  avatarVersion: string | null
  /** What the owner wrote about them for the agents (#891); '' for nothing. */
  notes: string
  /** Who they are on Telegram; null when that is not linked. */
  telegramUserId: number | null
}

/** As long as the orchestrator stores. */
export const USER_NOTES_MAX_LENGTH = 300

/** A Telegram user ID as typed: null for a blank field, undefined for what cannot be one. */
export function parseTelegramUserId(typed: string): number | null | undefined {
  const value = typed.trim()
  if (value === '') return null
  const id = /^\d+$/.test(value) ? Number(value) : 0
  return id > 0 && Number.isSafeInteger(id) ? id : undefined
}

export const TELEGRAM_USER_ID_PROBLEM = 'A Telegram user ID is a positive whole number, not a @name.'

/**
 * What an edit of a person changes, and nothing else: a field sent as an old page still shows it
 * would undo what was saved elsewhere since, a removed agent or Telegram link included.
 */
export function userChanges(
  user: UserSummary, edit: Pick<UserSummary, 'displayName' | 'notes' | 'telegramUserId'> & { allowedAgents: string[] },
): Record<string, unknown> {
  const had = user.allowedAgents ?? []
  const sameAgents = had.length === edit.allowedAgents.length && had.every(name => edit.allowedAgents.includes(name))
  return {
    ...(edit.displayName !== user.displayName ? { displayName: edit.displayName } : {}),
    ...(edit.notes !== user.notes ? { notes: edit.notes } : {}),
    ...(edit.telegramUserId !== user.telegramUserId ? { telegramUserId: edit.telegramUserId } : {}),
    // The owner has every agent, so there is no list of theirs to send.
    ...(user.role === 'member' && !sameAgents ? { agents: edit.allowedAgents } : {}),
  }
}

/** Why the orchestrator refused to add or change a person, from its answer. */
export async function userWriteProblem(response: Response, what: string): Promise<string> {
  let error: unknown = null
  try { error = (await response.json() as { error?: unknown } | null)?.error } catch { /* not JSON */ }
  if (error === 'telegram_user_already_linked') return 'That Telegram user ID is already linked to someone else.'
  if (error === 'invalid_telegram_user_id') return TELEGRAM_USER_ID_PROBLEM
  return `${what} (HTTP ${response.status}).`
}

export function readUsers(body: unknown): UserSummary[] {
  const list = (body && typeof body === 'object' ? (body as Record<string, unknown>).users : null)
  if (!Array.isArray(list)) return []

  const rows: UserSummary[] = []
  for (const entry of list) {
    if (!entry || typeof entry !== 'object') continue
    const fields = entry as Record<string, unknown>
    const userId = text(fields.userId)
    const role = fields.role === 'member' ? 'member' : fields.role === 'owner' ? 'owner' : null
    if (!userId || !role) continue
    rows.push({
      userId,
      displayName: text(fields.displayName) || userId,
      role,
      createdAt: text(fields.createdAt),
      revokedAt: text(fields.revokedAt) || null,
      allowedAgents: role === 'member' ? (stringArray(fields.allowedAgents) ?? []) : null,
      activeDeviceCount: typeof fields.activeDeviceCount === 'number' && Number.isFinite(fields.activeDeviceCount)
        ? fields.activeDeviceCount
        : 0,
      avatarVersion: text(fields.avatarVersion) || null,
      notes: text(fields.notes),
      telegramUserId: typeof fields.telegramUserId === 'number' ? fields.telegramUserId : null,
    })
  }
  return rows
}

/**
 * A name for this browser in the Devices list, from its user agent: "Chrome on macOS".
 * A convenience only — the person can change it before signing in, and nothing is decided by it.
 */
export function describeBrowser(userAgent: string): string {
  const ua = userAgent || ''
  const browser =
    /Edg\//.test(ua) ? 'Edge'
    : /OPR\/|Opera/.test(ua) ? 'Opera'
    : /Firefox\//.test(ua) ? 'Firefox'
    : /Chrome\/|CriOS\//.test(ua) ? 'Chrome'
    : /Safari\//.test(ua) ? 'Safari'
    : 'Browser'
  const system =
    /iPhone|iPad|iPod/.test(ua) ? 'iOS'
    : /Android/.test(ua) ? 'Android'
    : /Mac OS X|Macintosh/.test(ua) ? 'macOS'
    : /Windows/.test(ua) ? 'Windows'
    : /Linux/.test(ua) ? 'Linux'
    : ''
  return system ? `${browser} on ${system}` : browser
}

/** Whether a request changes something, and so must carry {@link REQUEST_HEADER}. */
export function isWrite(method: string | undefined): boolean {
  const verb = (method ?? 'GET').toUpperCase()
  return !(verb === 'GET' || verb === 'HEAD' || verb === 'OPTIONS')
}

export interface DeviceRow {
  deviceId: string
  kind: 'browser' | 'app'
  name: string
  registeredAt: string
  lastSeenAt: string | null
  revokedAt: string | null
  current: boolean
}

/** The Devices list as the page shows it: active first, this browser at the top, then newest. */
export function readDevices(body: unknown): DeviceRow[] {
  const list = (body && typeof body === 'object' ? (body as Record<string, unknown>).devices : null)
  if (!Array.isArray(list)) return []

  const rows: DeviceRow[] = []
  for (const entry of list) {
    if (!entry || typeof entry !== 'object') continue
    const fields = entry as Record<string, unknown>
    const deviceId = text(fields.deviceId)
    if (!deviceId) continue
    rows.push({
      deviceId,
      kind: fields.kind === 'browser' ? 'browser' : 'app',
      name: text(fields.name),
      registeredAt: text(fields.registeredAt),
      lastSeenAt: text(fields.lastSeenAt) || null,
      revokedAt: text(fields.revokedAt) || null,
      current: fields.current === true,
    })
  }

  const rank = (row: DeviceRow) => (row.revokedAt ? 2 : row.current ? 0 : 1)
  return rows.sort((a, b) => rank(a) - rank(b) || b.registeredAt.localeCompare(a.registeredAt))
}

/** What to call a device with no name. */
export function deviceTitle(row: Pick<DeviceRow, 'name' | 'kind'>): string {
  return row.name || (row.kind === 'browser' ? 'Browser' : 'App')
}
