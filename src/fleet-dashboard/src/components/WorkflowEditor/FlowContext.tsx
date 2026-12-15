import { createContext, useContext } from 'react'
import type { StepPath } from './editorTypes.ts'
import type { InsertTarget } from './treeToFlow.ts'

export interface FlowActionsContextValue {
  onSelectPath: (path: StepPath) => void
  onSelectStart?: () => void
  onToggleCollapse: (nodeId: string) => void
  onOpenInsert: (target: InsertTarget, anchor: { x: number; y: number }) => void
  onDeletePath: (path: StepPath) => void
  onDuplicatePath: (path: StepPath) => void
  onMovePath: (path: StepPath, delta: -1 | 1) => void
  onWrapPath: (path: StepPath, container: 'loop' | 'branch' | 'parallel') => void
}

const noop = () => {}

export const FlowActionsContext = createContext<FlowActionsContextValue>({
  onSelectPath: noop,
  onToggleCollapse: noop,
  onOpenInsert: noop,
  onDeletePath: noop,
  onDuplicatePath: noop,
  onMovePath: noop,
  onWrapPath: noop,
})

export function useFlowActions(): FlowActionsContextValue {
  return useContext(FlowActionsContext)
}
