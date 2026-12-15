#!/usr/bin/env node
/**
 * Generates dark and light SVG variants of Phleet's diagrams in `.github/assets/`
 * from one shared layout & token source so dark and light themes never drift.
 *
 * Usage:
 *   node scripts/generate-diagrams.mjs           # write all SVGs
 *   node scripts/generate-diagrams.mjs --check   # fail if tracked SVGs differ from generated output
 */
import fs from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

const __dirname = path.dirname(fileURLToPath(import.meta.url))
const REPO_ROOT = path.resolve(__dirname, '..')
const ASSETS_DIR = path.join(REPO_ROOT, '.github', 'assets')

const FONT_SANS = "-apple-system, BlinkMacSystemFont, 'Segoe UI', Inter, Helvetica, Arial, sans-serif"

// Aligned with src/fleet-dashboard/src/styles/tokens.css
const THEMES = {
  dark: {
    bg: '#0b0d10',
    dot: '#242932',
    surface: '#13161b',
    border: '#28303b',
    borderStrong: '#3a4454',
    text: '#e8ebf0',
    text2: '#a4adba',
    line: '#8190a5',
    mint: '#3ecf8e',
    mintBg: '#10261e',
    mintBorder: '#235e45',
    blue: '#6ea8ff',
    blueBg: '#122036',
    blueBorder: '#274878',
    purple: '#b193ff',
    purpleBg: '#1e1733',
    purpleBorder: '#433375',
    amber: '#f2b544',
    amberBg: '#2a2010',
    amberBorder: '#61471c',
    coral: '#f47067',
    coralBg: '#2c1515',
    coralBorder: '#662d2a',
  },
  light: {
    bg: '#f5f6f8',
    dot: '#cfd6e0',
    surface: '#ffffff',
    border: '#d6dde7',
    borderStrong: '#b8c2d1',
    text: '#151a21',
    text2: '#4b5666',
    line: '#798596',
    mint: '#08734e',
    mintBg: '#e7f6f0',
    mintBorder: '#8fd4ba',
    blue: '#2563d8',
    blueBg: '#ecf2fe',
    blueBorder: '#a9c5f7',
    purple: '#7446d8',
    purpleBg: '#f2edfd',
    purpleBorder: '#c5b0f3',
    amber: '#8c5100',
    amberBg: '#fdf4e4',
    amberBorder: '#e8c88c',
    coral: '#ae3329',
    coralBg: '#fdeceb',
    coralBorder: '#efb0ab',
  },
}

function esc(str) {
  return String(str)
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
}

function svgShell(width, height, title, t, body) {
  return `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ${width} ${height}" width="${width}" height="${height}" role="img" aria-labelledby="diagram-title" font-family="${FONT_SANS}">
  <title id="diagram-title">${esc(title)}</title>
  <defs>
    <pattern id="dot-grid" x="0" y="0" width="24" height="24" patternUnits="userSpaceOnUse">
      <circle cx="12" cy="12" r="1" fill="${t.dot}" opacity="0.65"/>
    </pattern>
    <marker id="arr" viewBox="0 0 10 10" refX="8.5" refY="5" markerWidth="7" markerHeight="7" orient="auto-start-reverse">
      <path d="M1 1.5 L8.5 5 L1 8.5 z" fill="${t.line}"/>
    </marker>
    <marker id="arr-mint" viewBox="0 0 10 10" refX="8.5" refY="5" markerWidth="7" markerHeight="7" orient="auto-start-reverse">
      <path d="M1 1.5 L8.5 5 L1 8.5 z" fill="${t.mint}"/>
    </marker>
    <marker id="arr-blue" viewBox="0 0 10 10" refX="8.5" refY="5" markerWidth="7" markerHeight="7" orient="auto-start-reverse">
      <path d="M1 1.5 L8.5 5 L1 8.5 z" fill="${t.blue}"/>
    </marker>
    <marker id="arr-purple" viewBox="0 0 10 10" refX="8.5" refY="5" markerWidth="7" markerHeight="7" orient="auto-start-reverse">
      <path d="M1 1.5 L8.5 5 L1 8.5 z" fill="${t.purple}"/>
    </marker>
    <marker id="arr-amber" viewBox="0 0 10 10" refX="8.5" refY="5" markerWidth="7" markerHeight="7" orient="auto-start-reverse">
      <path d="M1 1.5 L8.5 5 L1 8.5 z" fill="${t.amber}"/>
    </marker>
    <marker id="arr-coral" viewBox="0 0 10 10" refX="8.5" refY="5" markerWidth="7" markerHeight="7" orient="auto-start-reverse">
      <path d="M1 1.5 L8.5 5 L1 8.5 z" fill="${t.coral}"/>
    </marker>
  </defs>
  <rect width="${width}" height="${height}" rx="14" fill="${t.bg}"/>
  <rect width="${width}" height="${height}" rx="14" fill="url(#dot-grid)"/>
  <rect x="0.75" y="0.75" width="${width - 1.5}" height="${height - 1.5}" rx="13.5" fill="none" stroke="${t.border}" stroke-width="1.5"/>
${body}
</svg>
`
}

function label(x, y, text, color, size = 16, weight = 400, anchor = 'middle') {
  return `<text x="${x}" y="${y}" text-anchor="${anchor}" font-size="${size}" font-weight="${weight}" fill="${color}">${esc(text)}</text>`
}

function box(t, x, y, w, h, tone, dashed = false) {
  const stroke = tone ? t[tone + 'Border'] : t.borderStrong
  const fill = tone ? t[tone + 'Bg'] : t.surface
  return `<rect x="${x}" y="${y}" width="${w}" height="${h}" rx="12" fill="${fill}" stroke="${stroke}" stroke-width="1.5"${dashed ? ' stroke-dasharray="6 4"' : ''}/>`
}

function card(t, x, y, w, title, lines = [], tone, dashed) {
  const cx = x + w / 2
  return [
    box(t, x, y, w, 54 + lines.length * 22, tone, dashed),
    label(cx, y + 33, title, t[tone] || t.text, 18, 700),
    ...lines.map((line, i) => label(cx, y + 56 + i * 22, line, t.text2)),
  ].join('\n')
}

function line(t, d, tone = 'line', arrow = true, dashed = false) {
  const marker = tone === 'line' ? 'arr' : 'arr-' + tone
  return `<path d="${d}" fill="none" stroke="${t[tone]}" stroke-width="2" stroke-linejoin="round"${arrow ? ` marker-end="url(#${marker})"` : ''}${dashed ? ' stroke-dasharray="6 5"' : ''}/>`
}

// Each technical figure fits a single documentation column. Coordinates are in SVG pixels.
function figure(t, height, title, subtitle, elements) {
  return svgShell(720, height, title, t, [
    `<path d="M28 26C42 26 35 35 50 35M28 44C42 44 35 35 50 35M28 35H54" stroke="${t.mint}" stroke-width="4" stroke-linecap="round" fill="none"/>`,
    label(68, 44, title, t.text, 25, 700, 'start'),
    label(28, 71, subtitle, t.text2, 16, 400, 'start'),
    ...elements,
  ].join('\n'))
}

const roles = [
  ['Budget helper', 'Compare spending', 'mint', 'M3 7V5a2 2 0 0 1 2-2h13v4M3 7h18v14H5a2 2 0 0 1-2-2ZM21 12h-6v4h6'],
  ['Quiz host', 'Play in a group', 'blue', 'M4 4h16v13H9l-5 4ZM9 9a3 3 0 1 1 4 3l-1 1M12 15h.1'],
  ['Researcher', 'Find options', 'purple', 'M17 10a7 7 0 1 1-14 0 7 7 0 1 1 14 0ZM15 15l6 6'],
  ['Developer', 'Build a feature', 'amber', 'M7 7l-5 5 5 5M17 7l5 5-5 5M14 4l-4 16'],
]

function renderRoles(t, narrow = false) {
  const w = narrow ? 360 : 960
  const cx = w / 2
  const columns = narrow ? 2 : 4
  const step = narrow ? 172 : 232
  const gap = narrow ? 6 : 10
  const bottom = narrow ? 454 : 318
  const agents = roles.map(([title, job, tone, icon], i) => {
    const x = cx + (i % columns - (columns - 1) / 2) * step
    const y = 164 + Math.floor(i / columns) * 136
    return [
      box(t, x - step / 2 + gap, y, step - 2 * gap, 118),
      `<circle cx="${x}" cy="${y + 33}" r="21" fill="${t[tone + 'Bg']}"/>`,
      `<path transform="translate(${x - 12} ${y + 21})" d="${icon}" fill="none" stroke="${t[tone]}" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"/>`,
      label(x, y + 78, title, t.text, narrow ? 17 : 20, 700),
      label(x, y + 101, job, t.text2, narrow ? 15 : 17),
    ].join('\n')
  })
  return svgShell(w, bottom + 92, 'Meet your fleet', t, [
    label(cx, 40, 'You', t.text, 22, 700),
    label(cx, 66, 'Web Chat   ·   Telegram   ·   iOS', t.text2, 17),
    // On a phone, branch from the center so neither row appears to report to the other.
    narrow
      ? line(t, 'M180 136V454M94 223H266M94 359H266', 'line', false)
      : line(t, 'M480 136V150M132 150H828M132 150V318M364 150V318M596 150V318M828 150V318', 'line', false),
    card(t, cx - 84, 82, 168, 'Phleet', [], 'mint'),
    ...agents,
    box(t, 14, bottom, w - 28, 72, 'mint'),
    label(cx, bottom + 29, 'You choose what each agent can use', t.mint, narrow ? 16 : 18, 700),
    label(cx, bottom + 53, 'Tools   ·   Memory   ·   Schedules', t.text, 16),
  ].join('\n'))
}

function renderArchitecture(t) {
  return figure(t, 740, 'Inside a Phleet installation', 'Each agent has a container. The services below support the whole team.', [
    card(t, 28, 100, 322, 'Web Chat and iOS', ['Dashboard → Comms'], 'mint'),
    card(t, 370, 100, 322, 'Telegram', ['Optional bot per agent'], 'mint'),
    line(t, 'M189 176V206'),
    line(t, 'M531 176V206'),
    card(t, 28, 206, 322, 'RabbitMQ', ['Queues messages for agents'], 'blue'),
    card(t, 370, 206, 322, 'Agent inbox', ['Bot receives messages directly'], 'blue'),
    line(t, 'M189 282V314'),
    line(t, 'M531 282V314'),
    card(t, 28, 314, 664, 'Your agents', ['A model, instructions and tool grants for each role'], 'mint'),
    line(t, 'M360 390V428M132 428H588', 'line', false),
    ...[132, 360, 588].map(x => line(t, `M${x} 428V460`)),
    card(t, 28, 460, 208, 'Memory', ['fleet-memory', 'Qdrant'], 'purple'),
    card(t, 256, 460, 208, 'Workflows', ['Temporal bridge', 'Temporal + Postgres'], 'blue'),
    card(t, 484, 460, 208, 'File sharing', ['S3 storage', 'SeaweedFS or MinIO'], 'amber'),
    card(t, 28, 590, 664, 'Orchestrator', ['Manages sign-in, agent configuration and containers', 'Stores configuration in MySQL and controls the host Docker daemon']),
    label(360, 718, 'Workflow tasks and results travel through RabbitMQ.', t.text2),
  ])
}

function renderTaskFlow(t) {
  const lanes = ['You', 'Lead', 'Bridge', 'RabbitMQ', 'Researcher']
  const x = [76, 214, 352, 490, 636]
  const steps = [
    [0, 1, 'Compare two cabins', 'mint'],
    [1, 2, 'Start delegation', 'blue'],
    [2, 3, 'Queue the task', 'blue'],
    [3, 4, 'Deliver task', 'blue'],
    [4, 3, 'Return options', 'purple'],
    [3, 2, 'Deliver result', 'purple'],
    [2, 1, 'Notify via queue', 'purple'],
    [1, 0, 'Summarize', 'mint'],
  ]
  return figure(t, 746, 'Delegating a research task', 'The lead asks another agent for help. Read from top to bottom.', [
    ...lanes.map((name, i) => [
      line(t, `M${x[i]} 143V664`, 'borderStrong', false, true),
      label(x[i], 125, name, t.text, 17, 700),
    ].join('\n')),
    ...steps.map(([from, to, title, tone], i) => {
      const y = 194 + i * 64
      const mid = (x[from] + x[to]) / 2
      return [
        line(t, `M${x[from]} ${y}H${x[to]}`, tone),
        `<rect x="${mid - 86}" y="${y - 33}" width="172" height="26" rx="6" fill="${t.bg}"/>`,
        label(mid, y - 14, title, t[tone], 16, 600),
      ].join('\n')
    }),
    card(t, 30, 340, 358, 'Temporal bridge', ['Runs the workflow and waits', 'for the researcher’s result'], 'blue'),
    label(360, 702, 'The bridge sends the result to the lead through RabbitMQ.', t.text2),
    label(360, 725, 'A direct chat with one agent can skip delegation entirely.', t.text2),
  ])
}

function renderConsensusReview(t) {
  return figure(t, 730, 'How independent review works', 'Reviewers check the same work in parallel. Any request for help takes priority.', [
    card(t, 160, 102, 400, 'Work to review', ['A plan, a pull request or a memory entry']),
    line(t, 'M360 178V198M158 198H562', 'line', false),
    ...[158, 360, 562].map(x => line(t, `M${x} 198V222`)),
    card(t, 70, 222, 176, 'Reviewer A'),
    card(t, 272, 222, 176, 'Reviewer B'),
    card(t, 474, 222, 176, 'Reviewer C'),
    line(t, 'M158 276V302H562V276M360 276V325'),
    card(t, 148, 325, 424, 'Check the verdicts'),
    line(t, 'M218 379V409H136V579', 'mint'),
    line(t, 'M502 379V409H584V579', 'coral'),
    line(t, 'M360 379V439', 'blue'),
    label(125, 442, 'All approve', t.mint, 16, 600, 'end'),
    label(594, 442, 'Human help', t.coral, 16, 600, 'start'),
    label(594, 464, 'requested', t.coral, 16, 600, 'start'),
    label(374, 411, 'Otherwise', t.blue, 16, 600, 'start'),
    card(t, 236, 439, 248, 'Synthesizer', ['Combines the findings'], 'blue'),
    line(t, 'M236 477H190V579', 'mint'),
    line(t, 'M484 477H530V579', 'coral'),
    line(t, 'M360 515V579', 'amber'),
    label(373, 553, 'Revise', t.amber, 16, 600, 'start'),
    card(t, 36, 579, 192, 'Approved', ['Continue to the', 'next workflow step'], 'mint'),
    card(t, 246, 579, 228, 'Changes requested', ['Author revises and', 'resubmits for review'], 'amber'),
    card(t, 492, 579, 192, 'Human review', ['Pause for a', 'person to decide'], 'coral'),
    line(t, 'M360 677V704H16V140H160', 'amber', true, true),
  ])
}

function renderNetworkIsolation(t) {
  return figure(t, 670, 'Network and identity boundaries', 'All agents use the secret proxy for project-based GitHub access.', [
    card(t, 26, 98, 668, 'Dashboard', ['Routes chat to Comms and management requests to the orchestrator']),
    line(t, 'M360 174V206'),
    card(t, 26, 206, 668, 'Shared network · fleet-net', ['Agents, RabbitMQ, file sharing and services', 'The orchestrator provisions agents and signs their identities'], 'mint'),
    ...[132, 360, 588].flatMap((x, i) => {
      const tone = ['purple', 'blue', 'amber'][i]
      return [
        line(t, `M${x} 304V352`, tone),
        line(t, `M${x} 450V490`, tone),
      ]
    }),
    card(t, 28, 352, 208, 'Memory service', ['Checks identity', 'and access scope'], 'purple'),
    card(t, 256, 352, 208, 'Temporal bridge', ['Checks identity', 'and workflow grants'], 'blue'),
    card(t, 484, 352, 208, 'All agents', ['Also join the', 'proxy network'], 'amber'),
    card(t, 28, 490, 208, 'Qdrant', ['fleet-memory-net', 'No agents'], 'purple'),
    card(t, 256, 490, 208, 'Temporal', ['fleet-temporal-net', 'No agents'], 'blue'),
    card(t, 484, 490, 208, 'Secret proxy', ['fleet-secrets-net', 'Checks access'], 'amber'),
    label(360, 623, 'The orchestrator also connects to the Temporal network.', t.text2),
    label(360, 646, 'A Docker socket mount grants control of the host Docker daemon.', t.text2),
  ])
}

function renderGitHubAccess(t) {
  return figure(t, 538, 'How an agent gets GitHub access', 'One shared project is enough. Here the same repository belongs to two.', [
    card(t, 216, 98, 288, 'Agent', ['Assigned to both projects'], 'mint'),
    line(t, 'M360 174V196H183V218', 'purple'),
    line(t, 'M360 174V196H537V218', 'blue'),
    card(t, 28, 218, 310, 'Shop project', ['Links the store repository'], 'purple'),
    card(t, 382, 218, 310, 'Support project', ['Links the same repository'], 'blue'),
    line(t, 'M183 294V316H282V338', 'purple'),
    line(t, 'M537 294V316H438V338', 'blue'),
    card(t, 136, 338, 448, 'example/store', ['Uses the GitHub App selected on import'], 'amber'),
    label(360, 458, 'Remove either assignment and the other still grants access.', t.text2),
    label(360, 490, 'Remove both and the next request is denied.', t.text, 18, 700),
  ])
}

const GENERATORS = [
  { base: 'phleet-github-access', render: renderGitHubAccess },
  { base: 'phleet-roles', render: renderRoles },
  { base: 'phleet-roles-mobile', render: t => renderRoles(t, true) },
  { base: 'phleet-architecture', render: renderArchitecture },
  { base: 'phleet-task-flow', render: renderTaskFlow },
  { base: 'phleet-consensus-review', render: renderConsensusReview },
  { base: 'phleet-network-isolation', render: renderNetworkIsolation },
]

function main() {
  const checkOnly = process.argv.includes('--check')
  const drifted = []

  for (const { base, render } of GENERATORS) {
    for (const mode of ['dark', 'light']) {
      const file = path.join(ASSETS_DIR, `${base}-${mode}.svg`)
      const content = render(THEMES[mode])
      if (checkOnly) {
        const existing = fs.existsSync(file) ? fs.readFileSync(file, 'utf8') : null
        if (existing !== content) {
          drifted.push(path.relative(REPO_ROOT, file))
        }
      } else {
        fs.writeFileSync(file, content, 'utf8')
      }
    }
  }

  if (checkOnly) {
    if (drifted.length > 0) {
      console.error('Generated diagrams are out of date. Run `node scripts/generate-diagrams.mjs`:')
      for (const f of drifted) console.error(`  - ${f}`)
      process.exit(1)
    }
    console.log('All diagram SVGs match scripts/generate-diagrams.mjs.')
  } else {
    console.log('Generated diagram SVGs in .github/assets/')
  }
}

main()
