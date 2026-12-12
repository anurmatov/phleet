import { defineConfig } from 'vitepress'

export default defineConfig({
  title: 'Phleet',
  description: 'A self-hosted team of AI agents you run by talking to one of them.',
  outDir: './dist',
  srcExclude: ['docs-index.md'],
  appearance: 'dark',
  ignoreDeadLinks: [/^https?:\/\/localhost/],

  head: [
    ['link', { rel: 'icon', type: 'image/svg+xml', href: '/favicon.svg' }],
    ['meta', { name: 'theme-color', content: '#0b0d10' }],
    ['meta', { property: 'og:type', content: 'website' }],
    ['meta', { property: 'og:site_name', content: 'Phleet' }],
    ['meta', { property: 'og:title', content: 'Phleet — Self-hosted team of AI agents' }],
    [
      'meta',
      {
        property: 'og:description',
        content: 'Run Claude, Codex, Gemini, and local models as Docker containers orchestrated with Temporal, RabbitMQ, and shared Qdrant memory.',
      },
    ],
    ['meta', { property: 'og:url', content: 'https://phleet.org' }],
    ['meta', { property: 'og:image', content: 'https://phleet.org/media/phleet-dashboard.png' }],
  ],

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
      { text: 'Releases', link: 'https://github.com/anurmatov/phleet/releases' },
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
            { text: 'Agents, Roles & Contexts', link: '/docs/agents' },
            { text: 'Workflows & Visual Editor', link: '/docs/workflows' },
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
    ],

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
        return `https://github.com/anurmatov/phleet/edit/main/${relativePath}`
      },
      text: 'Edit this page on GitHub',
    },
  },
})
