import fs from 'node:fs'
import { renderMermaidSVG } from 'beautiful-mermaid'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

const __dirname = path.dirname(fileURLToPath(import.meta.url))
export const SITE_DIR = path.resolve(__dirname, '..')
export const REPO_ROOT = path.resolve(SITE_DIR, '..')
const GITHUB_BLOB_BASE = 'https://github.com/anurmatov/phleet/blob/main'

const HTML_TAGS = new Set([
  'a', 'abbr', 'b', 'blockquote', 'br', 'code', 'dd', 'del', 'details', 'div',
  'dl', 'dt', 'em', 'h1', 'h2', 'h3', 'h4', 'h5', 'h6', 'hr', 'i', 'img',
  'ins', 'kbd', 'li', 'mark', 'ol', 'p', 'picture', 'pre', 'q', 's', 'samp',
  'small', 'source', 'span', 'strong', 'sub', 'summary', 'sup', 'table',
  'tbody', 'td', 'tfoot', 'th', 'thead', 'tr', 'u', 'ul', 'var', 'wbr',
])

const PUBLISHED_SUBDIRS = ['', 'providers', 'upgrading']

const INTERNAL_ONLY_DOCS = new Set([
  'docs/pr-acceptance.md',
  'docs/reply-ownership-mutations.md',
  'docs/uwe-signal-buffer-mutations.md',
])

function splitAnchor(target) {
  const hashIdx = target.indexOf('#')
  if (hashIdx === -1) return [target, '']
  return [target.slice(0, hashIdx), target.slice(hashIdx)]
}

/**
 * Rewrites a relative link target found in `sourceRelPath` (repo-root relative, e.g. `docs/setup.md`)
 * so that internal published docs stay on `/docs/...`, brand/diagram assets point to `/assets/...`,
 * and excluded repo paths (e.g. `docs/evidence/...`) resolve cleanly on GitHub.
 */
export function rewriteLinkTarget(rawTarget, sourceRelPath, publishedRepoPaths, repoRoot = REPO_ROOT) {
  // Keep links to homepage sections on the same host in previews and on mirrors.
  if (rawTarget?.startsWith('https://phleet.org/#')) return rawTarget.slice('https://phleet.org'.length)
  if (!rawTarget || /^(?:https?:|mailto:|tel:|#|\/)/i.test(rawTarget)) {
    return rawTarget
  }

  const [rawPath, anchor] = splitAnchor(rawTarget)
  if (!rawPath) return rawTarget

  const sourceDir = path.posix.dirname(sourceRelPath.replace(/\\/g, '/'))
  const resolved = path.posix.normalize(path.posix.join(sourceDir, rawPath))

  if (resolved.startsWith('.github/assets/')) {
    return `/media/${resolved.slice('.github/assets/'.length)}${anchor}`
  }

  if (resolved === 'README.md') {
    if (anchor === '#quickstart') return '/#quickstart'
    if (anchor === '#how-it-works') return '/#architecture'
    return `${GITHUB_BLOB_BASE}/README.md${anchor}`
  }

  if (resolved === 'CHANGELOG.md') {
    return `/docs/changelog${anchor}`
  }

  if (resolved === 'docs/upgrading/README.md') {
    return `/docs/upgrading/${anchor}`
  }

  if (resolved === 'docs/providers/README.md') {
    return `/docs/providers/${anchor}`
  }

  if (publishedRepoPaths.has(resolved)) {
    const withoutMd = resolved.replace(/\.md$/i, '')
    const vpAnchor = anchor.replace(/^#(\d)/, '#_$1')
    return `/${withoutMd}${vpAnchor}`
  }

  // Only link out to GitHub for excluded repo files (e.g. docs/evidence/, docs/spikes/, source files)
  // that actually exist in the repository; genuine typos stay untouched so VitePress fails the build.
  if (!resolved.startsWith('..') && fs.existsSync(path.join(repoRoot, resolved))) {
    return `${GITHUB_BLOB_BASE}/${resolved}${anchor}`
  }

  return rawTarget
}

/**
 * Escapes bare `<placeholder>` tokens and `{{...}}` interpolations outside inline code spans
 * so VitePress's Vue template compiler never misparses operator doc placeholders.
 */
export function escapeVueHazardsInLine(line) {
  const parts = line.split(/(`+[^`]*`+)/g)
  return parts
    .map((part, idx) => {
      if (idx % 2 === 1) return part
      let out = part.replace(/\{\{([^}\n]+)\}\}/g, '&#123;&#123;$1&#125;&#125;')
      out = out.replace(/<(\/?)([a-zA-Z][a-zA-Z0-9_-]*)([^>\n]*)>/g, (match, slash, tag, rest) => {
        if (HTML_TAGS.has(tag.toLowerCase())) return match
        if (!slash && /^:?\/\//.test(rest)) return match // autolink like <https://...>
        return `&lt;${slash}${tag}${rest}&gt;`
      })
      return out
    })
    .join('')
}

/**
 * Transforms a repo Markdown file for VitePress without mutating the source file.
 */
export function transformMarkdown(content, sourceRelPath, publishedRepoPaths, repoRoot = REPO_ROOT, mediaDir) {
  const lines = content.split(/\r?\n/)
  const out = []
  let activeFence = null

  for (const line of lines) {
    const fenceMatch = /^\s*(`{3,}|~{3,})/.exec(line)
    if (fenceMatch) {
      const marker = fenceMatch[1]
      if (!activeFence) {
        activeFence = marker[0]
      } else if (marker[0] === activeFence && /^\s*(?:`{3,}|~{3,})\s*$/.test(line)) {
        activeFence = null
      }
      out.push(line)
      continue
    }

    if (activeFence) {
      out.push(line)
      continue
    }

    // Rewrite Markdown links (including code-styled labels like [`file.md`](target)) and HTML src/href
    // outside inline code spans.
    const segments = line.split(/(`+[^`]*`+)/g)
    const rewritten = segments
      .map((seg, idx) => {
        if (idx % 2 === 1) return seg
        let s = seg.replace(/(\]\()([^)\s]+)([^)]*\))/g, (_, prefix, target, suffix) => {
          return `${prefix}${rewriteLinkTarget(target, sourceRelPath, publishedRepoPaths, repoRoot)}${suffix}`
        })
        s = s.replace(/(<(?:img|a|source)\b[^>]*?\b(?:src|href|srcset)=["'])([^"']+)(["'])/gi, (_, prefix, target, suffix) => {
          return `${prefix}${rewriteLinkTarget(target, sourceRelPath, publishedRepoPaths, repoRoot)}${suffix}`
        })
        return s
      })
      .join('')

    out.push(escapeVueHazardsInLine(rewritten))
  }

  return renderDiagrams(out.join('\n'), sourceRelPath, mediaDir)
}

// Keep Mermaid in the repository for GitHub. Publish ordinary SVG files so the site
// needs neither a browser-side graph library nor an external rendering service.
function renderDiagrams(markdown, source, mediaDir) {
  const parts = markdown.split(/(^[ \t]*(?:`{3,}|~{3,})[\s\S]*?^[ \t]*(?:`{3,}|~{3,})[ \t]*$)/gm)
  let index = 0
  return parts.map((part, idx) => {
    if (idx % 2 === 1) {
      const fence = mediaDir && /^```mermaid\n([\s\S]*?)\n```$/.exec(part)
      if (!fence) return part
      const base = source.replace(/\.md$/, '').replaceAll('/', '-') + '-' + (++index)
      const heading = parts[idx - 1].match(/^#+ .+$/gm)?.at(-1)?.replace(/^#+ /, '') || 'Sequence'
      const alt = heading.replaceAll('&', '&amp;').replaceAll('"', '&quot;')
      for (const [mode, colors] of Object.entries({
        dark: { bg: '#13161b', fg: '#e8ebf0', muted: '#c9d0da', accent: '#3ecf8e' },
        light: { bg: '#ffffff', fg: '#151a21', muted: '#354153', accent: '#08734e' },
      })) {
        const svg = renderMermaidSVG(fence[1], { font: 'Arial', ...colors })
          // Use system fonts and keep labels legible over dashed lifelines.
          .replace(/@import [^\n]+/g, '')
          .replace('<style>', '<style>text { paint-order: stroke; stroke: var(--bg); stroke-width: 3px; }')
        fs.writeFileSync(path.join(mediaDir, `${base}-${mode}.svg`), svg)
      }
      return `<DiagramView dark="/media/${base}-dark.svg" light="/media/${base}-light.svg" alt="${alt} sequence diagram" />\n\n::: details Read the sequence as text\n${part.replace('```mermaid', '```text')}\n:::`
    }
    // Replace the surrounding paragraph too. A dialog cannot be a child of a paragraph.
    return part.replace(/<p align="center">\s*<picture>\s*([\s\S]*?)\s*<\/picture>\s*<\/p>/gi, (full, inner) => {
      const dark = /<source\b[^>]*prefers-color-scheme:\s*dark[^>]*\bsrcset=["']([^"']+)["']/i.exec(inner)
      const light = /<source\b[^>]*prefers-color-scheme:\s*light[^>]*\bsrcset=["']([^"']+)["']/i.exec(inner)
      const alt = /<img\b[^>]*\balt="([^"]*)"/i.exec(inner)
      if (!dark || !light || !alt) return full
      return `<DiagramView dark="${dark[1]}" light="${light[1]}" alt="${alt[1]}" />`
    })
  }).join('')
}

export function collectPublishedDocs(repoRoot = REPO_ROOT) {
  const entries = []
  for (const sub of PUBLISHED_SUBDIRS) {
    const absDir = path.join(repoRoot, 'docs', sub)
    if (!fs.existsSync(absDir)) continue
    for (const item of fs.readdirSync(absDir, { withFileTypes: true })) {
      if (!item.isFile() || !item.name.endsWith('.md')) continue
      const sourceRel = path.posix.join('docs', sub, item.name)
      let destRel = sourceRel
      if (sourceRel === 'docs/upgrading/README.md') {
        destRel = 'docs/upgrading/index.md'
      } else if (sourceRel === 'docs/providers/README.md') {
        destRel = 'docs/providers/index.md'
      }
      entries.push({ sourceRel, destRel })
    }
  }
  entries.push({ sourceRel: 'CHANGELOG.md', destRel: 'docs/changelog.md' })
  return entries.sort((a, b) => a.sourceRel.localeCompare(b.sourceRel))
}

export function syncSite(repoRoot = REPO_ROOT, siteDir = SITE_DIR) {
  const outDocsDir = path.join(siteDir, 'docs')
  const outPublicDir = path.join(siteDir, 'public')
  const outMediaDir = path.join(outPublicDir, 'media')

  fs.rmSync(outDocsDir, { recursive: true, force: true })
  fs.mkdirSync(outDocsDir, { recursive: true })
  fs.mkdirSync(outMediaDir, { recursive: true })

  // Only media/home is authored here. Clear generated siblings, not the screenshots.
  for (const [dir, keep] of [[outPublicDir, 'media'], [outMediaDir, 'home']]) {
    for (const name of fs.readdirSync(dir)) {
      if (name !== keep) fs.rmSync(path.join(dir, name), { recursive: true, force: true })
    }
  }

  // 1. Copy brand and diagram assets from repo root single source of truth.
  const repoAssetsDir = path.join(repoRoot, '.github', 'assets')
  if (fs.existsSync(repoAssetsDir)) {
    for (const item of fs.readdirSync(repoAssetsDir, { withFileTypes: true })) {
      if (item.isFile()) {
        const dest = item.name === 'phleet-social-preview.png'
          ? path.join(outPublicDir, 'og-card.png')
          : path.join(outMediaDir, item.name)
        fs.copyFileSync(path.join(repoAssetsDir, item.name), dest)
        if (item.name === 'phleet-intro-poster.jpg') {
          fs.copyFileSync(dest, path.join(outPublicDir, item.name))
        }
      }
    }
  }
  const faviconSrc = path.join(repoRoot, 'src', 'fleet-dashboard', 'public', 'favicon.svg')
  if (fs.existsSync(faviconSrc)) {
    fs.copyFileSync(faviconSrc, path.join(outPublicDir, 'favicon.svg'))
  }

  fs.writeFileSync(path.join(outPublicDir, 'robots.txt'), 'User-agent: *\nAllow: /\nSitemap: https://phleet.org/sitemap.xml\n')

  // 2. Copy curated docs landing overview page.
  const docsIndexSrc = path.join(siteDir, 'docs-index.md')
  if (fs.existsSync(docsIndexSrc)) {
    fs.copyFileSync(docsIndexSrc, path.join(outDocsDir, 'index.md'))
  }

  // 3. Transform and sync curated docs/*.md + CHANGELOG.md into site/docs/.
  const docs = collectPublishedDocs(repoRoot)
  const publishedSet = new Set(docs.map(d => d.sourceRel))

  const llmsEntries = []

  for (const { sourceRel, destRel } of docs) {
    const absSrc = path.join(repoRoot, sourceRel)
    const absDest = path.join(siteDir, destRel)
    fs.mkdirSync(path.dirname(absDest), { recursive: true })
    const raw = fs.readFileSync(absSrc, 'utf8')
    const transformed = transformMarkdown(raw, sourceRel, publishedSet, repoRoot, outMediaDir)
    fs.writeFileSync(absDest, transformed, 'utf8')

    if (!INTERNAL_ONLY_DOCS.has(sourceRel)) {
      const h1 = raw.split(/\r?\n/).find(l => l.startsWith('# '))?.slice(2).trim() || path.basename(destRel, '.md')
      const urlPath = destRel.endsWith('/index.md')
        ? `/${destRel.slice(0, -'index.md'.length)}`
        : `/${destRel.replace(/\.md$/i, '.html')}`
      llmsEntries.push({ title: h1, url: `https://phleet.org${urlPath}` })
    }
  }

  // 4. Generate llms.txt index for AI coding assistants.
  const llmsLines = [
    '# Phleet Documentation',
    '',
    '> Self-hosted multi-agent AI platform built on Docker, RabbitMQ, Temporal, Qdrant, and MySQL.',
    '',
    '## Docs',
    '',
    '- [Documentation Overview](https://phleet.org/docs/)',
    ...llmsEntries.map(e => `- [${e.title}](${e.url})`),
    '',
  ]
  fs.writeFileSync(path.join(outPublicDir, 'llms.txt'), llmsLines.join('\n'), 'utf8')

  return { docCount: docs.length }
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const { docCount } = syncSite()
  console.log(`Synced ${docCount} docs and repository brand assets into site/`)
}
