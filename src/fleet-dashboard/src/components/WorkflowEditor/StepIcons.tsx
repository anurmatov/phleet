import type { StepIconKind } from './editorTypes.ts'

const STEP_ICON_PATHS: Record<StepIconKind, string> = {
  delegate: 'M12 12a3.5 3.5 0 1 0 0-7 3.5 3.5 0 0 0 0 7ZM5.5 20c.7-3.2 3.2-5 6.5-5s5.8 1.8 6.5 5',
  escalate: 'M12 4 3 20h18L12 4Zm0 5.5v4.5M12 17h.01',
  gate: 'M8 11V6a1.5 1.5 0 0 1 3 0v4m0-5a1.5 1.5 0 0 1 3 0v5m0-4a1.5 1.5 0 0 1 3 0v7.5c0 3.5-2.3 6-5.8 6-2.7 0-4.2-1.2-5.6-3.5L4 13.5a1.5 1.5 0 0 1 2.6-1.5L8 14',
  signal: 'M4.9 19.1a10 10 0 0 1 0-14.2M7.8 16.2a6 6 0 0 1 0-8.4M16.2 7.8a6 6 0 0 1 0 8.4M19.1 4.9a10 10 0 0 1 0 14.2M12 13a1 1 0 1 0 0-2 1 1 0 0 0 0 2Z',
  sequence: 'M5 7h14M5 12h14M5 17h9',
  parallel: 'M6 5v14M12 5v14M18 5v14',
  loop: 'M17 2.5 20.5 6 17 9.5M4 11V9a3 3 0 0 1 3-3h13M7 21.5 3.5 18 7 14.5M20 13v2a3 3 0 0 1-3 3H4',
  branch: 'M6 4v16M18 7a2 2 0 1 0 0-4 2 2 0 0 0 0 4ZM6 16c0-4 4-5 7-5.5 3-.4 5-1.2 5-3.5',
  break: 'M18 6 6 18M6 6l12 12',
  continue: 'M5 12h13M13 6l6 6-6 6',
  fail: 'M12 21a9 9 0 1 0 0-18 9 9 0 0 0 0 18ZM9 9l6 6M15 9l-6 6',
  child: 'M6 7.5a2 2 0 1 0 0-4 2 2 0 0 0 0 4ZM6 20.5a2 2 0 1 0 0-4 2 2 0 0 0 0 4ZM18 10a2 2 0 1 0 0-4 2 2 0 0 0 0 4ZM6 7.5v9M18 10c0 3.5-3 4-6 4.2-3 .3-6 .8-6 2.3',
  fire: 'M13 3 5.5 13.5H11L10 21l7.5-10.5H12L13 3Z',
  crossNs: 'M14 5h5v5M19 5l-8 8M11 6H6.5A1.5 1.5 0 0 0 5 7.5v10A1.5 1.5 0 0 0 6.5 19h10a1.5 1.5 0 0 0 1.5-1.5V13',
  variable: 'M8 5c-1.5 0-2 1-2 2.5v2c0 1.5-1 2.5-2 2.5 1 0 2 1 2 2.5v2C6 18 6.5 19 8 19M16 5c1.5 0 2 1 2 2.5v2c0 1.5 1 2.5 2 2.5-1 0-2 1-2 2.5v2c0 1.5-.5 2.5-2 2.5',
  attribute: 'M4 7.5A2.5 2.5 0 0 1 6.5 5h6.1a2 2 0 0 1 1.4.6l5.4 5.4a2 2 0 0 1 0 2.8l-4.6 4.6a2 2 0 0 1-2.8 0l-5.4-5.4a2 2 0 0 1-.6-1.4V7.5ZM9 9.5a.8.8 0 1 0 0-1.6.8.8 0 0 0 0 1.6Z',
  http: 'M12 21a9 9 0 1 0 0-18 9 9 0 0 0 0 18ZM3.5 12h17M12 3a13.5 13.5 0 0 1 0 18M12 3a13.5 13.5 0 0 0 0 18',
  sleep: 'M12 21a9 9 0 1 0 0-18 9 9 0 0 0 0 18Zm0-13.5V12l3 2',
  noop: 'M5 12h14',
}

export function StepIcon({ kind, size = 15 }: { kind: StepIconKind; size?: number }) {
  return (
    <svg
      width={size}
      height={size}
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth="1.8"
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
      focusable="false"
    >
      <path d={STEP_ICON_PATHS[kind]} />
    </svg>
  )
}

export type CanvasToolIcon =
  | 'zoomIn'
  | 'zoomOut'
  | 'fitView'
  | 'dirLR'
  | 'dirTB'
  | 'collapseAll'
  | 'expandAll'
  | 'minimap'
  | 'undo'
  | 'redo'
  | 'duplicate'
  | 'wrap'
  | 'panelLeft'
  | 'panelRight'

const TOOL_ICON_PATHS: Record<CanvasToolIcon, string> = {
  zoomIn: 'M11 19a8 8 0 1 0 0-16 8 8 0 0 0 0 16Zm10 2-4.3-4.3M11 8v6M8 11h6',
  zoomOut: 'M11 19a8 8 0 1 0 0-16 8 8 0 0 0 0 16Zm10 2-4.3-4.3M8 11h6',
  fitView: 'M4 9V5a1 1 0 0 1 1-1h4M20 9V5a1 1 0 0 0-1-1h-4M4 15v4a1 1 0 0 0 1 1h4M20 15v4a1 1 0 0 1-1 1h-4',
  dirLR: 'M4 12h15M14 7l5 5-5 5',
  dirTB: 'M12 4v15M7 14l5 5 5-5',
  collapseAll: 'M4 14h6v6M20 10h-6V4M14 10l7-7M10 14l-7 7',
  expandAll: 'M15 3h6v6M9 21H3v-6M21 3l-7 7M3 21l7-7',
  minimap: 'M3 5a2 2 0 0 1 2-2h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5Zm9 9h6v4h-6v-4Z',
  undo: 'M9 14 4 9l5-5M4 9h10.5a5.5 5.5 0 0 1 0 11H11',
  redo: 'm15 14 5-5-5-5M20 9H9.5a5.5 5.5 0 0 0 0 11H13',
  duplicate: 'M9 9.5A1.5 1.5 0 0 1 10.5 8h8A1.5 1.5 0 0 1 20 9.5v9a1.5 1.5 0 0 1-1.5 1.5h-8A1.5 1.5 0 0 1 9 18.5v-9ZM6 16H5.5A1.5 1.5 0 0 1 4 14.5v-9A1.5 1.5 0 0 1 5.5 4h8A1.5 1.5 0 0 1 15 5.5V6',
  wrap: 'M4 7a2 2 0 0 1 2-2h12a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2V7Zm4 5h8M12 8v8',
  panelLeft: 'M4 5a1 1 0 0 1 1-1h14a1 1 0 0 1 1 1v14a1 1 0 0 1-1 1H5a1 1 0 0 1-1-1V5Zm5-1v16',
  panelRight: 'M4 5a1 1 0 0 1 1-1h14a1 1 0 0 1 1 1v14a1 1 0 0 1-1 1H5a1 1 0 0 1-1-1V5Zm10-1v16',
}

export function ToolIcon({ name, size = 15 }: { name: CanvasToolIcon; size?: number }) {
  return (
    <svg
      width={size}
      height={size}
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth="1.8"
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
      focusable="false"
    >
      <path d={TOOL_ICON_PATHS[name]} />
    </svg>
  )
}
