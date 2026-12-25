import { apiSend } from './utils'

export type SkillSummary = {
  name: string
  description: string | null
  currentVersion: number
  isActive: boolean
  agents: string[]
  totalVersions: number
  currentBytes: number
}

export type SkillAssignment = { assigned: string[]; status: string }
export type SkillSyncResult = { sync?: { agent: string; status: string }[] }

const labels: Record<string, string> = {
  synced: 'Synced', rollout_required: 'Rollout required', not_running: 'Container unavailable',
  not_synced: 'Not synced',
}
export const skillStatus = (status: string) => labels[status] ?? status
export const skillPath = (slug: string) => `/api/skills/${encodeURIComponent(slug)}`
export const agentSkillsPath = (agent: string) => `/api/agents/${encodeURIComponent(agent)}/skills`
export const setSkillAssignment = (agent: string, slug: string, assigned: boolean) =>
  apiSend<SkillSyncResult>(`${agentSkillsPath(agent)}/${encodeURIComponent(slug)}`, assigned ? 'PUT' : 'DELETE')
