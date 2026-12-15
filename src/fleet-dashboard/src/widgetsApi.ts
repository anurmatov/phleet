import { apiFetch, apiGet, apiSend } from './utils'
import { refreshOutcome, type WidgetCard } from './widgets'

// The orchestrator's widget routes (#770, #771), as the dashboard calls them.

/** The cards, or none for any answer that is not a widget list (an orchestrator from before #770, say). */
export const listWidgets = () =>
  apiGet<{ widgets?: unknown } | null>('/api/widgets').then(r => (Array.isArray(r?.widgets) ? r.widgets as WidgetCard[] : []))

export const saveWidget = (id: string, body: Record<string, unknown>) =>
  apiSend<WidgetCard>(`/api/widgets/${encodeURIComponent(id)}`, 'PUT', body)

export const patchWidget = (id: string, patch: { pinnedOnDashboard?: boolean; dashboardOrder?: number }) =>
  apiSend<WidgetCard>(`/api/widgets/${encodeURIComponent(id)}`, 'PATCH', patch)

export const deleteWidget = (id: string) => apiSend(`/api/widgets/${encodeURIComponent(id)}`, 'DELETE')

/** A refresh, with what to say about it and the live card when one came back (the built-in). */
export async function refreshWidget(id: string): Promise<{ ok: boolean; message: string; card: WidgetCard | null }> {
  try {
    const response = await apiFetch(`/api/widgets/${encodeURIComponent(id)}/refresh`, { method: 'POST' })
    let body: Record<string, unknown> | null = null
    try { body = await response.json() } catch { /* no body */ }
    return {
      ok: response.status === 200 || response.status === 202,
      message: refreshOutcome(response.status, body as { targetAgent?: string; error?: string } | null, response.headers.get('Retry-After')),
      card: response.status === 200 ? body as unknown as WidgetCard : null,
    }
  } catch {
    return { ok: false, message: 'Refresh failed: the orchestrator did not answer.', card: null }
  }
}
