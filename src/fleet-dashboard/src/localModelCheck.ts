import { apiSend } from './utils'
import { describeLocalModelCheck, type LocalModelCheckBody, type LocalModelCheckResult } from './localModel'

/**
 * Asks the orchestrator to check the local model server (#755). The result, or null when the check
 * itself could not run (an older orchestrator, or a refused request): a save then goes ahead and the
 * save's own answer is what the operator sees.
 */
export async function checkLocalModel(body: LocalModelCheckBody): Promise<LocalModelCheckResult | null> {
  try {
    return await apiSend<LocalModelCheckResult>('/api/local-models/check', 'POST', body)
  } catch {
    return null
  }
}

/** Why a save should stop and ask, or null when the server has the model or could not be asked. */
export async function localModelProblem(body: LocalModelCheckBody): Promise<string | null> {
  const result = await checkLocalModel(body)
  return result && result.status !== 'ok' ? describeLocalModelCheck(result) : null
}
