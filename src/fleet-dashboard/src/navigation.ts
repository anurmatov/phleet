// The dashboard's pages as the navigation shows them: what each is called, the icon beside it,
// and which group it sits in.
//
// One list feeds the sidebar, the phone's tab bar and the page's title, so the three cannot
// disagree about what a page is called. Kept free of JSX so `node --test` can run it.

import { ACTIVE_VIEWS, type ActiveView } from './activeViews.ts'

export interface NavItem {
  view: ActiveView
  label: string
  /** A name from components/Icon.tsx. */
  icon: string
}

export interface NavGroup {
  label: string
  /** Always unfolded. Every other group can be folded, and starts that way. */
  primary?: true
  items: NavItem[]
}

export const NAV_GROUPS: readonly NavGroup[] = [
  {
    label: 'Fleet',
    primary: true,
    items: [
      { view: 'agents', label: 'Agents', icon: 'agents' },
      { view: 'activity', label: 'Activity', icon: 'activity' },
      { view: 'office', label: 'Office', icon: 'office' },
      { view: 'projects', label: 'Projects', icon: 'contexts' },
      { view: 'workflows', label: 'Workflows', icon: 'workflows' },
      { view: 'chat', label: 'Chat', icon: 'chat' },
      { view: 'usage', label: 'Usage', icon: 'bolt' },
      { view: 'containers', label: 'Containers', icon: 'containers' },
      { view: 'widgets', label: 'Widgets', icon: 'widgets' },
    ],
  },
  {
    label: 'Knowledge',
    items: [
      { view: 'instructions', label: 'Instructions', icon: 'instructions' },
      { view: 'skills', label: 'Skills', icon: 'instructions' },
      { view: 'output-styles', label: 'Output Styles', icon: 'styles' },
      { view: 'memory', label: 'Memory', icon: 'memory' },
    ],
  },
  {
    label: 'Automation',
    items: [
      { view: 'wf-definitions', label: 'Definitions', icon: 'definitions' },
      { view: 'schedules', label: 'Schedules', icon: 'schedules' },
      { view: 'namespaces', label: 'Namespaces', icon: 'namespaces' },
    ],
  },
  {
    label: 'Settings',
    items: [
      { view: 'integrations', label: 'Integrations', icon: 'integrations' },
      { view: 'repositories', label: 'Repositories', icon: 'repositories' },
      { view: 'credentials', label: 'Credentials', icon: 'credentials' },
      { view: 'users', label: 'Users', icon: 'users' },
      { view: 'alerts', label: 'Alerts', icon: 'alerts' },
    ],
  },
]

/** What a phone's tab bar holds. Everything else is one tap further, under More. */
export const TAB_VIEWS: readonly ActiveView[] = ['agents', 'workflows', 'chat']

export const NAV_ITEMS: readonly NavItem[] = NAV_GROUPS.flatMap(group => group.items)

export function navItem(view: ActiveView): NavItem {
  return NAV_ITEMS.find(item => item.view === view) ?? NAV_ITEMS[0]
}

/** Every page is reachable from the navigation, and none is listed twice. */
export function navigationCoversEveryView(): boolean {
  const listed = NAV_ITEMS.map(item => item.view)
  return new Set(listed).size === listed.length && ACTIVE_VIEWS.every(view => listed.includes(view))
}

/** The groups opened by hand in this browser, by label. A group not listed is folded. */
export const OPEN_GROUPS_KEY = 'fleet.nav.openGroups'

export function readOpenGroups(): string[] {
  try {
    const saved: unknown = JSON.parse(localStorage.getItem(OPEN_GROUPS_KEY) ?? '[]')
    return Array.isArray(saved) ? saved.filter(label => typeof label === 'string') : []
  } catch { return [] }
}

export function saveOpenGroups(labels: readonly string[]): void {
  try { localStorage.setItem(OPEN_GROUPS_KEY, JSON.stringify(labels)) } catch { /* not remembered */ }
}

export function groupHolds(group: NavGroup, view: ActiveView): boolean {
  return group.items.some(item => item.view === view)
}

/**
 * Whether a group shows its pages. The group of the page on screen does, whatever was saved,
 * unless it was folded while that page was on screen (`foldedOn`).
 */
export function isGroupOpen(
  group: NavGroup, activeView: ActiveView, openGroups: readonly string[], foldedOn: ActiveView | null,
): boolean {
  if (group.primary) return true
  return groupHolds(group, activeView) ? foldedOn !== activeView : openGroups.includes(group.label)
}
