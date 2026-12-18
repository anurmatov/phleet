import type { WorkflowEvent } from '../../types.ts'
import type { AnyStep, StepPath } from './editorTypes.ts'

export type RunInput = Record<string, unknown>
export type RunSelection = StepPath | 'start'

export function runSelection(selected: RunSelection | null, focusPath: StepPath | null | undefined): RunSelection {
  return selected ?? focusPath ?? 'start'
}

export function readWorkflowStart(history: readonly WorkflowEvent[], fallbackStart: string) {
  const event = history.find(e => e.eventType === 'WorkflowStarted')
  const raw = event?.inputSummary ?? null
  let inputs: RunInput | null = null
  if (raw) {
    try {
      const value: unknown = JSON.parse(raw)
      if (value && typeof value === 'object' && !Array.isArray(value)) inputs = value as RunInput
    } catch {
      // A bounded summary can be truncated or hold more than one argument. Show it as text.
    }
  }
  const startedAt = event?.timestamp ?? fallbackStart
  const delay = event?.startDelaySeconds
  const delaySeconds = typeof delay === 'number' && Number.isSafeInteger(delay) && delay > 0 ? delay : null
  const fire = new Date(Date.parse(startedAt) + (delaySeconds ?? 0) * 1000)
  return { inputs, raw, startedAt, delaySeconds, scheduledAt: delaySeconds && Number.isFinite(fire.getTime()) ? fire : null }
}

export function formatStartDelay(seconds: number): string {
  if (seconds < 60) return `${seconds}s`
  const minutes = Math.floor(seconds / 60)
  const units = [Math.floor(minutes / 1440), Math.floor(minutes / 60) % 24, minutes % 60]
  return units.map((value, index) => value ? `${value}${'dhm'[index]}` : '').filter(Boolean).join(' ')
}

export function inputText(value: unknown): string {
  return typeof value === 'string' ? value : JSON.stringify(value, null, 2) ?? ''
}

export function previewRunInput(template: string, inputs: RunInput | null): string {
  if (!inputs) return template
  return template.replace(/\{\{\s*input\.([a-zA-Z_][a-zA-Z0-9_]*)\s*\}\}/g, (token, key: string) =>
    Object.prototype.hasOwnProperty.call(inputs, key) ? inputText(inputs[key]) : token)
}

/** Every string inside `value`, however deep, with its {{input.*}} tokens filled in. */
function previewRunValue(value: unknown, inputs: RunInput): unknown {
  if (typeof value === 'string') return previewRunInput(value, inputs)
  if (Array.isArray(value)) return value.map(item => previewRunValue(item, inputs))
  if (value && typeof value === 'object')
    return Object.fromEntries(Object.entries(value).map(([key, item]) => [key, previewRunValue(item, inputs)]))
  return value
}

export function previewRunStep(step: AnyStep, inputs: RunInput | null): AnyStep {
  if (!inputs) return step
  const preview = { ...step }
  for (const key of ['target', 'instruction', 'signalName', 'phase', 'workflowType', 'on', 'forEach', 'url', 'message',
    'taskQueue', 'namespace'] as const) {
    const value = step[key]
    if (typeof value === 'string') preview[key] = previewRunInput(value, inputs)
  }
  // #812: the arguments a child, fire-and-forget or cross-namespace step passes on.
  if (step.args) preview.args = previewRunValue(step.args, inputs) as Record<string, unknown>
  return preview
}
