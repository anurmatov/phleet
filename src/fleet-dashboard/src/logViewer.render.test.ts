import { after, before, test } from 'node:test'
import assert from 'node:assert/strict'
import { fileURLToPath } from 'node:url'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { createServer, type ViteDevServer } from 'vite'

let server: ViteDevServer
before(async () => {
  server = await createServer({ root: fileURLToPath(new URL('..', import.meta.url)), configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null }, appType: 'custom' })
})
after(() => server.close())

const lines = [
  '2026-12-25T10:00:01.5Z warn: Fleet.Agent.Services.ClaudeExecutor[0]',
  '2026-12-25T10:00:01.5Z       claude exited <1>',
  '2026-12-25T10:00:01.5Z          at Fleet.Agent.Program.Main()',
  'warn: retry',
]
const html = async (filter: string) => {
  const { default: LogViewer } = await server.ssrLoadModule('/src/components/LogViewer.tsx')
  return renderToStaticMarkup(createElement(LogViewer, { agentName: 'agent1', log: { lines, filter, paused: false, autoScroll: true } }))
}

test('an entry shows its time, level, short source, message and dimmed stack', async () => {
  const all = await html('all')
  assert.equal(all.match(/class="log-line log-line-warn"/g)?.length, 2)
  assert.match(all, /<span class="log-ts" title="2026-12-25T10:00:01\.5Z">\d\d:\d\d:01 <\/span>/)
  assert.ok(all.includes('<span class="log-level log-level-warn">WRN</span> '
    + '<span class="log-source" title="Fleet.Agent.Services.ClaudeExecutor[0]">ClaudeExecutor</span> '
    + '<span>claude exited &lt;1&gt;</span><span class="log-stack">\n   at Fleet.Agent.Program.Main()</span>'))
  // A line with no .NET header is shown as it came: no pill, nothing removed.
  assert.ok(all.includes('<div class="log-line log-line-warn"><span>warn: retry</span></div>'))
  assert.ok(all.includes('2 / 2 entries'))
})

test('a level that keeps nothing says so in the count', async () => {
  const none = await html('error')
  assert.equal(none.includes('log-line'), false)
  assert.ok(none.includes('0 / 2 entries'))
})
