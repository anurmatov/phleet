import {
  PATH_DEFAULT,
  PATH_FOREACH_STEP,
  PATH_NOTIFY_STEP,
  STEP_TYPE_SET,
  type AnyStep,
  type StepPath,
  type ValidationError,
} from './editorTypes.ts'
import { formatStepPath } from './treeUtils.ts'

export function validateTree(root: AnyStep): ValidationError[] {
  const errors: ValidationError[] = []
  validateNode(root, [], errors)
  return errors
}

export function validateDefinitionJson(json: string): ValidationError[] {
  let parsed: unknown
  try {
    parsed = JSON.parse(json)
  } catch (e: unknown) {
    return [{
      pathStr: 'root',
      path: [],
      message: `JSON parse error: ${e instanceof Error ? e.message : String(e)}`,
      blocking: true,
    }]
  }
  if (typeof parsed !== 'object' || parsed === null || Array.isArray(parsed)) {
    return [{ pathStr: 'root', path: [], message: 'Root must be a JSON object', blocking: true }]
  }
  return validateTree(parsed as AnyStep)
}

function validateNode(step: AnyStep, path: StepPath, errors: ValidationError[]) {
  const pathStr = formatStepPath(path)

  if (!step || typeof step !== 'object') {
    errors.push({ pathStr, path, message: 'Step must be an object', blocking: true })
    return
  }

  if (!step.type) {
    errors.push({ pathStr, path, message: 'Missing "type" field', blocking: true })
    return
  }

  if (!STEP_TYPE_SET.has(step.type)) {
    errors.push({ pathStr, path, message: `Unknown step type "${String(step.type)}"`, blocking: true })
    return
  }

  switch (step.type) {
    case 'delegate':
    case 'delegate_with_escalation':
      if (!step.target?.trim()) {
        errors.push({ pathStr, path, message: '"target" is required', blocking: true })
      }
      if (!step.instruction?.trim()) {
        errors.push({ pathStr, path, message: '"instruction" is required', blocking: true })
      }
      break

    case 'wait_for_signal':
      if (!step.signalName?.trim()) {
        errors.push({ pathStr, path, message: '"signalName" is required', blocking: true })
      }
      if (step.notifyStep) {
        validateNode(step.notifyStep, [...path, PATH_NOTIFY_STEP], errors)
      }
      break

    case 'signal_workflow':
      if (!step.workflowId?.trim()) {
        errors.push({ pathStr, path, message: '"workflowId" is required', blocking: true })
      }
      if (!step.signalName?.trim()) {
        errors.push({ pathStr, path, message: '"signalName" is required', blocking: true })
      }
      break

    case 'fail':
      if (!step.message?.trim()) {
        errors.push({ pathStr, path, message: '"message" is required', blocking: true })
      }
      break

    case 'child_workflow':
    case 'fire_and_forget':
      if (!step.workflowType?.trim()) {
        errors.push({ pathStr, path, message: '"workflowType" is required', blocking: true })
      }
      break

    case 'cross_namespace_start':
      if (!step.workflowType?.trim()) {
        errors.push({ pathStr, path, message: '"workflowType" is required', blocking: true })
      }
      if (!step.namespace?.trim()) {
        errors.push({ pathStr, path, message: '"namespace" is required', blocking: true })
      }
      if (!step.taskQueue?.trim()) {
        errors.push({ pathStr, path, message: '"taskQueue" is required', blocking: true })
      }
      break

    case 'http_request':
      if (!step.url?.trim()) {
        errors.push({ pathStr, path, message: '"url" is required', blocking: true })
      }
      break

    case 'sleep': {
      const s = step.seconds
      if (s === undefined || s === null || typeof s !== 'number' || !Number.isInteger(s) || s < 1 || s > 2592000) {
        errors.push({
          pathStr,
          path,
          message: '"seconds" must be an integer in 1..2592000 (30 days)',
          blocking: true,
        })
      }
      break
    }

    case 'branch':
      if (!step.on?.trim()) {
        errors.push({ pathStr, path, message: '"on" expression is required', blocking: true })
      }
      if (!step.cases || Object.keys(step.cases).length === 0) {
        errors.push({ pathStr, path, message: 'At least one case is required', blocking: true })
      } else {
        for (const [k, v] of Object.entries(step.cases)) {
          if (v && typeof v === 'object') {
            validateNode(v, [...path, k], errors)
          }
        }
      }
      if (step.default && typeof step.default === 'object') {
        validateNode(step.default, [...path, PATH_DEFAULT], errors)
      }
      break

    case 'sequence':
    case 'loop':
      if (!Array.isArray(step.steps) || step.steps.length === 0) {
        errors.push({ pathStr, path, message: '"steps" must be non-empty', blocking: true })
      } else {
        step.steps.forEach((s, i) => validateNode(s, [...path, i], errors))
      }
      break

    case 'parallel':
      if (step.forEach) {
        if (!step.itemVar?.trim()) {
          errors.push({ pathStr, path, message: '"itemVar" is required with forEach', blocking: true })
        }
        if (!step.step) {
          errors.push({ pathStr, path, message: '"step" template is required with forEach', blocking: true })
        } else {
          validateNode(step.step, [...path, PATH_FOREACH_STEP], errors)
        }
      } else if (Array.isArray(step.steps)) {
        step.steps.forEach((s, i) => validateNode(s, [...path, i], errors))
      }
      break
  }

  // Template syntax warning — check only this step's own string properties to avoid duplicate warnings on parents.
  checkOwnTemplates(step, path, pathStr, errors)
}

function checkOwnTemplates(
  step: AnyStep,
  path: StepPath,
  pathStr: string,
  errors: ValidationError[],
) {
  const skip = new Set(['_id', 'steps', 'cases', 'default', 'step', 'notifyStep'])
  let openCount = 0
  let closeCount = 0
  const scan = (val: unknown) => {
    if (typeof val === 'string') {
      openCount += (val.match(/\{\{/g) || []).length
      closeCount += (val.match(/\}\}/g) || []).length
    } else if (Array.isArray(val)) {
      for (const item of val) scan(item)
    } else if (val && typeof val === 'object') {
      for (const v of Object.values(val as Record<string, unknown>)) scan(v)
    }
  }
  for (const [k, v] of Object.entries(step)) {
    if (!skip.has(k)) scan(v)
  }
  if (openCount !== closeCount) {
    errors.push({ pathStr, path, message: 'Unbalanced {{ }} template expression', blocking: false })
  }
}
