import type { AnyStep, StepType } from './editorTypes.ts'

export function makeStep(type: StepType): AnyStep {
  switch (type) {
    case 'sequence':
      return { type: 'sequence', steps: [] }
    case 'parallel':
      return { type: 'parallel', steps: [] }
    case 'loop':
      return { type: 'loop', maxIterations: 5, steps: [] }
    case 'branch':
      return { type: 'branch', on: '{{vars.result}}', cases: { approved: { type: 'break' } } }
    case 'break':
      return { type: 'break' }
    case 'continue':
      return { type: 'continue' }
    case 'fail':
      return { type: 'fail', message: '' }
    case 'noop':
      return { type: 'noop' }
    case 'delegate':
      return { type: 'delegate', target: '', instruction: '' }
    case 'delegate_with_escalation':
      return { type: 'delegate_with_escalation', target: '', instruction: '' }
    case 'wait_for_signal':
      return { type: 'wait_for_signal', signalName: '' }
    case 'signal_workflow':
      return { type: 'signal_workflow', workflowId: '', signalName: '', ignoreFailure: true }
    case 'child_workflow':
      return { type: 'child_workflow', workflowType: '', args: {} }
    case 'fire_and_forget':
      return { type: 'fire_and_forget', workflowType: '', args: {} }
    case 'cross_namespace_start':
      return { type: 'cross_namespace_start', workflowType: '', namespace: '', taskQueue: '', args: {} }
    case 'set_variable':
      return { type: 'set_variable', vars: {} }
    case 'set_attribute':
      return { type: 'set_attribute', attributes: {} }
    case 'http_request':
      return { type: 'http_request', url: '', method: 'GET', timeoutSeconds: 30 }
    case 'sleep':
      return { type: 'sleep', seconds: 60 }
  }
}

export function makeEmptyRoot(): AnyStep {
  return { type: 'sequence', steps: [] }
}
