import { test } from 'node:test'
import assert from 'node:assert/strict'
import { groupLogLines, matchesLog, type LogEntry } from './logFormat.ts'

// Not UTC, so a time shown in UTC would fail. Each test file runs in a process of its own.
process.env.TZ = 'Asia/Tokyo'

const stamp = '2026-12-25T10:00:01.123456789Z'
const stamped = (text: string) => text.split('\n').map(line => `${stamp} ${line}`)
const bodies = (entry: LogEntry) => entry.lines.map(l => l.text)
const stacks = (entry: LogEntry) => entry.lines.filter(l => l.stack).map(l => l.text.trim())

// What the .NET console formatter prints for a warning and for an exception with an inner one.
const WARNING = `warn: ModelContextProtocol.Server.McpServer[570385771]
      Message handler failed for tools/call.
${'      '}
      Second line`
const FAILURE = `fail: Fleet.Agent.Services.ClaudeExecutor[-7]
      Turn failed
      System.ApplicationException: outer
      with a second line
       ---> System.InvalidOperationException: inner cause
         at Program.<<Main>$>g__Boom|0_1() in /app/Program.cs:line 9
         --- End of inner exception stack trace ---
         at Program.Main(String[] args) in /app/Program.cs:line 8`
const INFO = `info: Microsoft.Hosting.Lifetime[14]
      Now listening, 0 errors`

test('a .NET header and its indented lines are one entry, in order, without the padding', () => {
  const entries = groupLogLines(stamped([WARNING, FAILURE, INFO].join('\n')))
  assert.deepEqual(entries.map(e => [e.level, e.source]), [['warn', 'McpServer'], ['error', 'ClaudeExecutor'], ['info', 'Lifetime']])
  assert.deepEqual(bodies(entries[0]), ['Message handler failed for tools/call.', '', 'Second line'])
  assert.deepEqual(bodies(entries[1]), [
    'Turn failed', 'System.ApplicationException: outer', 'with a second line',
    ' ---> System.InvalidOperationException: inner cause',
    '   at Program.<<Main>$>g__Boom|0_1() in /app/Program.cs:line 9',
    '   --- End of inner exception stack trace ---',
    '   at Program.Main(String[] args) in /app/Program.cs:line 8',
  ])
  assert.equal(stacks(entries[1]).length, 3, 'the frames and the marker, not the messages')
})

test('every .NET level has its entry level', () => {
  const levels = ['trce', 'dbug', 'info', 'warn', 'fail', 'crit'].map(l => groupLogLines([`${l}: A.B[0]`, '      text'])[0].level)
  assert.deepEqual(levels, ['debug', 'debug', 'info', 'warn', 'error', 'error'])
})

test('a category is shortened to its last part and kept whole with its event id', () => {
  const of = (category: string) => { const [e] = groupLogLines([`info: ${category}`]); return [e.source, e.category] }
  assert.deepEqual(of('ModelContextProtocol.Server.McpServer[570385771]'), ['McpServer', 'ModelContextProtocol.Server.McpServer[570385771]'])
  assert.deepEqual(of('AttachmentSweeper[0]'), ['AttachmentSweeper', 'AttachmentSweeper[0]'])
})

test('the Docker timestamp becomes a local HH:MM:SS and is kept whole', () => {
  const [entry] = groupLogLines(stamped('hello'))
  assert.equal(entry.time, '19:00:01')
  assert.equal(entry.timestamp, stamp)
  assert.deepEqual(bodies(entry), ['hello'])
})

test('a first word that is not a Docker timestamp stays in the line', () => {
  // `new Date` reads both as dates.
  for (const line of ['1 container found', '2026-12-25 backup done']) {
    const [entry] = groupLogLines([line])
    assert.deepEqual([entry.time, entry.timestamp, bodies(entry)], ['', '', [line]])
  }
})

test('colour codes are removed before a line is read', () => {
  const [entry, ...rest] = groupLogLines([
    `${stamp} \x1b[40m\x1b[1m\x1b[33mwarn\x1b[39m\x1b[22m\x1b[49m: Fleet.Agent.Services.ClaudeExecutor[0]`,
    `${stamp}       \x1b[31mclaude exited\x1b[0m`,
  ])
  assert.equal(rest.length, 0)
  assert.deepEqual([entry.level, entry.source, bodies(entry)], ['warn', 'ClaudeExecutor', ['claude exited']])
  assert.equal(entry.raw.includes('\x1b'), false)
})

test('lines with no .NET header stay as they are, one entry each', () => {
  const lines = ['Starting…', '  - indented step', 'warn: retry', 'info: loaded [3] items', '', '── Log stream ended. Reopen to follow again. ──']
  const entries = groupLogLines(lines)
  assert.deepEqual(entries.map(bodies), lines.map(l => [l]))
  assert.deepEqual(entries.map(e => e.level), ['plain', 'plain', 'warn', 'info', 'plain', 'plain'])
  assert.ok(entries.every(e => !e.category))
})

test('the end-of-stream line is not taken into the entry before it', () => {
  const ended = '── Log stream ended. Reopen to follow again. ──'
  const entries = groupLogLines([...stamped(WARNING), ended])
  assert.deepEqual(entries.map(e => e.level), ['warn', 'plain'])
  assert.deepEqual(bodies(entries[1]), [ended])
})

test('a line the orchestrator withheld stays in the entry it was part of', () => {
  // It arrives without its timestamp and indentation.
  for (const hidden of ['[sensitive log entry hidden]', '[oversized log entry hidden]']) {
    const [header, ...rest] = stamped(FAILURE)
    const entries = groupLogLines([header, hidden, ...rest.slice(1)])
    assert.equal(entries.length, 1)
    assert.equal(bodies(entries[0])[0], hidden)
    assert.equal(stacks(entries[0]).length, 3)
    assert.equal(groupLogLines(['plain line', hidden]).length, 2)
  }
})

test('an unhandled exception, printed with no header, keeps its trace', () => {
  const entries = groupLogLines(stamped(`Unhandled exception. System.ApplicationException: outer
 ---> System.InvalidOperationException: inner cause
   at Program.Boom() in /app/Program.cs:line 9
   --- End of inner exception stack trace ---
   at Program.Main(String[] args) in /app/Program.cs:line 8
Restarting`))
  assert.deepEqual(entries.map(e => [e.level, e.lines.length]), [['error', 5], ['plain', 1]])
})

test('a stream that starts inside an entry loses nothing', () => {
  const tail = stamped(FAILURE).slice(3)
  const entries = groupLogLines([...tail, ...stamped(INFO)])
  assert.equal(entries.slice(0, -1).flatMap(bodies).length, tail.length)
  assert.equal(entries.at(-1)!.source, 'Lifetime')
})

test('a level keeps whole entries, and goes by the header, not by the words under it', () => {
  const entries = groupLogLines(stamped([WARNING, FAILURE, INFO].join('\n')))
  const kept = (filter: 'all' | 'error' | 'warn' | 'info') => entries.filter(e => matchesLog(e, filter, ''))
  assert.equal(kept('all').length, 3)
  assert.deepEqual(kept('warn'), [entries[0]])
  assert.deepEqual(kept('error'), [entries[1]], 'not the info entry that says "0 errors"')
  assert.equal(kept('error')[0].lines.length, 7, 'with its message and stack')
  assert.deepEqual(kept('info'), [entries[2]])
})

test('a line with no .NET header is filtered by its words, under each level it names', () => {
  const [entry] = groupLogLines(['warn: error while connecting'])
  assert.deepEqual((['error', 'warn', 'info'] as const).map(f => matchesLog(entry, f, '')), [true, true, false])
})

test('a search that hits any line keeps the whole entry, in any case, and combines with the level', () => {
  const entries = groupLogLines(stamped([WARNING, FAILURE, INFO].join('\n')))
  const found = (query: string, filter: 'all' | 'warn' = 'all') => entries.filter(e => matchesLog(e, filter, query)).map(e => e.source)
  assert.deepEqual(found('PROGRAM.CS:LINE 9'), ['ClaudeExecutor'], 'a stack line')
  assert.deepEqual(found('modelcontextprotocol.server'), ['McpServer'], 'the full category')
  assert.deepEqual(found('10:00:01'), ['McpServer', 'ClaudeExecutor', 'Lifetime'], 'the timestamp as received')
  assert.deepEqual(found('turn failed', 'warn'), [])
})
