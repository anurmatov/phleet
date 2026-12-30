import { defineConfig, type HeadConfig } from 'vitepress'

const hostname = 'https://phleet.org'
const image = `${hostname}/og-card.png`

const guideDescriptions: Record<string, string> = {
  'docs/index.md': 'Choose a model, install Phleet and create agents for everyday tasks. Find setup, CLI, architecture and troubleshooting guides.',
  'docs/setup.md': 'Install Phleet with Docker Compose, sign in with a provider or connect a local model, and launch your first agent in Web Chat.',
  'docs/agents.md': 'Create an AI agent with its own role, tools and model. Try a budget helper or group chat host, then customize instructions and recurring tasks.',
  'docs/first-workflow.md': 'Follow a CSV export from Web Chat to a GitHub pull request. Set up an independent reviewer, request changes and approve the commit that passed CI.',
  'docs/providers/index.md': 'Compare Claude, Codex, Gemini and local models in Phleet. Set up containerized OAuth, check plan limits and choose a model for each agent.',
  'docs/workflows.md': 'Run multi-agent workflows with Temporal. Learn how independent reviewers reach consensus, where you approve changes and how to edit a workflow.',
}

export default defineConfig({
  title: 'Phleet',
  description: 'Open-source, self-hosted multi-agent AI platform in Docker. Run Claude, Codex, Gemini, or local models with Web Chat, a native iOS app, and Telegram.',
  outDir: './dist',
  srcExclude: ['docs-index.md'],
  appearance: 'dark',
  sitemap: { hostname },
  ignoreDeadLinks: [/^https?:\/\/localhost/],

  head: [
    ['link', { rel: 'icon', type: 'image/svg+xml', href: '/favicon.svg' }],
    ['meta', { name: 'theme-color', content: '#0b0d10' }],
    ['meta', { property: 'og:type', content: 'website' }],
    ['meta', { property: 'og:site_name', content: 'Phleet' }],
  ],

  transformPageData(page) {
    if (!page.description && page.relativePath.startsWith('docs/')) {
      page.description = guideDescriptions[page.relativePath] || `${page.title} — Phleet documentation for running a self-hosted team of AI agents.`
    }
  },

  transformHead({ pageData, title, description }) {
    const { relativePath } = pageData
    const pathname = relativePath.replace(/(^|\/)index\.md$/, '$1').replace(/\.md$/, '.html')
    const url = `${hostname}/${pathname}`
    const head: HeadConfig[] = [
      ['link', { rel: 'canonical', href: url }],
      ['meta', { property: 'og:url', content: url }],
      ['meta', { property: 'og:title', content: title }],
      ['meta', { property: 'og:description', content: description }],
      ['meta', { property: 'og:image', content: image }],
      ['meta', { property: 'og:image:width', content: '1280' }],
      ['meta', { property: 'og:image:height', content: '640' }],
      ['meta', { property: 'og:image:alt', content: 'Phleet — Self-hosted team of AI agents' }],
      ['meta', { name: 'twitter:card', content: 'summary_large_image' }],
      ['meta', { name: 'twitter:title', content: title }],
      ['meta', { name: 'twitter:description', content: description }],
      ['meta', { name: 'twitter:image', content: image }],
    ]
    if (!pathname) {
      head.push(['script', { type: 'application/ld+json' }, JSON.stringify({
        '@context': 'https://schema.org',
        '@type': 'SoftwareApplication',
        name: 'Phleet',
        url,
        description,
        image,
        operatingSystem: 'Linux, macOS, iOS',
        applicationCategory: 'ProductivityApplication',
        isAccessibleForFree: true,
        sameAs: [
          'https://github.com/anurmatov/phleet',
          'https://github.com/anurmatov/phleet-ios',
          'https://x.com/phleetorg',
        ],
        softwareHelp: hostname + '/docs/',
      }).replace(/</g, '\\u003c')])
    }
    return head
  },

  themeConfig: {
    logo: {
      light: '/media/phleet-logo-light.svg',
      dark: '/media/phleet-logo-dark.svg',
      alt: 'phleet',
    },
    siteTitle: false,

    nav: [
      { text: 'Docs', link: '/docs/', activeMatch: '^/docs/' },
      { text: 'Setup', link: '/docs/setup' },
      { text: 'CLI', link: '/docs/cli' },
      { text: 'Providers', link: '/docs/providers/' },
      { text: 'Changelog', link: '/docs/changelog' },
    ],

    sidebar: {
      '/docs/': [
        {
          text: 'Start Here',
          items: [
            { text: 'Overview', link: '/docs/' },
            { text: 'Setup & Installation', link: '/docs/setup' },
            { text: 'CLI Reference', link: '/docs/cli' },
            { text: 'Architecture', link: '/docs/architecture' },
            { text: 'Platform Support', link: '/docs/platform-support' },
          ],
        },
        {
          text: 'Core Concepts',
          items: [
            { text: 'Projects & GitHub', link: '/docs/projects' },
            { text: 'Agents, Roles & Contexts', link: '/docs/agents' },
            { text: 'Workflows & Visual Editor', link: '/docs/workflows' },
            { text: 'Coding Walkthrough', link: '/docs/first-workflow' },
            { text: 'Memory Search', link: '/docs/memory-search' },
            { text: 'Configuration', link: '/docs/configuration' },
            { text: 'Output Styles', link: '/docs/output-styles' },
          ],
        },
        {
          text: 'AI Providers',
          items: [
            { text: 'Overview', link: '/docs/providers/' },
            { text: 'Gemini / Antigravity', link: '/docs/providers/gemini' },
            { text: 'Local Models', link: '/docs/providers/local-models' },
            { text: 'Claude Local Models', link: '/docs/providers/claude-local-models' },
            { text: 'Codex Local Models', link: '/docs/providers/codex-local-models' },
            { text: 'Codex Hosted Models', link: '/docs/providers/codex-hosted-models' },
            { text: 'Harness Defaults', link: '/docs/providers/harness-defaults' },
            { text: 'Provider Sessions', link: '/docs/provider-sessions' },
          ],
        },
        {
          text: 'Chat, Telegram & Apps',
          items: [
            { text: 'Telegram', link: '/docs/telegram' },
            { text: 'Primary-Human Priority', link: '/docs/primary-human-priority' },
            { text: 'Phone Setup Code', link: '/docs/phone-setup-code' },
            { text: 'Push Notifications', link: '/docs/push-notifications' },
            { text: 'Web Chat & Comms', link: '/docs/comms-deployment' },
          ],
        },
        {
          text: 'Security & Identity',
          items: [
            { text: 'Sign-in', link: '/docs/sign-in' },
            { text: 'Agent Identity', link: '/docs/agent-identity' },
            { text: 'Secret Placeholders', link: '/docs/secret-placeholders' },
            { text: 'Datastore Client Auth', link: '/docs/datastore-client-auth' },
            { text: 'ACL Rollout', link: '/docs/acl-rollout' },
          ],
        },
        {
          text: 'Operations & Releases',
          items: [
            { text: 'Upgrading', link: '/docs/upgrading/' },
            { text: 'Internal Ports & Qdrant Pin', link: '/docs/upgrading/internal-ports-loopback' },
            { text: 'Activity', link: '/docs/activity' },
            { text: 'Manage Containers', link: '/docs/containers' },
            { text: 'Troubleshooting', link: '/docs/troubleshooting' },
            { text: 'Releases', link: '/docs/releases' },
            { text: 'Changelog', link: '/docs/changelog' },
          ],
        },
        {
          text: 'Reference & Internals',
          collapsed: true,
          items: [
            { text: 'Autonomous Delivery', link: '/docs/autonomous-delivery' },
            { text: 'Durable Delegation', link: '/docs/durable-delegation' },
            { text: 'Human Input Requests', link: '/docs/human-input-requests' },
            { text: 'Workflow Event Values', link: '/docs/workflow-event-values' },
            { text: 'Workflow Failure Notifier', link: '/docs/workflow-failure-notifier' },
            { text: 'First-Party API', link: '/docs/first-party-api' },
            { text: 'Conversation Protocol', link: '/docs/conversation-protocol' },
            { text: 'Comms Journal', link: '/docs/comms-journal' },
            { text: 'Development', link: '/docs/development' },
          ],
        },
      ],
    },

    search: {
      provider: 'local',
    },

    socialLinks: [
      { icon: 'github', link: 'https://github.com/anurmatov/phleet' },
      { icon: 'x', link: 'https://x.com/phleetorg' },
    ],

    // Shown on pages without a sidebar (Privacy, Support); the home page has its own footer.
    footer: {
      message: '<a href="/support.html">Support</a> · <a href="/privacy.html">Privacy</a> · <a href="https://x.com/phleetorg" target="_blank" rel="noopener noreferrer">X</a> · Built by <a class="ph-built-by-link" href="https://anvarlab.com" target="_blank" rel="noopener noreferrer"><img class="ph-built-by-icon" src="/media/anvarlab-mark.svg" width="14" height="14" alt=""> anvarlab.com</a>',
    },

    editLink: {
      pattern: ({ relativePath }) => {
        if (relativePath === 'docs/index.md') {
          return 'https://github.com/anurmatov/phleet/edit/main/site/docs-index.md'
        }
        if (relativePath === 'docs/changelog.md') {
          return 'https://github.com/anurmatov/phleet/edit/main/CHANGELOG.md'
        }
        if (relativePath === 'docs/upgrading/index.md') {
          return 'https://github.com/anurmatov/phleet/edit/main/docs/upgrading/README.md'
        }
        if (relativePath === 'docs/providers/index.md') {
          return 'https://github.com/anurmatov/phleet/edit/main/docs/providers/README.md'
        }
        // Pages written for the site itself (Privacy, Support) live in site/, not the synced docs.
        if (!relativePath.includes('/')) {
          return `https://github.com/anurmatov/phleet/edit/main/site/${relativePath}`
        }
        return `https://github.com/anurmatov/phleet/edit/main/${relativePath}`
      },
      text: 'Edit this page on GitHub',
    },
  },
})
