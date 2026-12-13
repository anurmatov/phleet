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
      structural: true,
    }]
  }
  if (!isObject(parsed)) {
    return [{ pathStr: 'root', path: [], message: 'Root must be a JSON object', blocking: true, structural: true }]
  }
  return validateTree(parsed as AnyStep)
}

/** Shown instead of saving while the JSON view holds edits that were never applied to the canvas. */
export const UNAPPLIED_JSON_MESSAGE = 'Apply or reset the JSON edits first'

/**
 * Why Save must not run, or null. Save writes the canvas tree, so with an unapplied JSON draft it
 * would drop the draft and report success.
 */
export function saveBlocker(jsonDraftDirty: boolean, errors: ValidationError[]): 'unapplied-json' | 'invalid' | null {
  if (jsonDraftDirty) return 'unapplied-json'
  if (errors.some(e => e.blocking)) return 'invalid'
  return null
}

function isObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}

type FieldType = 'string' | 'number' | 'boolean' | 'object' | 'array'

/**
 * JSON type of each step field, as the engine's StepDefinition records declare it. A value of another
 * type fails the engine's load and is not something the editor can draw, so it is structural.
 */
const FIELD_TYPES: Record<string, FieldType> = {
  name: 'string', outputVar: 'string', forEach: 'string', itemVar: 'string', on: 'string',
  message: 'string', target: 'string', instruction: 'string', repo: 'string', statusVar: 'string',
  signalName: 'string', phase: 'string', bindTo: 'string', bindField: 'string', visitVar: 'string',
  workflowId: 'string', workflowType: 'string', namespace: 'string', taskQueue: 'string',
  url: 'string', method: 'string',
  maxIterations: 'number', timeoutMinutes: 'number', maxIncompleteRetries: 'number',
  reminderIntervalMinutes: 'number', maxReminders: 'number', executionTimeoutMinutes: 'number',
  timeoutSeconds: 'number', seconds: 'number',
  ignoreFailure: 'boolean', retryOnIncomplete: 'boolean', noRedelivery: 'boolean',
  autoCompleteOnTimeout: 'boolean', required: 'boolean',
  payload: 'object', args: 'object', vars: 'object', delegatedGuard: 'object',
  cases: 'object', default: 'object', step: 'object', notifyStep: 'object',
  steps: 'array', expectedStatusCodes: 'array',
}

const FIELD_TYPE_LABEL: Record<FieldType, string> = {
  string: 'a string', number: 'a number', boolean: 'true or false', object: 'an object', array: 'an array',
}

function hasFieldType(value: unknown, type: FieldType): boolean {
  switch (type) {
    case 'string': return typeof value === 'string'
    // JsonSerializerDefaults.Web also reads a number from a numeric string.
    case 'number': return typeof value === 'number' || (typeof value === 'string' && value.trim() !== '' && Number.isFinite(Number(value)))
    case 'boolean': return typeof value === 'boolean'
    case 'object': return isObject(value)
    case 'array': return Array.isArray(value)
  }
}

/**
 * set_attribute.attributes: the engine's Dictionary<string, string>, a JSON object of text values.
 * The engine cannot load an array (such as a legacy draft's [{ name, value }] rows) or other values.
 */
function validAttributes(value: unknown): boolean {
  if (value === undefined || value === null) return true
  return isObject(value) && Object.values(value).every(v => v === null || typeof v === 'string')
}

/** Reports every wrong-typed field of this step; true when there were none. */
function checkFieldTypes(step: Record<string, unknown>, path: StepPath, pathStr: string, errors: ValidationError[]): boolean {
  let ok = true
  for (const [key, type] of Object.entries(FIELD_TYPES)) {
    const value = step[key]
    if (value === undefined || value === null || hasFieldType(value, type)) continue
    errors.push({ pathStr, path, message: `"${key}" must be ${FIELD_TYPE_LABEL[type]}`, blocking: true, structural: true })
    ok = false
  }
  return ok
}

function validateNode(node: unknown, path: StepPath, errors: ValidationError[], notifySlot = false) {
  const pathStr = formatStepPath(path)

  if (!isObject(node)) {
    errors.push({ pathStr, path, message: 'Step must be an object', blocking: true, structural: true })
    return
  }

  // WaitForSignalStep.NotifyStep is a concrete DelegateStep in the engine: it needs no "type".
  const type = notifySlot && node.type === undefined ? 'delegate' : node.type
  if (notifySlot && type !== 'delegate') {
    errors.push({ pathStr, path, message: 'notifyStep is always a delegate: set "type" to "delegate" or leave it out', blocking: true, structural: true })
    return
  }

  if (type === undefined || type === null || type === '') {
    errors.push({ pathStr, path, message: 'Missing "type" field', blocking: true, structural: true })
    return
  }

  if (typeof type !== 'string' || !STEP_TYPE_SET.has(type)) {
    errors.push({ pathStr, path, message: `Unknown step type "${String(type)}"`, blocking: true, structural: true })
    return
  }

  if (!checkFieldTypes(node, path, pathStr, errors)) return
  if (type === 'set_attribute' && !validAttributes(node.attributes)) {
    errors.push({ pathStr, path, message: '"attributes" must be an object of names and text values', blocking: true, structural: true })
    return
  }
  const step = node as AnyStep

  switch (type) {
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
        validateNode(step.notifyStep, [...path, PATH_NOTIFY_STEP], errors, true)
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
          validateNode(v, [...path, k], errors)
        }
      }
      if (step.default) {
        validateNode(step.default, [...path, PATH_DEFAULT], errors)
      }
      break

    case 'sequence':
      // An empty sequence is a valid no-op in the engine, also as a branch default.
      if (!Array.isArray(step.steps)) {
        errors.push({ pathStr, path, message: '"steps" is required', blocking: true })
      } else {
        step.steps.forEach((s, i) => validateNode(s, [...path, i], errors))
      }
      break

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
