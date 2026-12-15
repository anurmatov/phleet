import { test } from 'node:test'
import assert from 'node:assert/strict'
import { execFileSync } from 'node:child_process'
import fs from 'node:fs'
import path from 'node:path'
import {
  REPO_ROOT,
  SITE_DIR,
  collectPublishedDocs,
  escapeVueHazardsInLine,
  rewriteLinkTarget,
  syncSite,
  transformMarkdown,
} from './sync-docs.mjs'

const PUBLISHED = new Set([
  'docs/setup.md',
  'docs/architecture.md',
  'docs/agent-identity.md',
  'docs/providers/README.md',
  'docs/providers/gemini.md',
  'docs/upgrading/README.md',
  'CHANGELOG.md',
])

test('rewriteLinkTarget maps assets, README anchors, CHANGELOG, and excluded evidence paths', () => {
  assert.equal(
    rewriteLinkTarget('../.github/assets/phleet-task-flow-dark.svg', 'docs/architecture.md', PUBLISHED),
    '/media/phleet-task-flow-dark.svg',
  )
  assert.equal(
    rewriteLinkTarget('../README.md#quickstart', 'docs/setup.md', PUBLISHED),
    '/#quickstart',
  )
  assert.equal(
    rewriteLinkTarget('../README.md#how-it-works', 'docs/architecture.md', PUBLISHED),
    '/#architecture',
  )
  assert.equal(
    rewriteLinkTarget('../CHANGELOG.md', 'docs/releases.md', PUBLISHED),
    '/docs/changelog',
  )
  assert.equal(
    rewriteLinkTarget('upgrading/README.md', 'docs/setup.md', PUBLISHED),
    '/docs/upgrading/',
  )
  assert.equal(
    rewriteLinkTarget('providers/README.md', 'docs/setup.md', PUBLISHED),
    '/docs/providers/',
  )
  assert.equal(
    rewriteLinkTarget('../evidence/journal-provider-probes.md', 'docs/providers/codex-local-models.md', PUBLISHED),
    'https://github.com/anurmatov/phleet/blob/main/docs/evidence/journal-provider-probes.md',
  )
  assert.equal(
    rewriteLinkTarget('agent-identity.md#networks', 'docs/architecture.md', PUBLISHED),
    '/docs/agent-identity#networks',
  )
  assert.equal(
    rewriteLinkTarget('setup.md#5-share-store', 'docs/architecture.md', PUBLISHED),
    '/docs/setup#_5-share-store',
  )
  assert.equal(
    rewriteLinkTarget('nonexistent-file.md', 'docs/architecture.md', PUBLISHED),
    'nonexistent-file.md',
  )
})

test('transformMarkdown rewrites links whose label is inline code', () => {
  const input = 'See [`journal-provider-probes.md`](evidence/journal-provider-probes.md) and `[ignored](evidence/journal-provider-probes.md)`.'
  const output = transformMarkdown(input, 'docs/comms-journal.md', PUBLISHED)
  assert.equal(
    output,
    'See [`journal-provider-probes.md`](https://github.com/anurmatov/phleet/blob/main/docs/evidence/journal-provider-probes.md) and `[ignored](evidence/journal-provider-probes.md)`.',
  )
})

test('escapeVueHazardsInLine escapes placeholder tags and double braces outside code spans', () => {
  assert.equal(
    escapeVueHazardsInLine('Notify "<agent> · New reply" at http://<server-address>:11434'),
    'Notify "&lt;agent&gt; · New reply" at http://&lt;server-address&gt;:11434',
  )
  assert.equal(
    escapeVueHazardsInLine('Keep `<agent>` and `{{config.CtoAgent}}` untouched in code'),
    'Keep `<agent>` and `{{config.CtoAgent}}` untouched in code',
  )
  assert.equal(
    escapeVueHazardsInLine('Escape {{template.var}} in prose but keep <em>emphasis</em> and <br>'),
    'Escape &#123;&#123;template.var&#125;&#125; in prose but keep <em>emphasis</em> and <br>',
  )
})

test('transformMarkdown leaves fenced code blocks untouched and converts theme-aware picture blocks', () => {
  const input = [
    '<p align="center">',
    '  <picture>',
    '    <source media="(prefers-color-scheme: dark)" srcset="../.github/assets/phleet-task-flow-dark.svg">',
    '    <source media="(prefers-color-scheme: light)" srcset="../.github/assets/phleet-task-flow-light.svg">',
    '    <img src="../.github/assets/phleet-task-flow-light.svg" alt="flow" width="960">',
    '  </picture>',
    '</p>',
    '```bash',
    'echo "<agent>" && cat ../README.md',
    '```',
    'See [setup](setup.md#share-store) and <model>.',
  ].join('\n')

  const output = transformMarkdown(input, 'docs/architecture.md', PUBLISHED)
  assert.ok(output.includes('<DiagramView dark="/media/phleet-task-flow-dark.svg" light="/media/phleet-task-flow-light.svg" alt="flow" />'))
  assert.ok(!output.includes('<p align="center">'))
  assert.match(output, /echo "<agent>" && cat \.\.\/README\.md/)
  assert.match(output, /\[setup\]\(\/docs\/setup#share-store\) and &lt;model&gt;\./)
})

test('collectPublishedDocs includes curated docs and CHANGELOG while excluding evidence and spikes', () => {
  const docs = collectPublishedDocs(REPO_ROOT)
  const sources = new Set(docs.map(d => d.sourceRel))
  assert.ok(sources.has('docs/setup.md'))
  assert.ok(sources.has('docs/providers/gemini.md'))
  assert.ok(sources.has('docs/upgrading/README.md'))
  assert.ok(sources.has('CHANGELOG.md'))
  assert.ok(!Array.from(sources).some(s => s.startsWith('docs/evidence/') || s.startsWith('docs/spikes/')))
})

test('syncSite copies single-source brand assets and generates docs cleanly', () => {
  const { docCount } = syncSite(REPO_ROOT, SITE_DIR)
  assert.ok(docCount >= 30)
  assert.ok(fs.existsSync(path.join(SITE_DIR, 'public', 'favicon.svg')))
  assert.ok(fs.existsSync(path.join(SITE_DIR, 'public', 'media', 'phleet-logo-dark.svg')))
  assert.ok(fs.existsSync(path.join(SITE_DIR, 'public', 'media', 'phleet-logo-light.svg')))
  for (const base of ['phleet-roles', 'phleet-roles-mobile', 'phleet-architecture', 'phleet-task-flow', 'phleet-consensus-review', 'phleet-network-isolation', 'phleet-github-access']) {
    assert.ok(fs.existsSync(path.join(SITE_DIR, 'public', 'media', `${base}-dark.svg`)), `missing ${base}-dark.svg`)
    assert.ok(fs.existsSync(path.join(SITE_DIR, 'public', 'media', `${base}-light.svg`)), `missing ${base}-light.svg`)
  }
  assert.ok(fs.existsSync(path.join(SITE_DIR, 'docs', 'index.md')))
  assert.ok(fs.existsSync(path.join(SITE_DIR, 'docs', 'setup.md')))
  assert.ok(fs.existsSync(path.join(SITE_DIR, 'docs', 'cli.md')))
  assert.ok(fs.existsSync(path.join(SITE_DIR, 'docs', 'agents.md')))
  assert.ok(fs.existsSync(path.join(SITE_DIR, 'docs', 'workflows.md')))
  assert.ok(fs.existsSync(path.join(SITE_DIR, 'docs', 'providers', 'index.md')))
  assert.ok(fs.existsSync(path.join(SITE_DIR, 'docs', 'changelog.md')))
  assert.ok(fs.existsSync(path.join(SITE_DIR, 'docs', 'upgrading', 'index.md')))
  const cli = fs.readFileSync(path.join(SITE_DIR, 'docs', 'cli.md'), 'utf8')
  const setup = fs.readFileSync(path.join(SITE_DIR, 'docs', 'setup.md'), 'utf8')
  assert.ok(cli.includes('[uninstall steps](/docs/setup#uninstall)'))
  assert.match(setup, /^## Uninstall$/m)
  const llms = fs.readFileSync(path.join(SITE_DIR, 'public', 'llms.txt'), 'utf8')
  for (const href of ['/docs/setup.html', '/docs/cli.html', '/docs/', '/docs/providers/', '/docs/upgrading/']) {
    assert.ok(llms.includes(`(https://phleet.org${href})`), `Missing ${href} in llms.txt`)
  }
  assert.doesNotMatch(llms, /pr-acceptance/)
})

test('tracked architectural diagram SVGs stay in sync with scripts/generate-diagrams.mjs', () => {
  const script = path.join(REPO_ROOT, 'scripts', 'generate-diagrams.mjs')
  execFileSync(process.execPath, [script, '--check'], { stdio: 'pipe' })
})

test('published operator guides do not refer to retired setup and upgrade scripts', () => {
  for (const { sourceRel } of collectPublishedDocs(REPO_ROOT)) {
    if (sourceRel === 'CHANGELOG.md') continue
    const markdown = fs.readFileSync(path.join(REPO_ROOT, sourceRel), 'utf8')
    assert.doesNotMatch(markdown, /\b(?:setup|upgrade)\.sh\b/, sourceRel)
  }
})
