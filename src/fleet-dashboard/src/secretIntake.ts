// Secret intake (#751): an agent proposes a new bound secret and sends the owner a link,
// `/secret-intake#intake=<token>`. The owner checks the proposal here and pastes the value; it never
// passes through chat.
//
// The token is taken out of the address bar before the page requests anything, and kept in memory
// only: not in history, storage, a URL, a query or a Referer.

export const INTAKE_PATH = '/secret-intake'

export interface IntakeProposal {
  envKeyName: string
  kind: 'static' | 'ssh_key'
  hosts: string[]
  headerName: string | null
  knownHosts: string[]
  agentAttachable: boolean
  requestedBy: string
  expiresAt: string
}

/** The token in a `#intake=` fragment, or null. */
export function intakeTokenFrom(hash: string): string | null {
  const match = /^#intake=([A-Za-z0-9_-]{43})$/.exec(hash)
  return match ? match[1] : null
}

/**
 * Removes an `#intake=` fragment from the address bar (whatever it holds) and returns its token.
 * Call it before anything is fetched.
 */
export function takeIntakeToken(
  location: Pick<Location, 'pathname' | 'search' | 'hash'>,
  history: Pick<History, 'replaceState'>,
): string | null {
  if (!location.hash.startsWith('#intake=')) return null
  const token = intakeTokenFrom(location.hash)
  history.replaceState(null, '', location.pathname + location.search)
  return token
}

/** What a refused preview or save means to the person looking at the page. */
export function intakeProblem(status: number, error?: string | null): string {
  if (status === 404) return 'This link is not valid: it was already used, it expired, or it was never issued. Ask the agent for a new one.'
  if (status === 403) return 'Only the owner, signed in to this dashboard at its configured address, can approve a secret.'
  if (status === 409) return 'This key already exists. Nothing was changed.'
  if (status === 400) return error?.startsWith('secret_intake_value')
    ? `The value was not accepted: ${error.slice(error.indexOf(':') + 1).trim() || error}`
    : 'The request was not accepted.'
  return 'The secret could not be saved. Check the orchestrator before trying again.'
}

/** Why a Telegram code (#758) could not be sent. */
export function requestCodeProblem(status: number): string {
  if (status === 404) return intakeProblem(404)
  if (status === 403) return 'Code confirmation is not turned on for this dashboard. Sign in instead.'
  if (status === 429) return 'A code was already sent for this link, or too many codes were sent recently. Use the code you received, or sign in.'
  return 'The code could not be sent. Sign in instead.'
}

/** Why a Telegram code (#758) was not accepted. */
export function codeProblem(status: number): string {
  if (status === 403) return 'That code is wrong or has expired, or too many wrong codes were tried. Sign in instead.'
  if (status === 503) return 'Code confirmation is not available right now. Sign in instead.'
  return 'The code could not be checked. Sign in instead.'
}
