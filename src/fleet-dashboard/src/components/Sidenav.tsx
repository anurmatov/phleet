import { useState } from 'react'
import type { ActiveView, ReprovisionAllState, WsStatus } from '../types'
import { NAV_GROUPS, groupHolds, isGroupOpen, readOpenGroups, saveOpenGroups, type NavGroup } from '../navigation'
import BrandMark from './BrandMark'
import Icon, { type IconName } from './Icon'
import SessionChoice from './SessionChoice'

declare const __APP_VERSION__: string

interface SidenavProps {
  activeView: ActiveView
  usageEnabled: boolean
  usersEnabled: boolean
  onNavigate: (view: ActiveView) => void
  /** What each page's count is, by view. A page with no entry shows none. */
  counts: Partial<Record<ActiveView, number>>
  /** Runs waiting for a person. Shown on Workflows in place of its count when there are any. */
  attentionWorkflowCount: number
  unreadAlertCount: number
  /** Chat threads that moved on since this browser showed them. */
  unreadChatCount: number
  reprovisionAllState: ReprovisionAllState
  reprovisionAllMsg: string
  onReprovisionAll: () => void
  onReprovisionAllConfirm: (fresh: boolean) => void
  onReprovisionAllCancel: () => void
  onNewAgent: () => void
  wsStatus: WsStatus
  lastUpdated: string
  navOpen: boolean
  onNavClose: () => void
}

/**
 * The "reprovision every agent?" question. Mounted only while it is asked, so the session choice
 * is back at "resume" every time. The question withdraws itself after a few seconds; changing the
 * choice asks again, which gives it its full time back instead of vanishing under the pointer.
 */
function ReprovisionAllConfirm({ onStillDeciding, onConfirm, onCancel }: {
  onStillDeciding: () => void; onConfirm: (fresh: boolean) => void; onCancel: () => void
}) {
  const [fresh, setFresh] = useState(false)
  return (
    <div className="sidenav-action-confirm">
      <span className="sidenav-confirm-text">Reprovision every agent?</span>
      <SessionChoice fresh={fresh} onChange={next => { setFresh(next); onStillDeciding() }} />
      <button className="btn btn-danger btn-s sidenav-confirm-yes" onClick={() => onConfirm(fresh)}>Yes</button>
      <button className="btn btn-s sidenav-confirm-no" onClick={onCancel}>No</button>
    </div>
  )
}

/**
 * Where everything is. A sidebar beside the page on a wide screen; on a phone the same list,
 * opened from the tab bar's More and closed by choosing something.
 *
 * The pages are grouped by what they are for rather than listed flat: the fleet as it runs,
 * what agents are told, what runs on its own, and the settings. Only the fleet is always shown;
 * the others fold, and the one that holds the page on screen opens by itself.
 */
export default function Sidenav({
  activeView, usageEnabled, usersEnabled, onNavigate, counts, attentionWorkflowCount, unreadAlertCount, unreadChatCount,
  reprovisionAllState, reprovisionAllMsg,
  onReprovisionAll, onReprovisionAllConfirm, onReprovisionAllCancel,
  onNewAgent, wsStatus, lastUpdated, navOpen, onNavClose,
}: SidenavProps) {
  const [openGroups, setOpenGroups] = useState(readOpenGroups)
  const [foldedOn, setFoldedOn] = useState<ActiveView | null>(null)
  // Folding the current page's group lasts while that page is shown; the next page opens its own.
  if (foldedOn !== null && foldedOn !== activeView) setFoldedOn(null)

  function toggleGroup(group: NavGroup, open: boolean) {
    const next = openGroups.filter(label => label !== group.label)
    if (!open) next.push(group.label)
    setOpenGroups(next)
    saveOpenGroups(next)
    if (groupHolds(group, activeView)) setFoldedOn(open ? activeView : null)
  }

  const urgent: Partial<Record<ActiveView, number>> = {
    workflows: attentionWorkflowCount, chat: unreadChatCount, alerts: unreadAlertCount,
  }

  function badge(view: ActiveView) {
    if (view === 'workflows' && attentionWorkflowCount > 0) {
      return <span className="sidenav-badge sidenav-badge-attention" title="Waiting for you">{attentionWorkflowCount}</span>
    }
    if (view === 'chat') {
      return unreadChatCount > 0
        ? <span className="sidenav-badge sidenav-badge-new" title="Threads with new activity">{unreadChatCount}</span>
        : null
    }
    if (view === 'alerts') {
      return unreadAlertCount > 0
        ? <span className="sidenav-badge sidenav-badge-alert" title="Unread alerts">{unreadAlertCount}</span>
        : null
    }
    const count = counts[view]
    // A zero is not news, and for a list not read yet it would be wrong.
    return count ? <span className="sidenav-badge">{count}</span> : null
  }

  return (
    <>
      {navOpen && <div className="sidenav-overlay" onClick={onNavClose} />}

      <nav className={`sidenav${navOpen ? ' sidenav-open' : ''}`} aria-label="Pages">
        <div className="sidenav-brand">
          <BrandMark />
          <span className="brand-name">phleet</span>
          <button className="icon-btn sidenav-close" onClick={onNavClose} aria-label="Close" title="Close">
            <Icon name="close" />
          </button>
        </div>

        <div className="sidenav-scroll">
          {NAV_GROUPS.map(group => {
            const open = isGroupOpen(group, activeView, openGroups, foldedOn)
            const pagesId = `sidenav-pages-${group.label}`
            return (
              <div className="sidenav-group" key={group.label}>
                {group.primary ? <div className="sidenav-section-label">{group.label}</div> : (
                  <button
                    type="button"
                    className="sidenav-section-label sidenav-group-toggle"
                    aria-expanded={open}
                    aria-controls={pagesId}
                    onClick={() => toggleGroup(group, open)}
                  >
                    <span>{group.label}</span>
                    {!open && group.items.some(item => urgent[item.view]) && (
                      <span className="sidenav-group-dot" role="img" aria-label="needs attention" title="Needs attention" />
                    )}
                    <span className={`sidenav-group-chevron${open ? ' open' : ''}`}><Icon name="chevronRight" size={14} /></span>
                  </button>
                )}
                <div id={pagesId} hidden={!open}>
                  {group.items
                    .filter(item => (item.view !== 'usage' || usageEnabled) && (item.view !== 'users' || usersEnabled))
                    .map(item => (
                    <button
                      key={item.view}
                      className={`sidenav-item${activeView === item.view ? ' active' : ''}`}
                      aria-current={activeView === item.view ? 'page' : undefined}
                      onClick={() => { onNavigate(item.view); onNavClose() }}
                    >
                      <Icon name={item.icon as IconName} />
                      <span className="sidenav-item-label">{item.label}</span>
                      {badge(item.view)}
                    </button>
                  ))}
                </div>
              </div>
            )
          })}
        </div>

        <div className="sidenav-foot">
          <button className="btn btn-primary sidenav-new" onClick={() => { onNewAgent(); onNavClose() }}>
            <Icon name="plus" size={16} />
            New agent
          </button>

          {/* Reprovisioning every agent interrupts all of them, so it asks first, in place. */}
          {reprovisionAllState === 'idle' && (
            <button className="btn btn-quiet sidenav-action" onClick={onReprovisionAll}>
              <Icon name="reprovision" size={16} />
              Reprovision all
            </button>
          )}
          {reprovisionAllState === 'confirming' && (
            <ReprovisionAllConfirm onStillDeciding={onReprovisionAll} onConfirm={onReprovisionAllConfirm} onCancel={onReprovisionAllCancel} />
          )}
          {reprovisionAllState === 'running' && (
            <div className="sidenav-action running">Reprovisioning…</div>
          )}
          {(reprovisionAllState === 'success' || reprovisionAllState === 'error') && (
            <div className={`sidenav-action ${reprovisionAllState}`}>
              {reprovisionAllMsg || (reprovisionAllState === 'success' ? 'Done' : 'Error')}
            </div>
          )}

          <div className={`sidenav-status conn-${wsStatus}`}>
            <span className="conn-dot" aria-hidden="true" />
            <span className="sidenav-status-text">
              {wsStatus === 'connected' ? 'Live' : wsStatus === 'connecting' ? 'Connecting…' : 'Disconnected'}
              {lastUpdated && wsStatus === 'connected' ? ` · ${lastUpdated}` : ''}
            </span>
            <span className="sidenav-version">v{__APP_VERSION__}</span>
          </div>
        </div>
      </nav>
    </>
  )
}
