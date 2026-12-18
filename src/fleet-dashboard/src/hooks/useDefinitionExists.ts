import { useEffect, useState } from 'react'
import type { WorkflowDefinitionDetail } from '../types.ts'
import { apiGet } from '../utils'

/**
 * Whether `workflowType` has a stored workflow definition, so a step that starts it can offer
 * "Open definition" (#812). Compiled workflow types have none (the read fails), and a type still
 * holding a template such as `{{input.kind}}` is never looked up.
 */
export function useDefinitionExists(workflowType: string | undefined): boolean {
  const [known, setKnown] = useState<{ name: string; exists: boolean } | null>(null)
  const name = workflowType && !workflowType.includes('{{') ? workflowType : undefined

  useEffect(() => {
    if (!name) return
    let cancelled = false
    apiGet<WorkflowDefinitionDetail>(`/api/workflow-definitions/${encodeURIComponent(name)}`)
      .then(detail => { if (!cancelled) setKnown({ name, exists: Boolean(detail?.definition) }) },
        () => { if (!cancelled) setKnown({ name, exists: false }) })
    return () => { cancelled = true }
  }, [name])

  return name !== undefined && known?.name === name && known.exists
}
