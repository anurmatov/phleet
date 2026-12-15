import { useCallback, useEffect, useState } from 'react'
import { apiGet, errorMessage } from './utils'

export interface Project {
  name: string
  description: string | null
  currentVersion: number
  isActive: boolean
  agents: string[]
  repositories: string[]
}

export interface ProjectRepo {
  name: string
  fullName: string
  isActive: boolean
  gitHubAppId: number | null
  gitHubInstallationId: number | null
  gitHubRepositoryId: number | null
}
export interface Catalog { projects: Project[], repositories: ProjectRepo[], agents: string[] }
export interface GitHubRepo { id: number, fullName: string, defaultBranch: string, private: boolean, archived: boolean }
export interface Installation { id: number, account: string, accountType: string, suspended: boolean, repositories: GitHubRepo[] }
export interface Connection { appId: number, name: string, slug: string, primary: boolean, installations: Installation[], error?: string }
export interface ActionRequest {
  id: string, requestedBy?: string, action: string, project?: string, repository?: string, appId?: number, status: string, expiresAt: string
}

export const github = '/api/integrations/github'
export function useCatalogData<T>(path: string) {
  const [data, setData] = useState<T>()
  const [error, setError] = useState('')
  const [loading, setLoading] = useState(true)
  const [revision, setRevision] = useState(0)
  const reload = useCallback(() => setRevision(r => r + 1), [])
  useEffect(() => {
    const controller = new AbortController()
    setLoading(true)
    setError('')
    apiGet<T>(path, { signal: controller.signal })
      .then(value => {
        if (controller.signal.aborted) return
        if (path === '/api/projects') {
          const catalog = value as Catalog
          if (!Array.isArray(catalog?.projects) || !Array.isArray(catalog?.repositories) || !Array.isArray(catalog?.agents))
            throw new Error('Project list unavailable')
        } else if (path === github && !Array.isArray(value)) throw new Error('GitHub connections unavailable')
        setData(value)
      })
      .catch(e => { if (!controller.signal.aborted) setError(errorMessage(e, 'Unable to load. Try again.')) })
      .finally(() => { if (!controller.signal.aborted) setLoading(false) })
    return () => controller.abort()
  }, [path, revision])
  return { data, loading, error, reload }
}

export function installUrl(app: Connection) {
  return `https://github.com/apps/${encodeURIComponent(app.slug)}/installations/new`
}

export function accessUrl(i: Installation) {
  const owner = i.accountType === 'Organization' ? '/organizations/' + encodeURIComponent(i.account) : ''
  return `https://github.com${owner}/settings/installations/${i.id}`
}
