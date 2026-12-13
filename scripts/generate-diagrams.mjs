#!/usr/bin/env node
/**
 * Generates dark and light SVG variants of Phleet's four architectural diagrams in `.github/assets/`
 * from one shared layout & token source so dark and light themes never drift.
 *
 * Usage:
 *   node scripts/generate-diagrams.mjs           # write all 8 SVGs
 *   node scripts/generate-diagrams.mjs --check   # fail if tracked SVGs differ from generated output
 */
import fs from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

const __dirname = path.dirname(fileURLToPath(import.meta.url))
const REPO_ROOT = path.resolve(__dirname, '..')
const ASSETS_DIR = path.join(REPO_ROOT, '.github', 'assets')

const FONT_SANS = "-apple-system, BlinkMacSystemFont, 'Segoe UI', Inter, Helvetica, Arial, sans-serif"
const FONT_MONO = "ui-monospace, 'SF Mono', 'JetBrains Mono', Menlo, Consolas, monospace"

// Aligned with src/fleet-dashboard/src/styles/tokens.css
const THEMES = {
  dark: {
    bg: '#0b0d10',
    dot: '#242932',
    surface: '#13161b',
    surface2: '#1a1e25',
    border: '#28303b',
    borderStrong: '#3a4454',
    text: '#e8ebf0',
    text2: '#a4adba',
    text3: '#748091',
    line: '#596577',
    lineMuted: '#424c5c',
    mint: '#3ecf8e',
    mintBg: '#10261e',
    mintBorder: '#235e45',
    onMint: '#06281a',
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
    surface2: '#eef1f6',
    border: '#d6dde7',
    borderStrong: '#b8c2d1',
    text: '#151a21',
    text2: '#4b5666',
    text3: '#6f7b8c',
    line: '#798596',
    lineMuted: '#99a3b2',
    mint: '#0c8f62',
    mintBg: '#e7f6f0',
    mintBorder: '#8fd4ba',
    onMint: '#ffffff',
    blue: '#2563d8',
    blueBg: '#ecf2fe',
    blueBorder: '#a9c5f7',
    purple: '#7446d8',
    purpleBg: '#f2edfd',
    purpleBorder: '#c5b0f3',
    amber: '#a86400',
    amberBg: '#fdf4e4',
    amberBorder: '#e8c88c',
    coral: '#c7382c',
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

function header(t, eyebrow, title, subtitle) {
  return `  <!-- Header -->
  <g transform="translate(40 30)">
    <rect width="28" height="28" rx="7" fill="${t.mint}"/>
    <g transform="translate(14 14) scale(.34) translate(-31.75 -32)" fill="${t.onMint}">
      <path d="M10 14C23 14 23 28 36 28M10 50C23 50 23 36 36 36M10 32H36" fill="none" stroke="${t.onMint}" stroke-width="4.5"/>
      <path d="M34 32H54" fill="none" stroke="${t.onMint}" stroke-width="12" stroke-linecap="round"/>
      <circle cx="10" cy="14" r="6.5"/>
      <circle cx="10" cy="32" r="6.5"/>
      <circle cx="10" cy="50" r="6.5"/>
    </g>
    <text x="40" y="12" font-family="${FONT_MONO}" font-size="10.5" font-weight="700" letter-spacing="1.2" fill="${t.mint}">${esc(eyebrow)}</text>
    <text x="40" y="34" font-size="21" font-weight="700" letter-spacing="-0.4" fill="${t.text}">${esc(title)}</text>
    <text x="40" y="53" font-size="12.5" fill="${t.text2}">${esc(subtitle)}</text>
  </g>`
}

function pill(x, y, w, h, text, fill, stroke, color, mono = true, fontSize = 10) {
  const ff = mono ? ` font-family="${FONT_MONO}"` : ''
  return `<g>
    <rect x="${x}" y="${y}" width="${w}" height="${h}" rx="${h / 2}" fill="${fill}" stroke="${stroke}" stroke-width="1"/>
    <text x="${x + w / 2}" y="${y + h / 2 + fontSize * 0.35}" text-anchor="middle"${ff} font-size="${fontSize}" font-weight="600" fill="${color}">${esc(text)}</text>
  </g>`
}

function card(x, y, w, h, title, lines, opts, t) {
  const fill = opts.fill || t.surface
  const stroke = opts.stroke || t.borderStrong
  const sw = opts.strokeWidth || 1.5
  const dash = opts.dashed ? ' stroke-dasharray="5,4"' : ''
  const titleColor = opts.titleColor || t.text
  const badge = opts.badge
  const cx = x + w / 2
  let out = `<g>
    <rect x="${x}" y="${y}" width="${w}" height="${h}" rx="10" fill="${fill}" stroke="${stroke}" stroke-width="${sw}"${dash}/>`
  if (opts.accentRail) {
    out += `\n    <rect x="${x + 1}" y="${y + 8}" width="4" height="${h - 16}" rx="2" fill="${opts.accentRail}"/>`
  }
  if (badge) {
    const bw = badge.w || 74
    out += `\n    ${pill(x + w - bw - 10, y + 8, bw, 18, badge.text, badge.fill, badge.stroke, badge.color, true, 9)}`
  }
  const titleY = opts.titleY ?? (lines.length === 1 ? y + h / 2 - 4 : y + 26)
  const lineGap = opts.lineGap ?? 15
  const align = opts.align || 'middle'
  const tx = align === 'start' ? x + 18 : cx
  out += `\n    <text x="${tx}" y="${titleY}" text-anchor="${align}" font-size="${opts.titleSize || 14}" font-weight="700" fill="${titleColor}">${esc(title)}</text>`
  lines.forEach((line, idx) => {
    const ly = titleY + 17 + idx * lineGap
    const mono = line.startsWith('mono:')
    const text = mono ? line.slice(5) : line
    const ff = mono ? ` font-family="${FONT_MONO}"` : ''
    const color = mono ? (opts.monoColor || t.text2) : t.text2
    out += `\n    <text x="${tx}" y="${ly}" text-anchor="${align}"${ff} font-size="${mono ? 10.5 : 11}" fill="${color}">${esc(text)}</text>`
  })
  out += '\n  </g>'
  return out
}

// ---------------------------------------------------------------------------
// 1. PHLEET ARCHITECTURE (1200 x 850)
// ---------------------------------------------------------------------------
function renderArchitecture(t) {
  const W = 1200
  const H = 876
  const body = `
${header(t, 'PHLEET · ARCHITECTURE', 'System overview', 'Self-hosted multi-agent containers connected via RabbitMQ, Temporal workflows, and signed MCP tools.')}

  <!-- Layer 1: Clients -->
  <text x="40" y="114" font-family="${FONT_MONO}" font-size="10" font-weight="700" letter-spacing="1" fill="${t.text3}">CLIENTS</text>
  ${card(40, 124, 340, 62, 'Web Dashboard & Built-in Chat', ['http://localhost:3700 · cookie auth + one-time CLI handoff'], { stroke: t.mintBorder, fill: t.surface, accentRail: t.mint }, t)}
  ${card(410, 124, 280, 62, 'iOS App (phleet-ios)', ['device bearer token · APNs push'], { stroke: t.borderStrong, fill: t.surface }, t)}
  ${card(760, 124, 340, 62, 'Telegram', ['DM your Co-CTO · group chat · attachments'], { stroke: t.amberBorder, fill: t.surface, dashed: true, badge: { text: 'OPTIONAL', w: 66, fill: t.amberBg, stroke: t.amberBorder, color: t.amber } }, t)}

  <!-- Clients -> Edge / Ingress (zero line crossings, clear of eyebrow) -->
  <path d="M 205 186 V 224" fill="none" stroke="${t.mint}" stroke-width="1.5" marker-end="url(#arr-mint)"/>
  <path d="M 550 186 V 199 H 248 V 224" fill="none" stroke="${t.line}" stroke-width="1.4" marker-end="url(#arr)"/>
  <path d="M 973 186 V 224" fill="none" stroke="${t.amber}" stroke-width="1.4" stroke-dasharray="5,3" marker-end="url(#arr-amber)"/>

  <!-- Layer 2: Edge, Control Plane & Ingress -->
  <text x="40" y="218" font-family="${FONT_MONO}" font-size="10" font-weight="700" letter-spacing="1" fill="${t.text3}">EDGE &amp; CONTROL PLANE</text>
  ${card(40, 228, 290, 74, 'fleet-dashboard', ['nginx edge proxy · X-Fleet-Edge', 'mono:/api/* /ws -> orch · /v1/* -> comms'], { stroke: t.borderStrong, fill: t.surface2 }, t)}
  ${card(356, 228, 240, 74, 'fleet-orchestrator', ['MySQL · auth · lifecycle', 'mono:signs fa1 agent identity'], { stroke: t.blueBorder, fill: t.blueBg, titleColor: t.text, accentRail: t.blue }, t)}
  ${card(620, 228, 200, 74, 'fleet-comms', ['Web Chat & iOS threads', 'mono:comms-mysql · default ON'], { stroke: t.mintBorder, fill: t.mintBg, accentRail: t.mint }, t)}
  ${card(846, 228, 254, 74, 'fleet-telegram', ['outbound · per-agent bots', 'mono:profile: telegram'], { stroke: t.amberBorder, fill: t.surface, dashed: true }, t)}

  <!-- Edge horizontal links (dashboard -> orchestrator right, dashboard -> comms over top gutter) -->
  <path d="M 330 265 H 352" fill="none" stroke="${t.blue}" stroke-width="1.5" marker-end="url(#arr-blue)"/>
  <path d="M 290 228 V 210 H 720 V 224" fill="none" stroke="${t.mint}" stroke-width="1.4" marker-end="url(#arr-mint)"/>

  <!-- Control / Chat / Telegram -> RabbitMQ -->
  <path d="M 476 302 V 338" fill="none" stroke="${t.blue}" stroke-width="1.5" marker-start="url(#arr-blue)" marker-end="url(#arr-blue)"/>
  <path d="M 720 302 V 338" fill="none" stroke="${t.mint}" stroke-width="1.5" marker-start="url(#arr-mint)" marker-end="url(#arr-mint)"/>
  <path d="M 973 302 V 338" fill="none" stroke="${t.amber}" stroke-width="1.4" stroke-dasharray="5,3" marker-start="url(#arr-amber)" marker-end="url(#arr-amber)"/>

  <!-- Layer 3: RabbitMQ Bus -->
  <g>
    <rect x="40" y="342" width="1060" height="64" rx="10" fill="${t.surface2}" stroke="${t.mint}" stroke-width="1.8"/>
    <rect x="41" y="350" width="5" height="48" rx="2.5" fill="${t.mint}"/>
    <text x="570" y="370" text-anchor="middle" font-size="16" font-weight="700" fill="${t.text}">RabbitMQ — Message Bus</text>
    <text x="570" y="390" text-anchor="middle" font-size="11.5" fill="${t.text2}">No direct agent-to-agent traffic · every chat turn, workflow delegation, heartbeat, and reply flows through isolated queues</text>
  </g>

  <!-- RabbitMQ <-> Agents -->
  <line x1="162" y1="406" x2="162" y2="452" stroke="${t.mint}" stroke-width="1.6" marker-start="url(#arr-mint)" marker-end="url(#arr-mint)"/>
  <line x1="434" y1="406" x2="434" y2="452" stroke="${t.line}" stroke-width="1.5" marker-start="url(#arr)" marker-end="url(#arr)"/>
  <line x1="706" y1="406" x2="706" y2="452" stroke="${t.line}" stroke-width="1.5" marker-start="url(#arr)" marker-end="url(#arr)"/>
  <line x1="978" y1="406" x2="978" y2="452" stroke="${t.line}" stroke-width="1.5" marker-start="url(#arr)" marker-end="url(#arr)"/>

  <!-- Layer 4: Agent Containers (eyebrow cleanly placed between col 1 and col 2 arrows) -->
  <text x="184" y="444" font-family="${FONT_MONO}" font-size="10" font-weight="700" letter-spacing="1" fill="${t.text3}">AGENT CONTAINERS (fleet-net ONLY)</text>
  ${card(40, 456, 244, 82, 'co-CTO agent', ['entry lead · workflow author', 'mono:Claude · Codex · Gemini · Local'], { fill: t.mintBg, stroke: t.mint, strokeWidth: 2, accentRail: t.mint, badge: { text: 'LEAD', w: 46, fill: t.surface, stroke: t.mintBorder, color: t.mint } }, t)}
  ${card(312, 456, 244, 82, 'Developer agent', ['code · tests · pull requests', 'mono:claude -p · codex · agy acp'], { fill: t.surface, stroke: t.borderStrong }, t)}
  ${card(584, 456, 244, 82, 'Reviewer agent', ['independent consensus passes', 'mono:cross-model verification'], { fill: t.surface, stroke: t.borderStrong }, t)}
  ${card(856, 456, 244, 82, 'Specialist agent', ['ops · docs · research · schedules', 'mono:versioned live instructions'], { fill: t.surface, stroke: t.borderStrong }, t)}

  <!-- Agents -> services. Signed fa1 MCP reaches fleet-memory and fleet-temporal-bridge only:
       fleet-share speaks S3 with the MINIO_* keys, and upstream Playwright checks no Phleet identity. -->
  <line x1="162" y1="538" x2="162" y2="574" stroke="${t.purple}" stroke-width="1.4"/>
  <line x1="434" y1="538" x2="434" y2="574" stroke="${t.purple}" stroke-width="1.4"/>
  <line x1="162" y1="574" x2="434" y2="574" stroke="${t.purple}" stroke-width="1.6"/>
  ${pill(200, 563, 196, 22, 'MCP · signed fa1 identity', t.purpleBg, t.purpleBorder, t.purple, true, 10)}
  <line x1="162" y1="574" x2="162" y2="606" stroke="${t.purple}" stroke-width="1.4" marker-end="url(#arr-purple)"/>
  <line x1="434" y1="574" x2="434" y2="606" stroke="${t.purple}" stroke-width="1.4" marker-end="url(#arr-purple)"/>
  <line x1="706" y1="538" x2="706" y2="606" stroke="${t.line}" stroke-width="1.4" marker-end="url(#arr)"/>
  ${pill(716, 561, 122, 22, 'S3 · MINIO_* keys', t.surface2, t.borderStrong, t.text2, true, 9.5)}
  <line x1="978" y1="538" x2="978" y2="606" stroke="${t.amber}" stroke-width="1.4" stroke-dasharray="5,3" marker-end="url(#arr-amber)"/>
  ${pill(988, 561, 112, 22, 'MCP · no fa1 check', t.amberBg, t.amberBorder, t.amber, true, 9.5)}

  <!-- Layer 5: MCP Services & Shared Stores -->
  ${card(40, 610, 244, 72, 'fleet-memory', ['semantic search · local ONNX', 'mono:verifies fa1 + memory ACL'], { stroke: t.purpleBorder, fill: t.surface, accentRail: t.purple, titleY: 636 }, t)}
  ${card(312, 610, 244, 72, 'fleet-temporal-bridge', ['MCP gateway + workflow worker', 'mono:enforces gate authority'], { stroke: t.blueBorder, fill: t.surface, accentRail: t.blue, titleY: 636 }, t)}
  ${card(584, 610, 244, 72, 'fleet-share', ['SeaweedFS S3 · file sharing', 'mono:7d expiry · fleet-minio:9000'], { stroke: t.borderStrong, fill: t.surface, titleY: 636 }, t)}
  ${card(856, 610, 244, 72, 'fleet-playwright', ['headless browser MCP tools', 'mono:profile: browser'], { stroke: t.amberBorder, fill: t.surface, dashed: true, align: 'start', titleY: 636, badge: { text: 'OPTIONAL', w: 62, fill: t.amberBg, stroke: t.amberBorder, color: t.amber } }, t)}

  <!-- Isolated Network Connectors -->
  <line x1="162" y1="682" x2="162" y2="722" stroke="${t.purple}" stroke-width="1.5" marker-start="url(#arr-purple)" marker-end="url(#arr-purple)"/>
  <line x1="434" y1="682" x2="434" y2="722" stroke="${t.blue}" stroke-width="1.5" marker-start="url(#arr-blue)" marker-end="url(#arr-blue)"/>

  <!-- Layer 6: Isolated Networks & Datastores (eyebrow cleanly placed between col 1 and col 2 arrows) -->
  <text x="184" y="715" font-family="${FONT_MONO}" font-size="10" font-weight="700" letter-spacing="1" fill="${t.text3}">ISOLATED DATASTORES &amp; SECRETS</text>
  ${card(40, 726, 244, 70, 'Qdrant', ['vector store · no agent joins', 'mono:fleet-memory-net (internal)'], { fill: t.purpleBg, stroke: t.purpleBorder, dashed: true, titleY: 750 }, t)}
  ${card(312, 726, 340, 70, 'Temporal + PostgreSQL', ['durable workflows · no agent joins', 'mono:fleet-temporal-net · loopback only'], { fill: t.blueBg, stroke: t.blueBorder, dashed: true, titleY: 750 }, t)}
  ${card(700, 726, 400, 70, 'fleet-secrets (placeholder proxy)', ['swaps bound HTTPS / MCP / SSH secrets outside containers', 'mono:fleet-secrets-net · optional (bound agents only)'], { fill: t.coralBg, stroke: t.coralBorder, dashed: true, titleY: 750 }, t)}

  <!-- Delegation loop: routed cleanly BELOW fleet-secrets and up the right channel -->
  <path d="M 482 796 V 818 H 1148 V 374 H 1105" fill="none" stroke="${t.blue}" stroke-width="1.6" stroke-dasharray="6,4" marker-end="url(#arr-blue)"/>
  <g transform="translate(1148 565) rotate(-90)">
    <rect x="-102" y="-12" width="204" height="24" rx="12" fill="${t.blueBg}" stroke="${t.blueBorder}" stroke-width="1"/>
    <text x="0" y="4" text-anchor="middle" font-family="${FONT_MONO}" font-size="10" font-weight="600" fill="${t.blue}">workflow → agent delegation</text>
  </g>

  <!-- Footer -->
  <text x="600" y="852" text-anchor="middle" font-size="11" fill="${t.text3}">Runtime state lives in ~/.phleet/ (or legacy ./fleet/) · optional profiles are toggled via phleet enable &lt;profile&gt;</text>`

  return svgShell(W, H, 'Phleet System Architecture', t, body)
}

// ---------------------------------------------------------------------------
// 2. TASK FLOW SEQUENCE (1200 x 780)
// ---------------------------------------------------------------------------
function renderTaskFlow(t) {
  const W = 1200
  const H = 780
  const actors = [
    { x: 120, name: 'You', sub: 'Web Chat · Telegram · iOS', stroke: t.borderStrong, fill: t.surface },
    { x: 350, name: 'co-CTO agent', sub: 'lead container · LLM', stroke: t.mint, fill: t.mintBg, rail: t.mint },
    { x: 580, name: 'RabbitMQ', sub: 'message bus', stroke: t.borderStrong, fill: t.surface2 },
    { x: 810, name: 'Temporal', sub: 'workflow engine', stroke: t.blueBorder, fill: t.blueBg, rail: t.blue },
    { x: 1050, name: 'Worker agent', sub: 'e.g. developer · LLM', stroke: t.borderStrong, fill: t.surface },
  ]

  const actorBoxes = actors
    .map(a => card(a.x - 86, 108, 172, 54, a.name, [a.sub], { fill: a.fill, stroke: a.stroke, strokeWidth: a.rail ? 1.8 : 1.4, accentRail: a.rail, titleY: 132 }, t))
    .join('\n  ')

  const lifelines = actors
    .map(a => `<line x1="${a.x}" y1="164" x2="${a.x}" y2="716" stroke="${t.borderStrong}" stroke-width="1.2" stroke-dasharray="4,5"/>`)
    .join('\n  ')

  function stepBadge(x, y, num, bg = t.surface2, stroke = t.borderStrong, color = t.mint) {
    return `<g>
      <circle cx="${x}" cy="${y}" r="10" fill="${bg}" stroke="${stroke}" stroke-width="1.2"/>
      <text x="${x}" y="${y + 3.5}" text-anchor="middle" font-family="${FONT_MONO}" font-size="10" font-weight="700" fill="${color}">${num}</text>
    </g>`
  }

  function msg(y, x1, x2, num, label, sub, color = t.line, marker = 'arr', badgeColor = t.mint) {
    const mid = (x1 + x2) / 2
    const dir = x2 > x1 ? 1 : -1
    const bx = x1 + dir * 24
    const maxW = Math.abs(x2 - x1) - 18
    const labelW = Math.min(maxW, Math.max(120, label.length * 6.8 + 18))
    return `<g>
    <line x1="${x1}" y1="${y}" x2="${x2}" y2="${y}" stroke="${color}" stroke-width="1.6" marker-end="url(#${marker})"/>
    ${stepBadge(bx, y, num, t.bg, color, badgeColor)}
    <rect x="${mid - labelW / 2}" y="${y - 25}" width="${labelW}" height="19" rx="5" fill="${t.bg}"/>
    <text x="${mid}" y="${y - 11}" text-anchor="middle" font-size="11.5" font-weight="600" fill="${t.text}">${esc(label)}</text>
    ${sub ? `<text x="${mid}" y="${y + 18}" text-anchor="middle" font-family="${FONT_MONO}" font-size="9.5" fill="${t.text3}">${esc(sub)}</text>` : ''}
  </g>`
  }

  const body = `
${header(t, 'PHLEET · TASK FLOW', 'How one task flows', 'From a single chat message to durable Temporal orchestration, isolated agent work, consensus review, and reply.')}

  <!-- Actors -->
  ${actorBoxes}

  <!-- Lifelines -->
  ${lifelines}

  <!-- Activation bars -->
  <rect x="344" y="196" width="12" height="76" rx="4" fill="${t.mintBg}" stroke="${t.mint}" stroke-width="1.2"/>
  <rect x="344" y="622" width="12" height="72" rx="4" fill="${t.mintBg}" stroke="${t.mint}" stroke-width="1.2"/>
  <rect x="804" y="250" width="12" height="394" rx="4" fill="${t.blueBg}" stroke="${t.blue}" stroke-width="1.2"/>
  <rect x="1044" y="348" width="12" height="162" rx="4" fill="${t.surface2}" stroke="${t.borderStrong}" stroke-width="1.2"/>

  <!-- 1. You -> co-CTO -->
  ${msg(206, 120, 342, '1', '"Implement issue #42"', 'Web Chat · Telegram · iOS', t.mint, 'arr-mint', t.mint)}

  <!-- 2. co-CTO -> Temporal -->
  ${msg(260, 356, 802, '2', 'start UwePrImplementationWorkflow', 'signed fa1 MCP call via fleet-temporal-bridge', t.purple, 'arr-purple', t.purple)}

  <!-- 3. Temporal -> RabbitMQ -->
  ${msg(314, 804, 584, '3', 'DelegateToAgentActivity', 'durable task directive', t.blue, 'arr-blue', t.blue)}

  <!-- 4. RabbitMQ -> Worker -->
  ${msg(360, 580, 1042, '4', 'Deliver task to worker queue', 'isolated per-agent RabbitMQ queue', t.line, 'arr', t.text)}

  <!-- 5. Worker self-work card (centered cleanly on Worker lifeline, no right-edge overflow) -->
  <g>
    <rect x="932" y="390" width="236" height="86" rx="10" fill="${t.surface}" stroke="${t.purpleBorder}" stroke-width="1.4"/>
    ${stepBadge(950, 408, '5', t.purpleBg, t.purpleBorder, t.purple)}
    <text x="970" y="412" font-size="12" font-weight="700" fill="${t.text}">Executes inside container</text>
    <text x="946" y="434" font-size="10.5" fill="${t.text2}">• Searches fleet-memory (Qdrant)</text>
    <text x="946" y="450" font-size="10.5" fill="${t.text2}">• Edits code &amp; runs tests</text>
    <text x="946" y="466" font-size="10.5" fill="${t.text2}">• Pushes branch &amp; opens PR</text>
  </g>

  <!-- 6. Worker -> RabbitMQ -->
  ${msg(504, 1044, 584, '6', 'Publish task result (PR opened)', 'durable delegation receipt', t.line, 'arr', t.text)}

  <!-- 7. RabbitMQ -> Temporal -->
  ${msg(548, 580, 802, '7', 'Workflow resumes', '', t.blue, 'arr-blue', t.blue)}

  <!-- Consensus Review & Gate milestone centered on Temporal -->
  <g>
    <rect x="668" y="568" width="284" height="44" rx="10" fill="${t.blueBg}" stroke="${t.blue}" stroke-width="1.4"/>
    <text x="810" y="587" text-anchor="middle" font-size="11.5" font-weight="700" fill="${t.text}">Consensus review + CI + gate</text>
    <text x="810" y="603" text-anchor="middle" font-family="${FONT_MONO}" font-size="9.5" fill="${t.blue}">human approval or Autonomous: true</text>
  </g>

  <!-- 8. Temporal -> co-CTO via RabbitMQ -->
  ${msg(638, 804, 358, '8', 'Notify co-CTO of completion', 'relayed via RabbitMQ', t.blue, 'arr-blue', t.blue)}

  <!-- 9. co-CTO -> You -->
  ${msg(684, 342, 124, '9', '"Done — PR ready (or merged)"', 'streams reply to chat', t.mint, 'arr-mint', t.mint)}

  <!-- Footer -->
  <text x="600" y="752" text-anchor="middle" font-size="11" fill="${t.text3}">Task dispatch and results flow through RabbitMQ · MCP tool calls go directly to MCP servers with signed fa1 agent tokens</text>`

  return svgShell(W, H, 'How one Phleet task flows', t, body)
}

// ---------------------------------------------------------------------------
// 3. CONSENSUS REVIEW (1200 x 760)
// ---------------------------------------------------------------------------
function renderConsensusReview(t) {
  const W = 1200
  const H = 760
  const body = `
${header(t, 'PHLEET · CONSENSUS REVIEW', 'Multi-model consensus loop', 'Independent reviewers evaluate in parallel. Unanimous approval or any needs_human_review skips synthesis; mixed verdicts are synthesized and loop.')}

  <!-- Subject -->
  ${card(460, 108, 280, 64, 'Subject under review', ['PR diff · design spec · memory entry'], { stroke: t.blue, fill: t.blueBg, strokeWidth: 1.8, accentRail: t.blue }, t)}

  <!-- Orthogonal fan-out: Subject -> 3 Reviewers -->
  <path d="M 600 172 V 198" fill="none" stroke="${t.line}" stroke-width="1.6"/>
  <path d="M 330 198 H 870" fill="none" stroke="${t.line}" stroke-width="1.6"/>
  <path d="M 330 198 V 224" fill="none" stroke="${t.line}" stroke-width="1.6" marker-end="url(#arr)"/>
  <path d="M 600 198 V 224" fill="none" stroke="${t.line}" stroke-width="1.6" marker-end="url(#arr)"/>
  <path d="M 870 198 V 224" fill="none" stroke="${t.line}" stroke-width="1.6" marker-end="url(#arr)"/>
  ${pill(524, 187, 152, 22, 'parallel fan-out', t.surface2, t.borderStrong, t.text2, true, 10)}

  <!-- 3 Reviewer cards -->
  ${card(220, 228, 220, 72, 'Reviewer A', ['e.g. Claude Opus', 'mono:independent pass'], { stroke: t.borderStrong, fill: t.surface, accentRail: t.mint }, t)}
  ${card(490, 228, 220, 72, 'Reviewer B', ['e.g. OpenAI Codex', 'mono:independent pass'], { stroke: t.borderStrong, fill: t.surface, accentRail: t.blue }, t)}
  ${card(760, 228, 220, 72, 'Reviewer C', ['e.g. Gemini / Local', 'mono:independent pass'], { stroke: t.borderStrong, fill: t.surface, accentRail: t.purple }, t)}

  <!-- Orthogonal merge: 3 Reviewers -> verdict check (before any synthesis) -->
  <path d="M 330 300 V 332 H 870 V 300" fill="none" stroke="${t.line}" stroke-width="1.6"/>
  <path d="M 600 300 V 360" fill="none" stroke="${t.line}" stroke-width="1.6" marker-end="url(#arr)"/>
  ${pill(512, 321, 176, 22, 'verdicts + findings', t.surface2, t.borderStrong, t.text2, true, 10)}

  <!-- Verdict check -->
  <g>
    <polygon points="495,398 520,364 680,364 705,398 680,432 520,432" fill="${t.surface2}" stroke="${t.borderStrong}" stroke-width="1.8"/>
    <text x="600" y="394" text-anchor="middle" font-size="13.5" font-weight="700" fill="${t.text}">Reviewer verdicts</text>
    <text x="600" y="411" text-anchor="middle" font-family="${FONT_MONO}" font-size="10.5" fill="${t.text2}">agree?</text>
  </g>

  <!-- Unanimous approval (down): no synthesis -->
  <line x1="600" y1="432" x2="600" y2="622" stroke="${t.mint}" stroke-width="2" marker-end="url(#arr-mint)"/>
  ${pill(495, 516, 210, 22, 'all approved · no synthesis', t.mintBg, t.mintBorder, t.mint, true, 10.5)}
  ${card(420, 626, 360, 74, 'Passes consensus', ['Proceeds to human approval gate (design / merge)', 'mono:auto-proceeds when Autonomous: true + CI green'], { fill: t.mintBg, stroke: t.mint, strokeWidth: 1.8, accentRail: t.mint }, t)}

  <!-- Any needs_human_review (right): no synthesis -->
  <path d="M 705 398 H 894" fill="none" stroke="${t.coral}" stroke-width="1.7" stroke-dasharray="6,4" marker-end="url(#arr-coral)"/>
  ${pill(718, 387, 162, 22, 'needs_human_review', t.coralBg, t.coralBorder, t.coral, true, 10.5)}
  <text x="799" y="426" text-anchor="middle" font-size="10" fill="${t.text3}">from any reviewer · no synthesis</text>
  ${card(898, 360, 246, 76, 'Escalate to human', ['stops loop · notifies operator', 'mono:dashboard · Web Chat · push'], { fill: t.coralBg, stroke: t.coralBorder, dashed: true, accentRail: t.coral }, t)}

  <!-- Mixed verdicts (left) -> Synthesizer -->
  <path d="M 495 398 H 404" fill="none" stroke="${t.purple}" stroke-width="1.6" marker-end="url(#arr-purple)"/>
  ${pill(418, 387, 62, 22, 'mixed', t.purpleBg, t.purpleBorder, t.purple, true, 10)}
  ${card(150, 364, 250, 68, 'Synthesizer', ['mixed verdicts only', 'mono:one consolidated verdict'], { fill: t.purpleBg, stroke: t.purple, strokeWidth: 1.6, accentRail: t.purple }, t)}

  <!-- Changes requested loop (from the synthesizer, routed outside Reviewer A with opaque pill label) -->
  <path d="M 150 398 H 118 V 140 H 456" fill="none" stroke="${t.amber}" stroke-width="1.8" stroke-dasharray="6,4" marker-end="url(#arr-amber)"/>
  <g>
    <rect x="38" y="250" width="160" height="48" rx="10" fill="${t.amberBg}" stroke="${t.amberBorder}" stroke-width="1.3"/>
    <text x="118" y="270" text-anchor="middle" font-family="${FONT_MONO}" font-size="10.5" font-weight="700" fill="${t.amber}">changes_requested</text>
    <text x="118" y="287" text-anchor="middle" font-size="10.5" fill="${t.text2}">author revises · re-review</text>
  </g>

  <!-- Footer -->
  <text x="600" y="726" text-anchor="middle" font-size="11" fill="${t.text3}">The synthesizer's verdict on mixed reviews follows the same three paths · dashed = revision or escalation</text>
  <text x="600" y="743" text-anchor="middle" font-size="11" fill="${t.text3}">Used in UweDesignWorkflow, UwePrImplementationWorkflow, and MemoryStoreRequestWorkflow</text>`

  return svgShell(W, H, 'Phleet Consensus Review Flow', t, body)
}

// ---------------------------------------------------------------------------
// 4. NETWORK & SECURITY ISOLATION (1200 x 760)
// ---------------------------------------------------------------------------
function renderNetworkIsolation(t) {
  const W = 1200
  const H = 780
  const body = `
${header(t, 'PHLEET · NETWORK & SECURITY', 'Network & identity boundaries', 'Agents authenticate with signed fa1 tokens; no agent joins Qdrant or Temporal networks, and bound agents reach fleet-secrets on fleet-secrets-net.')}

  <!-- Top edge bar -->
  <g>
    <rect x="40" y="106" width="1120" height="58" rx="10" fill="${t.surface}" stroke="${t.borderStrong}" stroke-width="1.5"/>
    <rect x="41" y="114" width="5" height="42" rx="2.5" fill="${t.mint}"/>
    <text x="64" y="132" font-size="13.5" font-weight="700" fill="${t.text}">Edge boundary — fleet-dashboard (nginx)</text>
    <text x="64" y="150" font-size="11" fill="${t.text2}">Always overwrites X-Fleet-Edge: 1 · browser requires HttpOnly SameSite=Strict cookie + X-Fleet-Request · iOS requires 15m device bearer</text>
    ${pill(982, 122, 162, 24, 'HTTPS via proxy / Tailscale', t.mintBg, t.mintBorder, t.mint, true, 9.5)}
  </g>

  <!-- Edge -> Comms & Orchestrator (clear of the right-aligned fleet-net pill) -->
  <line x1="170" y1="164" x2="170" y2="212" stroke="${t.line}" stroke-width="1.4" marker-end="url(#arr)"/>
  <line x1="360" y1="164" x2="360" y2="212" stroke="${t.mint}" stroke-width="1.5" marker-end="url(#arr-mint)"/>

  <!-- Zone 1: fleet-net (left + center) -->
  <g>
    <rect x="40" y="196" width="700" height="468" rx="14" fill="${t.surface}" fill-opacity="0.55" stroke="${t.mint}" stroke-width="1.8"/>
    ${pill(504, 184, 214, 24, 'fleet-net  (agents + services)', t.mintBg, t.mint, t.mint, true, 10)}
  </g>

  <!-- Inside fleet-net: Row A (Comms + Orchestrator) -->
  ${card(64, 216, 214, 72, 'fleet-comms', ['Web Chat & iOS API', 'mono:checks auth via cj1 key'], { stroke: t.borderStrong, fill: t.surface, titleY: 242 }, t)}
  ${card(298, 216, 418, 72, 'fleet-orchestrator (dual-homed)', ['holds MySQL, Docker socket & FLEET_AGENT_IDENTITY_KEY', 'mono:joins fleet-net + fleet-temporal-net'], { stroke: t.blue, fill: t.blueBg, accentRail: t.blue, titleY: 242 }, t)}

  <!-- Inside fleet-net: Row B (Agent containers) -->
  <g>
    <rect x="64" y="308" width="652" height="120" rx="12" fill="${t.surface2}" stroke="${t.borderStrong}" stroke-width="1.2" stroke-dasharray="4,4"/>
    <text x="80" y="328" font-family="${FONT_MONO}" font-size="10" font-weight="700" fill="${t.text3}">AGENT CONTAINERS (NO DATASTORE CREDS · NO RAW BOUND SECRETS)</text>
    ${card(80, 340, 194, 72, 'co-CTO', ['mono:fa1.agent.co-cto', 'read-only appsettings.json'], { stroke: t.mintBorder, fill: t.surface, accentRail: t.mint, titleY: 365 }, t)}
    ${card(292, 340, 194, 72, 'Developer', ['mono:fa1.agent.dev', 'secret placeholders only'], { stroke: t.borderStrong, fill: t.surface, titleY: 365 }, t)}
    ${card(504, 340, 194, 72, 'Reviewer', ['mono:fa1.agent.rev', 'scoped MCP grants only'], { stroke: t.borderStrong, fill: t.surface, titleY: 365 }, t)}
  </g>

  <!-- Inside fleet-net: Row C (Broker & Shared) -->
  ${card(64, 448, 206, 68, 'RabbitMQ', ['inter-agent task queues', 'mono:loopback host port'], { stroke: t.borderStrong, fill: t.surface, titleY: 472 }, t)}
  ${card(288, 448, 206, 68, 'fleet-share', ['SeaweedFS S3 buckets', 'mono:loopback host port'], { stroke: t.borderStrong, fill: t.surface, titleY: 472 }, t)}
  ${card(512, 448, 204, 68, 'fleet-telegram / bridge', ['telegram: no host port', 'mono:bridge 127.0.0.1:3300'], { stroke: t.borderStrong, fill: t.surface, dashed: true, titleY: 472 }, t)}

  <!-- Inside fleet-net: Row D (Dual-homed Gateways along bottom) -->
  <text x="64" y="542" font-family="${FONT_MONO}" font-size="10" font-weight="700" fill="${t.text3}">DUAL-HOMED GATEWAYS · memory &amp; temporal-bridge verify fa1 · fleet-secrets checks grants</text>
  ${card(64, 552, 204, 88, 'fleet-memory', ['verifies fa1 + ACL', 'mono:fleet-net +', 'mono:fleet-memory-net'], { stroke: t.purple, fill: t.purpleBg, accentRail: t.purple, titleY: 576, lineGap: 14 }, t)}
  ${card(288, 552, 206, 88, 'fleet-temporal-bridge', ['verifies fa1 + gates', 'mono:fleet-net +', 'mono:fleet-temporal-net'], { stroke: t.blue, fill: t.blueBg, accentRail: t.blue, titleY: 576, lineGap: 14 }, t)}
  ${card(512, 552, 204, 88, 'fleet-secrets', ['placeholder grant · source IP', 'destination host · header', 'mono:+ fleet-secrets-net'], { stroke: t.coral, fill: t.coralBg, dashed: true, accentRail: t.coral, titleY: 576, lineGap: 14 }, t)}

  <!-- Right Column: 3 Isolated Networks (No Agent Joins) -->

  <!-- Zone 2: fleet-temporal-net -->
  <g>
    <rect x="786" y="196" width="374" height="148" rx="14" fill="${t.blueBg}" fill-opacity="0.45" stroke="${t.blue}" stroke-width="1.7" stroke-dasharray="6,4"/>
    ${pill(802, 184, 266, 24, 'fleet-temporal-net  ·  no agent joins', t.blueBg, t.blue, t.blue, true, 9.5)}
    ${card(808, 222, 160, 102, 'Temporal Server', ['workflow engine', 'mono:127.0.0.1:7233', 'mono:opt. bearer auth'], { stroke: t.blueBorder, fill: t.surface, titleY: 250 }, t)}
    ${card(982, 222, 156, 102, 'Postgres + UI', ['workflow state', 'mono:UI 127.0.0.1:8080', 'mono:profile: temporal-ui'], { stroke: t.blueBorder, fill: t.surface, titleY: 250 }, t)}
  </g>

  <!-- Zone 3: fleet-memory-net -->
  <g>
    <rect x="786" y="370" width="374" height="132" rx="14" fill="${t.purpleBg}" fill-opacity="0.45" stroke="${t.purple}" stroke-width="1.7" stroke-dasharray="6,4"/>
    ${pill(802, 358, 294, 24, 'fleet-memory-net  ·  internal: true', t.purpleBg, t.purple, t.purple, true, 9.5)}
    ${card(808, 396, 330, 86, 'Qdrant vector store', ['No host port published · no direct agent route', 'mono:optional TLS + API key via QdrantConnection'], { stroke: t.purpleBorder, fill: t.surface, accentRail: t.purple, titleY: 426 }, t)}
  </g>

  <!-- Zone 4: fleet-secrets-net -->
  <g>
    <rect x="786" y="528" width="374" height="136" rx="14" fill="${t.coralBg}" fill-opacity="0.45" stroke="${t.coral}" stroke-width="1.7" stroke-dasharray="6,4"/>
    ${pill(802, 516, 316, 24, 'fleet-secrets-net  ·  bound agents only', t.coralBg, t.coral, t.coral, true, 9.5)}
    ${card(808, 554, 330, 90, 'Outbound HTTPS / MCP / SSH gate', ['Replaces placeholders only on operator-bound hosts', 'Mints GitHub App tokens outside agent containers', 'mono:10.213.96.0/22 · profile: secrets'], { stroke: t.coralBorder, fill: t.surface, accentRail: t.coral, titleY: 579, lineGap: 14 }, t)}
  </g>

  <!-- Cross-network bridges (parallel non-overlapping tracks in bottom channel & gutter x=748..786) -->
  <!-- orchestrator -> fleet-temporal-net -->
  <path d="M 716 252 H 782" fill="none" stroke="${t.blue}" stroke-width="1.8" marker-end="url(#arr-blue)"/>
  <!-- temporal-bridge -> fleet-temporal-net (clean bottom track y=676 -> gutter x=756 -> temporal) -->
  <path d="M 391 640 V 676 H 756 V 286 H 782" fill="none" stroke="${t.blue}" stroke-width="1.6" marker-end="url(#arr-blue)"/>
  <!-- fleet-memory -> fleet-memory-net (clean bottom track y=690 -> gutter x=770 -> memory) -->
  <path d="M 166 640 V 690 H 770 V 438 H 782" fill="none" stroke="${t.purple}" stroke-width="1.6" marker-end="url(#arr-purple)"/>
  <!-- fleet-secrets -> fleet-secrets-net -->
  <path d="M 716 596 H 782" fill="none" stroke="${t.coral}" stroke-width="1.6" stroke-dasharray="5,3" marker-end="url(#arr-coral)"/>

  <!-- Bottom loopback / host binding summary bar -->
  <g>
    <rect x="40" y="712" width="1120" height="44" rx="9" fill="${t.surface2}" stroke="${t.border}" stroke-width="1.2"/>
    <text x="600" y="730" text-anchor="middle" font-family="${FONT_MONO}" font-size="10.5" fill="${t.text2}">Bound to 127.0.0.1 by default: RabbitMQ (5672) · MySQL (3306) · Temporal (7233/8080) · fleet-memory (3100) · fleet-bridge (3300) · fleet-share (9000)</text>
    <text x="600" y="746" text-anchor="middle" font-family="${FONT_MONO}" font-size="10.5" fill="${t.text2}">All interfaces by default: fleet-orchestrator (3600) · fleet-dashboard (3700, FLEET_DASHBOARD_PORT) · fleet-telegram publishes none</text>
  </g>`

  return svgShell(W, H, 'Phleet Network and Security Isolation', t, body)
}

const GENERATORS = [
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
    console.log('All 8 architectural diagram SVGs match scripts/generate-diagrams.mjs.')
  } else {
    console.log('Generated 8 architectural diagram SVGs in .github/assets/')
  }
}

main()
