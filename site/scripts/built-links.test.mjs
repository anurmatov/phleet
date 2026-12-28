import { test } from 'node:test'
import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import { SITE_DIR } from './sync-docs.mjs'

test('homepage docs links resolve on a plain static host', () => {
  const dist = path.join(SITE_DIR, 'dist')
  const home = fs.readFileSync(path.join(dist, 'index.html'), 'utf8')
  const hrefs = Array.from(home.matchAll(/<a\b[^>]*\bhref="(\/docs\/[^"#?]*)/g), match => match[1])
  assert.ok(hrefs.length, 'no homepage docs links found')
  for (const href of new Set(hrefs)) {
    const target = href.endsWith('/') ? `${href}index.html` : href
    assert.ok(fs.statSync(path.join(dist, target), { throwIfNoEntry: false })?.isFile(), `No static file for ${href}`)
  }
})

test('visitors can reach the walkthrough from the README and site', () => {
  const read = file => fs.readFileSync(path.join(SITE_DIR, 'dist', file), 'utf8')
  const home = read('index.html')
  const readme = fs.readFileSync(new URL('../../README.md', import.meta.url), 'utf8')
  assert.ok(home.includes('href="/docs/agents.html#give-an-agent-a-role"'))
  assert.ok(read('docs/agents.html').includes('id="give-an-agent-a-role"'))
  assert.ok(home.includes('href="#quickstart"') && home.includes('id="quickstart"'))
  assert.ok(home.includes('href="/docs/first-workflow.html"'))
  assert.ok(readme.includes('docs/first-workflow.md'))
  assert.ok(read('llms.txt').includes('https://phleet.org/docs/first-workflow.html'))
})

test('the 80-second intro is the only YouTube video on the site and in the README', () => {
  const dist = path.join(SITE_DIR, 'dist')
  const pages = fs.readdirSync(dist, { recursive: true }).filter(file => /\.(?:html|js|txt)$/.test(file))
  const published = pages.map(file => fs.readFileSync(path.join(dist, file), 'utf8')).join('\n')
  const readme = fs.readFileSync(new URL('../../README.md', import.meta.url), 'utf8')
  for (const content of [published, readme]) {
    const ids = Array.from(
      content.matchAll(/(?:youtu\.be\/|youtube(?:-nocookie)?\.com\/(?:embed\/|watch\?v=))([\w-]{11})/g), m => m[1])
    assert.deepEqual([...new Set(ids)], ['hH6Pya5ltv4'])
  }
})

test('the intro uses a self-hosted poster and does not embed YouTube before play', () => {
  const dist = path.join(SITE_DIR, 'dist')
  const home = fs.readFileSync(path.join(dist, 'index.html'), 'utf8')
  const readme = fs.readFileSync(new URL('../../README.md', import.meta.url), 'utf8')
  const poster = fs.readFileSync(new URL('../../.github/assets/phleet-intro-poster.jpg', import.meta.url))
  const hero = home.match(/<section class="ph-hero"[^>]*>([\s\S]*?)<\/section>/)?.[1]
  assert.ok(hero, 'missing hero')
  assert.match(hero, /href="https:\/\/github\.com\/anurmatov\/phleet"[^>]*>GitHub/)
  assert.equal((home.match(/\bid="video"/g) ?? []).length, 1)
  assert.ok(home.indexOf('id="video"') < home.indexOf('id="quickstart"'))
  const video = hero.split('id="video"')[1]
  assert.ok(video, 'intro video must be in the hero')
  assert.match(video, /<button\b[^>]*type="button"[^>]*aria-label="Play 80-second Phleet intro video"/)
  assert.match(video, /src="\/phleet-intro-poster\.jpg"/)
  assert.match(video, /href="https:\/\/youtu\.be\/hH6Pya5ltv4" target="_blank" rel="noopener noreferrer"/)
  assert.doesNotMatch(home, /<iframe\b|youtube-nocookie\.com|ytimg\.com|<script\b[^>]*\bsrc="https?:\/\//)
  assert.deepEqual(fs.readFileSync(path.join(dist, 'phleet-intro-poster.jpg')), poster)
  assert.match(readme, /<a href="https:\/\/youtu\.be\/hH6Pya5ltv4">\s*<img src="\.github\/assets\/phleet-intro-poster\.jpg"[^>]*width="900">\s*<br>\s*<strong>Watch the 80-second Phleet intro on YouTube<\/strong>/)
})

test('llms.txt URLs resolve to HTML files on a plain static host', () => {
  const dist = path.join(SITE_DIR, 'dist')
  const llms = fs.readFileSync(path.join(dist, 'llms.txt'), 'utf8')
  const urls = Array.from(llms.matchAll(/\]\(([^)]+)\)/g), match => match[1])
  assert.ok(urls.length, 'no llms.txt URLs found')
  for (const href of urls) {
    const url = new URL(href)
    assert.equal(url.origin, 'https://phleet.org')
    const target = url.pathname.endsWith('/') ? `${url.pathname}index.html` : url.pathname
    assert.ok(target.endsWith('.html'), `Not an HTML path: ${href}`)
    assert.ok(fs.statSync(path.join(dist, target), { throwIfNoEntry: false })?.isFile(), `No static file for ${href}`)
  }
})

test('site publishes the approved social card, sitemap, and robots.txt', () => {
  const read = file => fs.readFileSync(path.join(SITE_DIR, 'dist', file), 'utf8')
  const card = fs.readFileSync(path.join(SITE_DIR, 'dist', 'og-card.png'))
  assert.deepEqual(card, fs.readFileSync(new URL('../../.github/assets/phleet-social-preview.png', import.meta.url)))
  assert.equal(card.readUInt32BE(16), 1280)
  assert.equal(card.readUInt32BE(20), 640)

  const sitemap = read('sitemap.xml')
  for (const page of ['/', '/docs/', '/docs/setup.html', '/docs/first-workflow.html', '/docs/providers/', '/privacy.html', '/support.html']) {
    assert.ok(sitemap.includes(`<loc>https://phleet.org${page}</loc>`), `Missing ${page} in sitemap`)
  }
  assert.equal(read('robots.txt'), 'User-agent: *\nAllow: /\nSitemap: https://phleet.org/sitemap.xml\n')
})

test('landing pages and guides have distinct canonical URLs, titles, and descriptions', () => {
  const tags = []
  for (const [file, pathname] of [['index.html', '/'], ['docs/setup.html', '/docs/setup.html'],
    ['docs/index.html', '/docs/'], ['docs/first-workflow.html', '/docs/first-workflow.html'],
    ['docs/providers/index.html', '/docs/providers/'], ['docs/workflows.html', '/docs/workflows.html'],
    ['privacy.html', '/privacy.html'], ['support.html', '/support.html']]) {
    const html = fs.readFileSync(path.join(SITE_DIR, 'dist', file), 'utf8').split('</head>')[0]
    const url = `https://phleet.org${pathname}`
    const image = 'https://phleet.org/og-card.png'
    const canonical = Array.from(html.matchAll(/<link rel="canonical" href="([^"]+)">/g), m => m[1])
    const meta = (attribute, key) => {
      const values = Array.from(html.matchAll(new RegExp(`<meta ${attribute}="${key}" content="([^"]+)">`, 'g')), m => m[1])
      assert.equal(values.length, 1, `${file} must have exactly one ${key} tag`)
      return values[0]
    }
    const og = key => meta('property', `og:${key}`)
    const twitter = key => meta('name', `twitter:${key}`)

    assert.deepEqual(canonical, [url])
    assert.equal(og('url'), url)
    assert.equal(og('image'), image)
    assert.equal(og('image:width'), '1280')
    assert.equal(og('image:height'), '640')
    assert.ok(og('image:alt').includes('Phleet'))
    assert.equal(twitter('card'), 'summary_large_image')
    assert.equal(twitter('image'), image)
    const title = og('title')
    const description = og('description')
    assert.equal(meta('name', 'description'), description)
    assert.equal(twitter('title'), title)
    assert.equal(twitter('description'), description)
    tags.push({ title, description })

    const schema = html.match(/<script type="application\/ld\+json">([^<]+)<\/script>/)
    if (pathname === '/') {
      assert.equal(JSON.parse(schema[1])['@type'], 'SoftwareApplication')
      assert.equal(JSON.parse(schema[1]).url, url)
    } else {
      assert.equal(schema, null)
    }
  }
  assert.equal(new Set(tags.map(t => t.title)).size, tags.length)
  assert.equal(new Set(tags.map(t => t.description)).size, tags.length)
})

// #716: the App Store's privacy policy and support URLs, linked from every footer.
test('privacy and support pages are linked from the footers and resolve on a plain static host', () => {
  const dist = path.join(SITE_DIR, 'dist')
  const read = file => fs.readFileSync(path.join(dist, file), 'utf8')
  for (const file of ['index.html', 'privacy.html', 'support.html']) {
    const html = read(file)
    for (const href of ['/privacy.html', '/support.html']) {
      assert.ok(html.includes(`href="${href}"`), `${file} does not link ${href}`)
      assert.ok(fs.statSync(path.join(dist, href), { throwIfNoEntry: false })?.isFile(), `No static file for ${href}`)
    }
  }
  // The home page draws its own footer only.
  assert.equal((read('index.html').match(/<footer\b/g) ?? []).length, 1)
  assert.match(read('privacy.html'), /<h1[^>]*>Privacy Policy/)
  assert.ok(read('privacy.html').includes('href="https://github.com/anurmatov/phleet/edit/main/site/privacy.md"'))
  assert.match(read('support.html'), /href="\/docs\/phone-setup-code\.html#reaching-your-server-over-https"/)
})

test('both footer layouts link to the builder with a decorative icon', () => {
  const dist = path.join(SITE_DIR, 'dist')
  assert.ok(fs.statSync(path.join(dist, 'media', 'anvarlab-mark.svg')).isFile())
  for (const [file, size] of [['index.html', 16], ['privacy.html', 14], ['support.html', 14]]) {
    const html = fs.readFileSync(path.join(dist, file), 'utf8')
    const footers = Array.from(html.matchAll(/<footer\b[^>]*>([\s\S]*?)<\/footer>/g), m => m[1])
    const footer = footers.find(f => f.includes('Built by'))
    assert.ok(footer, `Missing attribution in ${file}`)
    assert.match(footer, /href="https:\/\/anvarlab\.com" target="_blank" rel="noopener noreferrer"/)
    assert.ok(footer.includes(`src="/media/anvarlab-mark.svg" width="${size}" height="${size}" alt=""`))
    assert.equal((html.match(/href="https:\/\/anvarlab\.com"/g) ?? []).length, 1)
  }
})

test('the README keeps responsive role diagrams and the homepage replaces them with three pillars', () => {
  const read = file => fs.readFileSync(path.join(SITE_DIR, 'dist', file), 'utf8')
  const home = read('index.html')
  const readme = fs.readFileSync(new URL('../../README.md', import.meta.url), 'utf8')
  for (const variant of ['dark', 'light', 'mobile-dark', 'mobile-light']) {
    const name = `phleet-roles-${variant}.svg`
    assert.ok(readme.includes(`.github/assets/${name}`))
    assert.ok(!home.includes(`/media/${name}`))
    assert.match(read('media/' + name), /<title[^>]*>Meet your fleet<\/title>/)
  }
  for (const page of [readme, home, ...['index', 'first-workflow', 'architecture', 'workflows'].map(page => read(`docs/${page}.html`))]) {
    assert.doesNotMatch(page, /#(?:demo|collaboration)\b|id="(?:demo|collaboration)"/)
  }
  for (const component of ['AgentExamples', 'TripWorkflow']) {
    assert.ok(!fs.existsSync(path.join(SITE_DIR, '.vitepress/theme/components', `${component}.vue`)))
    assert.ok(!home.includes(component))
  }
})

test('technical guides publish expandable figures and render API sequences locally', () => {
  const read = file => fs.readFileSync(path.join(SITE_DIR, 'dist', file), 'utf8')
  for (const [page, count] of [['architecture', 4], ['workflows', 1], ['agent-identity', 1], ['projects', 1], ['first-party-api', 4]]) {
    const html = read(`docs/${page}.html`)
    assert.equal((html.match(/<dialog\b[^>]*aria-label="Expanded diagram"/g) ?? []).length, count, page)
    assert.doesNotMatch(html, /language-mermaid|<DiagramView/)
  }
  const api = read('docs/first-party-api.html')
  const sequences = new Set(Array.from(api.matchAll(/src="\/media\/(docs-first-party-api-\d+-(?:light|dark)\.svg)"/g), m => m[1]))
  assert.equal(sequences.size, 8)
  for (const name of sequences) {
    const svg = read('media/' + name)
    assert.match(svg, /class="lifeline"/)
    assert.match(svg, /class="message"/)
    assert.doesNotMatch(svg, /@import|https:\/\//)
  }
})

test('homepage, README, and phone setup guide link Phleet Console on the App Store with remote access guidance', () => {
  const appStoreUrl = 'https://apps.apple.com/app/phleet-console/id6812988884'
  const read = file => fs.readFileSync(path.join(SITE_DIR, 'dist', file), 'utf8')
  const home = read('index.html')
  const phoneDoc = read('docs/phone-setup-code.html')
  const readme = fs.readFileSync(new URL('../../README.md', import.meta.url), 'utf8')

  for (const [label, content] of [['homepage', home], ['phone-setup-code', phoneDoc]]) {
    assert.ok(content.includes(`href="${appStoreUrl}"`), `${label} missing App Store link`)
    assert.match(content, /Tailscale/i, `${label} missing Tailscale guidance`)
    assert.match(content, /Cloudflare Tunnel/i, `${label} missing Cloudflare Tunnel guidance`)
    assert.match(content, /zero open router ports/i, `${label} missing zero open router ports note`)
    assert.match(content, /built-in demo/i, `${label} missing built-in demo note`)
  }
  assert.ok(home.includes('id="mobile"'))
  assert.ok(home.includes('href="/docs/phone-setup-code.html"'))
  assert.ok(readme.includes(appStoreUrl))
  assert.match(readme, /Tailscale/i)
  assert.match(readme, /Cloudflare Tunnel/i)
  assert.match(readme, /zero open router ports/i)
  assert.match(readme, /built-in demo/i)
})

test('homepage tells the five-part story and publishes the screenshot gallery', () => {
  const dist = path.join(SITE_DIR, 'dist')
  const html = fs.readFileSync(path.join(dist, 'index.html'), 'utf8')
  const sections = [...html.matchAll(/<section\b([^>]*)>([\s\S]*?)<\/section>/g)]
  assert.deepEqual(sections.map(s => s[1].match(/id="([^"]+)"/)?.[1]),
    [undefined, 'architecture', 'dashboard', 'mobile', 'quickstart'])
  assert.match(sections[0][2], /Talk to one lead agent\. .*Your fleet handles the rest\./)
  assert.match(sections[0][2], /href="#mobile"/)
  assert.equal(sections[1][2].match(/<article\b/g)?.length, 3)
  assert.doesNotMatch(html, /localhost:3700|phleet-dashboard\.png/)
  assert.match(sections[2][2], /src="\/media\/home\/office.jpg"/)
  assert.match(sections[3][2], /ios-chat\.webp/)
  assert.match(sections[3][2], /ios-setup\.webp/)
  for (const file of ['office.jpg', 'desk.jpg', 'agents.jpg', 'activity.jpg', 'board.jpg', 'servers.jpg',
    'lounge.jpg', 'nap.jpg', 'ios-chat.webp', 'ios-setup.webp']) {
    assert.ok(fs.statSync(path.join(dist, 'media', 'home', file)).size > 0, file)
  }
  assert.match(sections[4][2], /install\.sh \| bash[\s\S]*phleet init/)
})

test('iOS previews publish full-height transparent phone frames at their declared size', () => {
  const dist = path.join(SITE_DIR, 'dist')
  const home = fs.readFileSync(path.join(dist, 'index.html'), 'utf8')
  for (const file of ['ios-chat.webp', 'ios-setup.webp']) {
    const image = fs.readFileSync(path.join(dist, 'media', 'home', file))
    assert.equal(image.toString('ascii', 8, 16), 'WEBPVP8X')
    assert.ok(image[20] & 0x10, file + ' needs transparent corners')
    // VP8X stores the canvas width and height minus one as 24-bit integers.
    const width = image.readUIntLE(24, 3) + 1
    const height = image.readUIntLE(27, 3) + 1
    assert.deepEqual([width, height], [1016, 2160], file)
    assert.ok(home.includes(`src="/media/home/${file}" width="${width}" height="${height}"`))
  }
})

test('the navbar, both footers and README link to Phleet on X', () => {
  const url = 'https://x.com/phleetorg'
  for (const page of ['index.html', 'support.html', 'privacy.html']) {
    const html = fs.readFileSync(path.join(SITE_DIR, 'dist', page), 'utf8')
    assert.match(html, /<a [^>]*href="https:\/\/x\.com\/phleetorg"[^>]*><span class="vpi-social-x">/)
    const footers = [...html.matchAll(/<footer\b[^>]*>([\s\S]*?)<\/footer>/g)]
    assert.ok(footers.some(([, footer]) => footer.includes('href="https://x.com/phleetorg" target="_blank" rel="noopener noreferrer"')), page)
  }
  assert.match(fs.readFileSync(path.join(SITE_DIR, 'dist', 'vp-icons.css'), 'utf8'), /\.vpi-social-x\b/)
  const readme = fs.readFileSync(new URL('../../README.md', import.meta.url), 'utf8')
  assert.ok(readme.includes(`[**X**](${url})`))
  assert.ok(readme.includes(`[@phleetorg on X](${url})`))
})
