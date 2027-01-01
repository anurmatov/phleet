import { test } from 'node:test'
import assert from 'node:assert/strict'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { createServer } from 'vite'
import { fileURLToPath } from 'node:url'
import type { AttachmentRef, Forwarded } from './chatProtocol'
import type { Entry } from './chatTranscript'
import type { ChatState, PendingSend, StopReason } from './chatConnection'

// Renders the production component with the installed JSX compiler and react-markdown. No HTTP
// listener and no API requests.
test('agent replies are Markdown with safe links and no raw HTML; the person’s own words stay plain text', async () => {
  const server = await createServer({ root: fileURLToPath(new URL('..', import.meta.url)), configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null }, appType: 'custom' })
  try {
    const { default: ChatTranscript } = await server.ssrLoadModule('/src/components/ChatTranscript.tsx')

    const entries: Entry[] = [
      { type: 'you', key: 'e1', seq: 1, at: null, attachments: [], submissionId: 'S1', text: 'Is **this** bold? <b>no</b> [x](https://example.com)' },
      {
        type: 'agent', key: 'e2', seq: 2, at: null, note: null,
        text: [
          'Here is **bold**, `code` and a [link](https://example.com/docs).',
          '',
          '<script>alert(1)</script><img src="https://tracker.example/p.png" onerror="alert(2)">',
          '',
          '[bad](javascript:alert(3)) ![chart](https://images.example/chart.png)',
          '',
          '```',
          'two  spaces',
          '```',
        ].join('\n'),
      },
      { type: 'agent', key: 'e3', seq: 3, at: null, text: '', note: 'The agent had nothing to add.' },
      { type: 'system', key: 'e4', at: null, tone: 'error', text: 'The turn failed.' },
    ]
    const pending: PendingSend[] = [
      { submissionId: 'p1', text: 'not sent', files: [], status: 'failed', acceptedSeq: null, problem: 'Not confirmed.', canRetry: true },
      { submissionId: 'p3', text: 'keep my words', files: [], status: 'failed', acceptedSeq: null,
        problem: 'Reply is unavailable.', canRetry: false, canRemoveReply: true,
        replyTo: { key: 'e2', who: 'agent', text: 'earlier answer' } },
      { submissionId: 'p2', text: 'on its way', files: [], status: 'sending', acceptedSeq: null, problem: null, canRetry: false },
    ]
    const html = renderToStaticMarkup(createElement(ChatTranscript, {
      entries, status: { S1: 'waiting' }, pending, onRetry: () => {}, onDiscard: () => {}, onRemoveReply: () => {},
    }))

    // The person's message: literal text, never Markdown or HTML.
    assert.ok(html.includes('Is **this** bold? &lt;b&gt;no&lt;/b&gt; [x](https://example.com)'), html)
    assert.ok(html.includes('Waiting — the agent is busy with something else'))

    // The agent's reply: Markdown.
    assert.ok(html.includes('<strong>bold</strong>'))
    assert.ok(html.includes('<code>code</code>'))
    assert.ok(html.includes('<pre><code>two  spaces\n</code></pre>'))

    // Every link opens in a new tab with no handle back to this page.
    const links = [...html.matchAll(/<a [^>]*>/g)].map(m => m[0])
    assert.equal(links.length, 2, html)
    for (const link of links) {
      assert.match(link, /target="_blank"/)
      assert.match(link, /rel="noopener noreferrer"/)
    }
    assert.ok(links.some(l => l.includes('href="https://example.com/docs"')))

    // No raw HTML, no script, no image loaded, no javascript: URL.
    assert.doesNotMatch(html, /<script/i)
    assert.doesNotMatch(html, /<img/i)
    assert.doesNotMatch(html, /<[a-z]+[^>]*\son[a-z]+=/i)
    assert.doesNotMatch(html, /href="javascript:/i)
    assert.ok(html.includes('&lt;script&gt;alert(1)&lt;/script&gt;'), 'raw HTML is shown as text')
    // A link whose URL was unsafe keeps its words and loses the link.
    assert.ok(html.includes('<span>bad</span>'), html)
    assert.doesNotMatch(html, /href=""/)
    // An image is a link to it, labelled with its alt text.
    assert.ok(html.includes('<a href="https://images.example/chart.png" target="_blank" rel="noopener noreferrer">chart</a>'))

    // An empty answer shows its note and no empty bubble.
    assert.ok(html.includes('The agent had nothing to add.'))
    assert.equal((html.match(/chat-bubble--agent/g) ?? []).length, 1)

    assert.ok(html.includes('chat-system--error'))
    assert.ok(html.includes('The turn failed.'))

    // Sends not yet in the transcript: a failure with Retry and Discard, and one on its way.
    assert.ok(html.includes('Not confirmed.'))
    assert.match(html, />Retry</)
    assert.match(html, />Discard</)
    assert.match(html, />Remove reply</)
    assert.ok(html.includes('keep my words'))
    assert.ok(html.includes('Sending…'))
    // Read-aloud is off unless the chat service offers it.
    assert.doesNotMatch(html, /Stop reading/)
  } finally { await server.close() }
})

test('reactions: chips say who reacted and which are the reader’s; without a way to react they are only read', async () => {
  const server = await createServer({ root: fileURLToPath(new URL('..', import.meta.url)), configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null }, appType: 'custom' })
  try {
    const { default: ChatTranscript } = await server.ssrLoadModule('/src/components/ChatTranscript.tsx')
    const { NO_REACTIONS, applySnapshot } = await server.ssrLoadModule('/src/chatReactions.ts')
    const entries: Entry[] = [
      { type: 'you', key: 'e1', seq: 1, at: null, attachments: [], submissionId: 'S1', text: 'ship it?' },
      { type: 'turn', key: 'turn:T', at: null, turn: { submissionId: 'T', steps: [{ type: 'agent', key: 'e2', seq: 2, at: null, text: 'looking', note: null, interim: true }], tool: null, startedAt: null, partial: false } },
      { type: 'agent', key: 'e3', seq: 3, at: null, text: 'shipped', note: null },
    ]
    const me = { kind: 'user', id: 'owner', name: 'Owner' }
    const alpha = { kind: 'agent', id: 'alpha', name: 'Alpha' }
    let reactions = applySnapshot(NO_REACTIONS, 'e1', [{ emoji: '👍', actors: [alpha, me] }, { emoji: '👀', actors: [alpha] }], 4)
    reactions = applySnapshot(reactions, 'e2', [{ emoji: '🎉', actors: [me] }], 4)
    const render = (props: object) => renderToStaticMarkup(createElement(ChatTranscript, {
      entries, status: {}, pending: [], onRetry: () => {}, onDiscard: () => {}, principalId: 'owner', reactions,
      cards: new Map([['turn:T', true]]), ...props,
    }))
    const chip = (html: string) => [...html.matchAll(/<button[^>]*class="chat-reaction"[^>]*>/g)].map(m => m[0])

    const html = render({ onReact: () => {} })
    assert.equal(chip(html).length, 3, html)
    assert.match(chip(html)[0], /aria-pressed="true" title="You, Alpha" aria-label="👍 You, Alpha"/)
    assert.match(chip(html)[1], /aria-pressed="false" title="Alpha" aria-label="👀 Alpha"/)
    assert.match(chip(html)[2], /aria-pressed="true" title="You"/)
    assert.equal((html.match(/aria-label="React"/g) ?? []).length, 3, 'each message has the picker, one said mid-turn too')

    const read = render({})
    assert.ok(chip(read).every(c => c.includes('disabled')), read)
    assert.doesNotMatch(read, /aria-label="React"/)
  } finally { await server.close() }
})

test('#996: each message someone wrote has Reply, React and ··· on its line, in that order, one said mid-turn too', async () => {
  const server = await createServer({ root: fileURLToPath(new URL('..', import.meta.url)), configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null }, appType: 'custom' })
  try {
    const { default: ChatTranscript } = await server.ssrLoadModule('/src/components/ChatTranscript.tsx')
    const entries: Entry[] = [
      { type: 'you', key: 'e1', seq: 1, at: null, attachments: [], submissionId: 'S1', text: 'ship it?' },
      { type: 'turn', key: 'turn:T', at: null, turn: { submissionId: 'T', steps: [{ type: 'agent', key: 'e2', seq: 2, at: null, text: 'looking', note: null, interim: true }], tool: null, startedAt: null, partial: false } },
      { type: 'agent', key: 'e3', seq: 3, at: null, text: 'shipped', note: null },
      { type: 'agent', key: 'e4', seq: 4, at: null, text: '', note: null },
      { type: 'system', key: 'e5', at: null, tone: 'info', text: 'Stopped.' },
    ]
    const linked: string[] = []
    const render = (props: object) => renderToStaticMarkup(createElement(ChatTranscript, {
      entries, status: {}, pending: [], onRetry: () => {}, onDiscard: () => {}, cards: new Map([['turn:T', true]]), ...props,
    }))
    /** What is on each message's line. What is behind `···` exists once it is open: the browser suite has it. */
    const lines = (html: string) => html.split('class="chat-meta"').slice(1)
      .map(line => [...line.split('</div>')[0].matchAll(/<button[^>]*aria-label="([^"]*)"/g)].map(m => m[1]))

    const all = render({
      onReply: () => {}, onReact: () => {}, onForward: () => {}, onDelete: () => {}, deleteAny: true, canListen: true,
      linkTo: (key: string) => { linked.push(key); return key },
    })
    const three = ['Reply', 'React', 'More actions']
    // The last has neither words nor files: nothing to reply to, but it can be linked to and deleted.
    assert.deepEqual(lines(all), [three, three, three, ['React', 'More actions']])
    assert.deepEqual(linked, ['e1', 'e2', 'e3', 'e4'])
    // What an agent wrote can be copied in any case. Otherwise there is no menu without something in it.
    assert.deepEqual(lines(render({})), [['More actions'], ['More actions']])
  } finally { await server.close() }
})

test('#986: what answers a deleted message says so', async () => {
  const server = await createServer({ root: fileURLToPath(new URL('..', import.meta.url)), configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null }, appType: 'custom' })
  try {
    const { default: ChatTranscript } = await server.ssrLoadModule('/src/components/ChatTranscript.tsx')
    const actor = (kind: 'user' | 'agent', id: string) => ({ kind, id, name: id })
    const step: Entry = { type: 'agent', key: 'said', seq: 4, at: null, text: 'looking', note: null, interim: true, from: actor('agent', 'agent1') }
    const entries: Entry[] = [
      { type: 'you', key: 'mine', seq: 1, at: null, attachments: [], submissionId: 'S1', text: 'one', from: actor('user', 'u_1') },
      { type: 'you', key: 'theirs', seq: 2, at: null, attachments: [], submissionId: 'S2', text: 'two', from: actor('user', 'owner'), replyTo: 'gone' },
      { type: 'turn', key: 'turn:T', at: null, turn: { submissionId: 'T', steps: [step], tool: null, startedAt: null, partial: false } },
      { type: 'agent', key: 'answer', seq: 5, at: null, text: 'three', note: null, from: actor('agent', 'agent1'), replyTo: 'aged-out' },
      { type: 'system', key: 'notice', at: null, tone: 'info', text: 'Stopped.' },
    ]
    const render = (props: Record<string, unknown>) => renderToStaticMarkup(createElement(ChatTranscript, {
      entries, status: {}, pending: [], onRetry: () => {}, onDiscard: () => {}, cards: new Map([['turn:T', true]]), principalId: 'u_1',
      onReply: () => {}, onReact: () => {}, linkTo: (key: string) => `#${key}`, ...props,
    }))
    const owner = render({ onDelete: () => {}, deleteAny: true, deleted: new Set(['gone']) })
    assert.ok(owner.includes('<div class="chat-quote chat-quote--gone">Deleted message</div>'))
    assert.ok(owner.includes('<div class="chat-quote chat-quote--gone">In reply to an earlier message</div>'))
  } finally { await server.close() }
})

test('a room says who wrote each message, and each running turn has its own card and Stop; a direct thread has none of it', async () => {
  const server = await createServer({ root: fileURLToPath(new URL('..', import.meta.url)), configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null }, appType: 'custom' })
  try {
    const { default: ChatTranscript } = await server.ssrLoadModule('/src/components/ChatTranscript.tsx')
    const mine = { kind: 'user' as const, id: 'u_1', name: 'Member One' }
    const other = { kind: 'user' as const, id: 'owner', name: 'Owner' }
    const agent = (id: string) => ({ kind: 'agent' as const, id, name: id })
    const entries: Entry[] = [
      { type: 'you', key: 'e1', seq: 1, at: null, attachments: [], submissionId: 'M1', text: 'from me', from: mine },
      { type: 'you', key: 'e2', seq: 2, at: null, attachments: [], submissionId: 'M2', text: 'from **them**', from: other, replyTo: 'e1' },
      { type: 'agent', key: 'e3', seq: 3, at: null, note: null, text: '**answer**', from: agent('agent1') },
      { type: 'system', key: 'e4', at: null, tone: 'info', text: 'Stopped.', from: agent('agent2') },
    ]
    const turn = (id: string, tool: string | null) => ({ submissionId: `S-${id}`, agent: agent(id), startedAt: null, steps: [], tool, partial: false })
    const render = (props: object) => renderToStaticMarkup(createElement(ChatTranscript, {
      entries, status: {}, pending: [], onRetry: () => {}, onDiscard: () => {}, principalId: 'u_1', ...props,
    }))
    const html = render({
      live: true, turns: [turn('agent1', 'Read'), turn('agent2', null)],
      stopOf: (t: { agent: { id: string } }) => (t.agent.id === 'agent1' ? 'offer' : null),
    })
    const senders = [...html.matchAll(/<div class="chat-sender"><span class="avatar[^>]*data-initials="(\w+)"[^>]*><\/span>(.*?)<\/div>/g)].map(m => [m[1], m[2]])
    assert.deepEqual(senders, [['O', 'Owner'], ['A', 'agent1<span class="pill">agent</span>']])
    assert.match(html, /chat-bubble--you"><span class="chat-sr-only">You: <\/span>from me</)
    // Another person's words are plain text on the other side, and the reply says they answer mine.
    assert.match(html, /chat-row--other".*?<span class="chat-quote-who">You<\/span>.*?chat-bubble--other">from \*\*them\*\*</)
    assert.ok(html.includes('<strong>answer</strong>'))
    assert.ok(html.includes('agent2: Stopped.'))
    assert.ok(html.includes('agent1 is using Read…') && html.includes('agent2 is working…'))
    assert.deepEqual([...html.matchAll(/aria-label="(Activity of [^"]*|Stop [^"]*)"/g)].map(m => m[1]), ['Activity of agent1', 'Stop agent1', 'Activity of agent2'])

    const direct = renderToStaticMarkup(createElement(ChatTranscript, {
      entries: entries.map(({ from: _from, ...entry }) => entry as Entry), status: {}, pending: [], onRetry: () => {}, onDiscard: () => {},
      agentLabel: 'Agent 1', live: true, turns: [{ ...turn('agent1', 'Read'), agent: undefined }],
    }))
    assert.doesNotMatch(direct, /chat-sender|chat-row--other|chat-turn-stop|agent2: /)
    assert.equal((direct.match(/chat-bubble--you/g) ?? []).length, 2)
    assert.ok(direct.includes('Agent 1 is using Read…') && direct.includes('aria-label="Activity"'))
  } finally { await server.close() }
})

test('an answer shows the message it quotes, in a room and in a direct thread (#934)', async () => {
  const server = await createServer({ root: fileURLToPath(new URL('..', import.meta.url)), configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null }, appType: 'custom' })
  try {
    const { default: ChatTranscript } = await server.ssrLoadModule('/src/components/ChatTranscript.tsx')
    const owner = { kind: 'user' as const, id: 'owner', name: 'Owner' }
    const agent = { kind: 'agent' as const, id: 'agent1', name: 'agent1' }
    const entries: Entry[] = [
      { type: 'you', key: 'e1', seq: 1, at: null, attachments: [], submissionId: 'M1', text: 'is it ready?', from: owner },
      { type: 'agent', key: 'e2', seq: 2, at: null, note: null, text: 'It is.', from: agent, replyTo: 'e1' },
      { type: 'agent', key: 'e3', seq: 3, at: null, note: null, text: 'Gone.', from: agent, replyTo: 'e0' },
      { type: 'agent', key: 'e4', seq: 4, at: null, note: null, text: 'Plain.', from: agent },
    ]
    /** What each answer's row holds, by its key. */
    const rows = (list: Entry[], props: object) => {
      const html = renderToStaticMarkup(createElement(ChatTranscript, {
        entries: list, status: {}, pending: [], onRetry: () => {}, onDiscard: () => {}, ...props,
      }))
      return new Map(html.split('id="chat-e-').slice(1).map(row => [row.slice(0, 2), row]))
    }
    const card = (who: string) => new RegExp(`<button[^>]*class="chat-quote"[^>]*><span class="chat-quote-who">${who}</span><span class="chat-quote-text">is it ready\\?</span></button>.*It is\\.`)

    for (const [html, who] of [
      [rows(entries, { principalId: 'u_1' }), 'Owner'],
      [rows(entries.map(({ from: _from, ...entry }) => entry as Entry), { agentLabel: 'Agent 1' }), 'You'],
    ] as const) {
      assert.match(html.get('e2')!, card(who))
      assert.match(html.get('e3')!, /chat-quote--gone">In reply to an earlier message</)
      assert.doesNotMatch(html.get('e4')!, /chat-quote/)
    }
  } finally { await server.close() }
})

test('pictures: the writer’s where they have one, initials where not; in a direct thread once above each run of the agent’s messages', async () => {
  const server = await createServer({ root: fileURLToPath(new URL('..', import.meta.url)), configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null }, appType: 'custom' })
  try {
    const { default: ChatTranscript } = await server.ssrLoadModule('/src/components/ChatTranscript.tsx')
    const { default: Avatar } = await server.ssrLoadModule('/src/components/Avatar.tsx')
    const agent = { kind: 'agent' as const, id: 'agent1', name: 'Agent One' }
    const other = { kind: 'user' as const, id: 'owner', name: 'Owner' }
    const day = 24 * 60 * 60 * 1000
    const says = (key: string, at: number, from?: typeof agent): Entry => ({ type: 'agent', key, seq: 1, at, note: null, text: `says ${key}`, ...(from ? { from } : {}) })
    const asks = (key: string, at: number, from?: typeof other): Entry =>
      ({ type: 'you', key, seq: 1, at, attachments: [], submissionId: key, text: `asks ${key}`, ...(from ? { from } : {}) })
    const render = (entries: Entry[], props: object) => renderToStaticMarkup(createElement(ChatTranscript, {
      entries, status: {}, pending: [], onRetry: () => {}, onDiscard: () => {}, now: 20 * day,
      avatarOf: (who: { id: string }) => (who.id === 'agent1' ? '/pictures/agent1' : null), ...props,
    }))
    /** Each picture with the message it stands over. */
    const named = (html: string) => [...html.matchAll(/id="chat-e-(\w+)"><div class="chat-sender"><span class="avatar[^>]*>(?:<img src="([^"]*)" alt=""\/>)?<\/span>([^<]*)/g)]
      .map(m => [m[1], m[2], m[3]])

    const direct = render([asks('a1', day), says('b1', day), says('b2', day), says('b3', 3 * day), asks('a2', 3 * day), says('b4', 3 * day)], { agent })
    assert.deepEqual(named(direct), ['b1', 'b3', 'b4'].map(key => [key, '/pictures/agent1', 'Agent One']), direct)
    assert.doesNotMatch(direct, /class="pill"/)

    const room = render([asks('a1', day, other), says('b1', day, agent)], { principalId: 'u_1' })
    assert.deepEqual(named(room), [['a1', undefined, 'Owner'], ['b1', '/pictures/agent1', 'Agent One']], room)

    // The name is beside it, so it is silent, and there is nothing to load without a picture.
    const bare = renderToStaticMarkup(createElement(Avatar, { kind: 'user', id: 'u_1', name: 'Member One', src: null }))
    assert.match(bare, /^<span class="avatar avatar-\d" aria-hidden="true" data-initials="MO" style="[^"]*"><\/span>$/)
  } finally { await server.close() }
})

test('#996: a forwarded message is its note, whose words follow, and those: Markdown only when an agent wrote them', async () => {
  const server = await createServer({ root: fileURLToPath(new URL('..', import.meta.url)), configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null }, appType: 'custom' })
  try {
    const { default: ChatTranscript } = await server.ssrLoadModule('/src/components/ChatTranscript.tsx')
    const you = (key: string, text: string, forwarded: Forwarded, attachments: AttachmentRef[] = []): Entry =>
      ({ type: 'you', key, seq: 1, at: null, attachments, submissionId: key, text, forwarded })
    const html = renderToStaticMarkup(createElement(ChatTranscript, {
      entries: [
        you('a', '*look*\n\n**green**', { fromKind: 'agent', fromName: 'agent1', note: '*look*', words: '**green**' }),
        you('b', '**green** <b>', { fromKind: 'user', fromName: 'Ann', note: '', words: '**green** <b>' }),
        you('c', '', { fromKind: 'user', fromName: 'Ann', note: '', words: '' }, [{ attachmentId: 'f', kind: 'other', contentType: 'application/pdf', byteSize: 3, fileName: 'plan.pdf' }]),
      ],
      status: {}, pending: [], onRetry: () => {}, onDiscard: () => {},
    }))
    const [a, b, c] = html.split(/id="chat-e-/).slice(1)
    assert.match(a, /\*look\*<div class="chat-forwarded chat-forwarded--below-note"><div class="chat-forwarded-from">.*Forwarded from agent1<\/div><div class="chat-markdown">.*<strong>green<\/strong>/)
    assert.match(b, /You: <\/span><div class="chat-forwarded"><div class="chat-forwarded-from">.*Forwarded from Ann<\/div><div class="chat-forwarded-plain">\*\*green\*\* &lt;b&gt;<\/div>/)
    assert.match(c, /plan\.pdf.*Forwarded from Ann<\/div><\/div>/)
  } finally { await server.close() }
})

test('files show by their sniffed type, the same for the person’s messages and the agent’s answers', async () => {
  const server = await createServer({ root: fileURLToPath(new URL('..', import.meta.url)), configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null }, appType: 'custom' })
  try {
    const { default: ChatTranscript } = await server.ssrLoadModule('/src/components/ChatTranscript.tsx')
    const files = (prefix: string) => [
      { attachmentId: `${prefix}img`, kind: 'image', contentType: 'image/png', byteSize: 10, fileName: 'shot.png' },
      { attachmentId: `${prefix}vid`, kind: 'video', contentType: 'video/mp4', byteSize: 2048, fileName: 'clip.mp4' },
      { attachmentId: `${prefix}aud`, kind: 'audio', contentType: 'audio/mpeg', byteSize: 4096, fileName: 'note.mp3' },
      { attachmentId: `${prefix}pdf`, kind: 'document', contentType: 'application/pdf', byteSize: 14, fileName: 'notes.pdf' },
      { attachmentId: `${prefix}bin`, kind: 'other', contentType: 'application/octet-stream', byteSize: 3, fileName: 'data.bin' },
    ]
    const entries: Entry[] = [
      { type: 'you', key: 'e1', seq: 1, at: null, attachments: files('u'), submissionId: 'S1', text: 'mine' },
      { type: 'agent', key: 'e2', seq: 2, at: null, note: null, text: 'theirs', attachments: files('a') },
    ]
    const html = renderToStaticMarkup(createElement(ChatTranscript, {
      entries, status: {}, pending: [], onRetry: () => {}, onDiscard: () => {},
    }))
    const row = (key: string) => html.slice(html.indexOf(`id="chat-e-${key}"`), key === 'e1' ? html.indexOf('id="chat-e-e2"') : undefined)
    for (const [key, prefix] of [['e1', 'u'], ['e2', 'a']]) {
      const markup = row(key)
      const path = (id: string) => `/v1/attachments/${prefix}${id}/content`
      assert.match(markup, new RegExp(`<button type="button" class="chat-picture"[^>]*aria-haspopup="dialog"><img src="${path('img')}"`), markup)
      assert.doesNotMatch(markup, new RegExp(`<a[^>]+href="${path('img')}"`), markup)
      assert.match(markup, new RegExp(`<video src="${path('vid')}" controls="" playsInline="" preload="metadata" aria-label="clip.mp4"`, 'i'), markup)
      assert.match(markup, new RegExp(`<audio src="${path('aud')}" controls="" preload="metadata" aria-label="note.mp3"`), markup)
      // A player comes with a link that saves the file; a PDF and anything else are only that link.
      assert.match(markup, new RegExp(`<a class="chat-media-save" href="${path('vid')}" download="clip.mp4"`), markup)
      assert.match(markup, new RegExp(`<a class="chat-media-save" href="${path('aud')}" download="note.mp3"`), markup)
      assert.match(markup, new RegExp(`<a class="chat-file" href="${path('pdf')}" download="notes.pdf"`), markup)
      assert.match(markup, new RegExp(`<a class="chat-file" href="${path('bin')}" download="data.bin"`), markup)
      assert.equal((markup.match(/<video|<audio|<img/g) ?? []).length, 3, markup)
    }

    // Animated GIFs render inline with a GIF badge and expose a Play/Pause toggle under reduced motion.
    const gifEntry: Entry[] = [
      { type: 'agent', key: 'g1', seq: 3, at: null, note: null, text: '', attachments: [
        { attachmentId: 'gif1', kind: 'image', contentType: 'image/gif', byteSize: 42, fileName: 'wave.gif' },
      ] },
    ]
    const normalGif = renderToStaticMarkup(createElement(ChatTranscript, {
      entries: gifEntry, status: {}, pending: [], onRetry: () => {}, onDiscard: () => {}, reducedMotion: false,
    }))
    assert.match(normalGif, /class="chat-picture chat-picture--gif"[^>]*data-attachment-id="gif1"[^>]*><img src="\/v1\/attachments\/gif1\/content"/, normalGif)
    assert.match(normalGif, /<span class="chat-gif-badge" aria-hidden="true">GIF<\/span>/, normalGif)

    const reducedGif = renderToStaticMarkup(createElement(ChatTranscript, {
      entries: gifEntry, status: {}, pending: [], onRetry: () => {}, onDiscard: () => {}, reducedMotion: true,
    }))
    assert.match(reducedGif, /class="chat-picture chat-picture--gif chat-picture--paused"/, reducedGif)
    assert.match(reducedGif, /<img src="\/v1\/attachments\/gif1\/content" alt="wave\.gif" loading="lazy" class="chat-gif-hidden"/, reducedGif)
    assert.match(reducedGif, /<button type="button" class="chat-gif-badge chat-gif-toggle" aria-label="Play wave\.gif" aria-pressed="false">▶ GIF<\/button>/, reducedGif)
  } finally { await server.close() }
})

test('the connection line says where the thread stands and offers only actions that can help', async () => {
  const server = await createServer({ root: fileURLToPath(new URL('..', import.meta.url)), configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null }, appType: 'custom' })
  try {
    const { ConnectionLine } = await server.ssrLoadModule('/src/components/ChatView.tsx')
    const { emptyTranscript } = await server.ssrLoadModule('/src/chatTranscript.ts')
    const base: ChatState = {
      phase: 'live', connectedOnce: true, stopReason: null, problem: null, conversationId: 'C1',
      transcript: emptyTranscript(), reactions: new Map(), canReact: false, deleted: new Set(), pending: [], limits: { inboundTextBytes: 32768, catchUpLimitMax: 1000 },
      speech: { stt: false, tts: false }, stopping: false, stoppingTurns: [], notice: null, filesOff: false, older: 'idle', pendingTail: null, jump: null, newer: 'idle',
    }
    const line = (patch: Partial<ChatState>) =>
      renderToStaticMarkup(createElement(ConnectionLine, { state: { ...base, ...patch }, onReconnect: () => {} }))
    const buttons = (html: string) => [...html.matchAll(/<button[^>]*>([^<]*)<\/button>/g)].map(m => m[1])

    assert.match(line({}), />Connected</)
    assert.match(line({ phase: 'connecting', connectedOnce: false }), />Connecting…</)
    assert.match(line({ phase: 'connecting', connectedOnce: true }), />Reconnecting…</)

    const waiting = line({ phase: 'waiting', problem: 'The connection to the chat service was lost.' })
    assert.ok(waiting.includes('The connection to the chat service was lost. Reconnecting shortly.'))
    assert.deepEqual(buttons(waiting), ['Reconnect now'])

    const stopped = (stopReason: StopReason) => line({ phase: 'stopped', stopReason, problem: `problem: ${stopReason}` })
    assert.deepEqual(buttons(stopped('superseded')), ['Use it here'])
    assert.deepEqual(buttons(stopped('agent-unavailable')), ['Try again'])
    assert.deepEqual(buttons(stopped('signed-out')), ['Try again'])
    assert.deepEqual(buttons(stopped('refused')), ['Try again'])
    // Asking again cannot change these, so nothing is offered.
    assert.deepEqual(buttons(stopped('not-set-up')), [])
    assert.deepEqual(buttons(stopped('forbidden')), [])
    assert.ok(stopped('not-set-up').includes('problem: not-set-up'))
  } finally { await server.close() }
})
