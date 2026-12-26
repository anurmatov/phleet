// Run with `npm test` (node --test, Node ≥ 22.18 strips the types). Type-checked by `tsc -b`.
import { test } from 'node:test'
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { createServer } from 'vite'
import { fileURLToPath } from 'node:url'
import type { ActivityState } from './activityFeed.ts'
import type { ActivityStreamEntry } from './types.ts'

const root = fileURLToPath(new URL('..', import.meta.url))

function toolEntry(seq: number, text: string, truncated = false): ActivityStreamEntry {
  return {
    itemId: 1,
    seq,
    kind: 'tool',
    text,
    truncated,
    at: '2026-01-02T03:04:05Z',
    agent: 'agent1',
    itemKind: 'turn',
    origin: 'workflow',
    status: 'running',
    title: 'Check PR',
    namespace: null,
    workflowId: null,
    runId: null,
  }
}

test('ActivityStream only applies 3-line clamping class to expandable tool rows', async () => {
  const server = await createServer({
    root,
    configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null },
    appType: 'custom',
  })
  try {
    const { default: ActivityStream } = await server.ssrLoadModule('/src/components/ActivityStream.tsx')
    const shortPreview = 'run_command: gh pr view 98 --repo org/repo'
    const singleLineUnderLimit = 'run_command: ' + 'a'.repeat(170) // 183 chars, <= 200 and 1 line (not expandable)
    const longPreview = 'run_command: ' + 'b'.repeat(220) // > 200 chars (expandable)
    const multiLinePreview = 'line1\nline2\nline3\nline4' // > 3 lines (expandable)

    const state: ActivityState = {
      pinned: [],
      feed: [],
      steps: [
        toolEntry(0, shortPreview),
        toolEntry(1, singleLineUnderLimit),
        toolEntry(2, longPreview, true),
        toolEntry(3, multiLinePreview),
      ],
      working: [],
      more: false,
      loadingMore: false,
      details: new Map(),
      loading: false,
      live: true,
      error: null,
    }

    const html = renderToStaticMarkup(createElement(ActivityStream, {
      state,
      avatarOf: () => null,
      onLoadOlder: () => {},
      onAtEnd: () => {},
      onOpenRun: () => {},
      onViewLogs: () => {},
    }))

    // Non-expandable tool rows render as <div> without the expandable/clamped modifier class.
    const divTools = html.match(/<div class="act-tool">[\s\S]*?<\/div>/g) ?? []
    assert.equal(divTools.length, 2)
    assert.ok(divTools[0].includes(shortPreview))
    assert.ok(divTools[1].includes(singleLineUnderLimit))
    assert.ok(!divTools.some(d => d.includes('act-tool--expandable')))

    // Expandable tool rows render as <button class="act-tool act-tool--expandable" aria-expanded="false">.
    const buttonTools = html.match(/<button type="button" class="act-tool act-tool--expandable" aria-expanded="false">[\s\S]*?<\/button>/g) ?? []
    assert.equal(buttonTools.length, 2)
    assert.ok(buttonTools[0].includes(longPreview))
    assert.ok(buttonTools[0].includes('(shortened)'))
    assert.ok(buttonTools[1].includes(multiLinePreview))

    // CSS clamps only collapsed expandable rows, never unexpandable .act-tool-text blocks.
    const css = readFileSync(`${root}/src/styles/activity.css`, 'utf8')
    assert.match(css, /^\.act-tool-text\s*\{\s*display:\s*block;/m)
    assert.doesNotMatch(css, /^\.act-tool-text\s*\{[^}]*-webkit-line-clamp/m)
    assert.match(css, /^\.act-tool--expandable:not\(\.is-open\)\s+\.act-tool-text\s*\{[^}]*-webkit-line-clamp:\s*3/m)
  } finally {
    await server.close()
  }
})

test('ActivityStream renders completed private chat and telegram turns as quiet lines without message bubbles (#904)', async () => {
  const server = await createServer({
    root,
    configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null },
    appType: 'custom',
  })
  try {
    const { default: ActivityStream } = await server.ssrLoadModule('/src/components/ActivityStream.tsx')
    const { default: ActivityCard } = await server.ssrLoadModule('/src/components/ActivityCard.tsx')
    const resultEntry = (
      itemId: number,
      origin: ActivityStreamEntry['origin'],
      text: string,
      status: ActivityStreamEntry['status'] = 'done',
    ): ActivityStreamEntry => ({
      itemId,
      seq: 2,
      kind: 'result',
      text,
      truncated: false,
      at: '2026-01-02T03:04:05Z',
      agent: 'agent1',
      itemKind: 'turn',
      origin,
      status,
      title: origin === 'workflow' ? 'Review PR' : null,
      namespace: null,
      workflowId: null,
      runId: null,
    })

    const state: ActivityState = {
      pinned: [],
      feed: [],
      steps: [
        resultEntry(1, 'chat', 'agent1 → user1', 'done'),
        resultEntry(2, 'telegram', 'agent1 → Sample Owner', 'done'),
        resultEntry(3, 'telegram', 'agent1 → chat', 'failed'),
        resultEntry(4, 'workflow', 'Workflow completed cleanly.', 'done'),
      ],
      working: [],
      more: false,
      loadingMore: false,
      details: new Map(),
      loading: false,
      live: true,
      error: null,
    }

    const html = renderToStaticMarkup(createElement(ActivityStream, {
      state,
      avatarOf: () => null,
      onLoadOlder: () => {},
      onAtEnd: () => {},
      onOpenRun: () => {},
      onViewLogs: () => {},
    }))

    // Three quiet private chat lines with Logs buttons and failed pill only on the failed one.
    const privateLines = html.match(/<p data-step(?:="[^"]*")? class="act-stream-private">[\s\S]*?<\/p>/g) ?? []
    assert.equal(privateLines.length, 3)
    assert.ok(privateLines[0].includes('agent1 → user1'))
    assert.ok(privateLines[0].includes('Logs'))
    assert.ok(!privateLines[0].includes('pill'))
    assert.ok(privateLines[1].includes('agent1 → Sample Owner'))
    assert.ok(privateLines[2].includes('agent1 → chat'))
    assert.ok(privateLines[2].includes('failed'))

    // Only the non-private workflow result renders inside a chat bubble.
    const bubbles = html.match(/chat-bubble--agent/g) ?? []
    assert.equal(bubbles.length, 1)
    assert.ok(html.includes('Workflow completed cleanly.'))

    // ActivityCard shows agent → recipient on private chat/telegram cards.
    const cardHtml = renderToStaticMarkup(createElement(ActivityCard, {
      card: {
        id: 10, kind: 'turn', origin: 'telegram', agent: 'agent1', sender: 'Sample Owner',
        title: null, status: 'done', lastStep: null, stepCount: 1, rev: 1,
        namespace: null, workflowId: null, runId: null,
        startedAt: '2026-01-02T03:04:05Z', updatedAt: '2026-01-02T03:04:06Z', endedAt: '2026-01-02T03:04:06Z',
      },
      details: new Map(),
      onToggle: () => {},
      onOpenRun: () => {},
      onViewLogs: () => {},
    }))
    assert.ok(cardHtml.includes('agent1 → Sample Owner'))
    assert.ok(cardHtml.includes('Telegram message'))
  } finally {
    await server.close()
  }
})
