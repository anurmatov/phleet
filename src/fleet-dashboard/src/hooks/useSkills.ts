import { useCallback, useEffect, useState } from 'react'
import type { SkillSummary } from '../skills'
import { apiGet, errorMessage } from '../utils'

export function useSkills() {
  const [items, setItems] = useState<SkillSummary[]>([])
  const [revision, setRevision] = useState(0)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState('')
  const reload = useCallback(() => setRevision(n => n + 1), [])

  useEffect(() => {
    let current = true
    setLoading(true)
    setError('')
    apiGet<SkillSummary[]>('/api/skills').then(list => { if (current) setItems(list) })
      .catch(e => { if (current) setError(errorMessage(e)) })
      .finally(() => { if (current) setLoading(false) })
    return () => { current = false }
  }, [revision])

  return { items, loading, error, reload }
}
