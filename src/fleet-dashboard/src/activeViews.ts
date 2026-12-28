// The pages of the dashboard, and the URL hash that names one.
//
// The list is the single definition: the `ActiveView` type is derived from it, so a view cannot be
// added to the type and forgotten here. (`memory` was: the type had it, the hand-kept list did
// not, and reloading on `#memory` landed on agents.)
// Kept free of JSX and `import.meta.env` so `node --test` can run it.

export const ACTIVE_VIEWS = [
  'agents', 'activity', 'office', 'workflows', 'chat', 'instructions', 'skills', 'projects', 'integrations', 'output-styles',
  'wf-definitions', 'alerts', 'schedules', 'namespaces', 'repositories', 'credentials', 'users',
  'memory', 'usage', 'widgets', 'containers',
] as const

export type ActiveView = (typeof ACTIVE_VIEWS)[number]

export function isActiveView(value: string): value is ActiveView {
  return (ACTIVE_VIEWS as readonly string[]).includes(value)
}

export interface ViewHash {
  view: ActiveView
  param: string
  /** On `#chat/<target>/<eventId>` only: the message the link is to. */
  eventId?: string
}

/** A malformed escape is kept as written: this runs while the page first renders, where a throw takes the page down. */
function decode(segment: string): string {
  try { return decodeURIComponent(segment) } catch { return segment }
}

/**
 * `#view` or `#view/param`. The second segment exists so a link can name a row rather than only
 * a page; without it `#output-styles/alpha` matches no view. Null for anything unrecognised.
 * On the Chat page a third names a message of that thread (#978).
 */
export function parseViewHash(hash: string): ViewHash | null {
  const raw = hash.startsWith('#') ? hash.slice(1) : hash
  if (raw === 'project-contexts') return { view: 'projects', param: ':contexts' }
  const slash = raw.indexOf('/')
  const head = slash === -1 ? raw : raw.slice(0, slash)
  if (!isActiveView(head)) return null
  if (slash === -1) return { view: head, param: '' }
  const rest = raw.slice(slash + 1)
  const second = head === 'chat' ? rest.indexOf('/') : -1
  if (second === -1) return { view: head, param: decode(rest) }
  const eventId = decode(rest.slice(second + 1))
  return { view: head, param: decode(rest.slice(0, second)), ...(eventId ? { eventId } : {}) }
}

/** A link to one message (#978). `target` is what the thread goes by: an agent's name, or `room:<id>`. */
export function messageUrl(origin: string, target: string, eventId: string): string {
  return `${origin}/#chat/${encodeURIComponent(target)}/${encodeURIComponent(eventId)}`
}

/** The hash of a link to a message of this dashboard, written relative or in full. Null for any other link. */
export function messageHash(href: string, origin: string): string | null {
  let url: URL
  try { url = new URL(href, origin) } catch { return null }
  if (url.origin !== origin || url.pathname !== '/' || url.search !== '') return null
  const link = parseViewHash(url.hash)
  return link?.param && link.eventId ? url.hash : null
}
