<script setup lang="ts">
import { ref } from 'vue'
import { withBase } from 'vitepress'

const installSnippet =
  'curl -fsSL https://raw.githubusercontent.com/anurmatov/phleet/main/install.sh | bash\nphleet init'

const copied = ref(false)
let copyTimer: ReturnType<typeof setTimeout> | null = null

async function copyInstall() {
  try {
    await navigator.clipboard.writeText(installSnippet)
    copied.value = true
    if (copyTimer) clearTimeout(copyTimer)
    copyTimer = setTimeout(() => {
      copied.value = false
    }, 2000)
  } catch {
    copied.value = false
  }
}

const pillars = [
  {
    title: 'Yours',
    tag: 'Self-hosted',
    body: 'Runs in Docker on your own host with your provider subscriptions or local models. Zero hosted middleman; outbound traffic goes only to providers you configure.',
  },
  {
    title: 'Reviewed',
    tag: 'Consensus',
    body: 'Multiple reviewer agents — typically on different models — evaluate designs and PRs before changes reach you. Keep human gates or run autonomous delivery when you choose.',
  },
  {
    title: 'Changed while running',
    tag: 'Live config',
    body: 'Agents, role instructions, project contexts, schedules, and visual Temporal workflow definitions are versioned records you update from chat or the dashboard with no redeploy.',
  },
  {
    title: 'Shared memory',
    tag: 'Qdrant + MCP',
    body: 'Every agent searches and stores scoped semantic memory through fleet-memory on an isolated internal network, carrying context across sessions and models.',
  },
]

const providers = [
  { name: 'Claude', detail: 'claude -p · subscription OAuth + auto-refresh' },
  { name: 'Codex', detail: 'codex app-server · JSON-RPC 2.0 + auto-refresh' },
  { name: 'Gemini', detail: 'agy acp · Google AI subscription + auto-refresh' },
  { name: 'Local models', detail: 'Ollama & LM Studio via Claude or Codex' },
  { name: 'Hosted plans', detail: 'Z.ai GLM Coding Plan through Codex' },
]

const deliverySteps = [
  { n: '01', title: 'Ask in chat', body: '“Add a CSV export to the orders page.”' },
  { n: '02', title: 'Approve the design', body: 'Review the proposed fields, scope, and tests before an agent starts coding.' },
  { n: '03', title: 'Get an independent review', body: 'A developer agent opens a PR. Separate reviewers return a verdict or ask for changes.' },
  { n: '04', title: 'Approve and merge', body: 'Approve the reviewed PR at the merge gate. The workflow reports the merged change.' },
]

const flowSteps = [
  { n: '01', title: 'Talk to your Co-CTO', body: 'Message one lead agent in built-in Web Chat, Telegram, or the iOS app in plain English.' },
  { n: '02', title: 'Temporal orchestrates', body: 'Versioned workflows coordinate design, implementation, reviews, retries, and approval gates.' },
  { n: '03', title: 'RabbitMQ dispatches', body: 'Each worker agent runs in its own Docker container and picks up tasks from its queue.' },
  { n: '04', title: 'Scoped MCP tools', body: 'Agents authenticate with signed fa1 identities to reach memory, workflows, git, and browser tools.' },
  { n: '05', title: 'Reviewed delivery', body: 'Consensus reviewers synthesize verdicts and stream progress, files, and results back to you.' },
]
</script>

<template>
  <div class="ph-home">
    <!-- Hero -->
    <section class="ph-hero">
      <div class="ph-hero-bg" aria-hidden="true" />
      <div class="ph-container ph-hero-inner">
        <div class="ph-pill">
          <span class="ph-pill-dot" aria-hidden="true" />
          Open Source · Self-Hosted · Multi-Agent Platform
        </div>

        <h1 class="ph-h1">
          A self-hosted team of AI agents you run by talking to one of them.
        </h1>

        <p class="ph-lead">
          Phleet runs Claude, Codex, Gemini, and local models as Docker containers on your own
          machine. Ask for a change in built-in Web Chat or Telegram,
          then approve the design and reviewed pull request.
        </p>

        <div class="ph-cta-row">
          <a class="ph-btn ph-btn-primary" :href="withBase('/docs/setup.html')">Get started</a>
          <a class="ph-btn ph-btn-secondary" :href="withBase('/docs/')">Read the docs</a>
          <a
            class="ph-btn ph-btn-ghost"
            href="https://github.com/anurmatov/phleet"
            target="_blank"
            rel="noreferrer"
          >
            GitHub →
          </a>
        </div>
      </div>
    </section>

    <section class="ph-section ph-delivery" aria-labelledby="delivery-heading">
      <div class="ph-container">
        <div class="ph-section-head">
          <span class="ph-eyebrow">Example delivery</span>
          <h2 id="delivery-heading" class="ph-h2">Ask for a feature, get a reviewed PR.</h2>
          <p class="ph-section-sub">An example using a connected GitHub repo and the design-to-PR workflows.</p>
        </div>
        <ol class="ph-grid-4 ph-delivery-steps" role="list">
          <li v-for="step in deliverySteps" :key="step.n" class="ph-card">
            <span class="ph-card-tag" aria-hidden="true">{{ step.n }}</span>
            <h3 class="ph-card-title">{{ step.title }}</h3>
            <p class="ph-card-body">{{ step.body }}</p>
          </li>
        </ol>

        <!-- Copyable quickstart terminal -->
        <div class="ph-terminal" role="region" aria-label="Install quickstart">
          <div class="ph-terminal-bar">
            <div class="ph-terminal-dots" aria-hidden="true">
              <span /><span /><span />
            </div>
            <span class="ph-terminal-label">quickstart — macOS &amp; Linux</span>
            <button
              type="button"
              class="ph-copy-btn"
              :class="{ copied }"
              @click="copyInstall"
              :aria-label="copied ? 'Copied install commands' : 'Copy install commands'"
            >
              <span v-if="copied">Copied ✓</span>
              <span v-else>Copy</span>
            </button>
          </div>
          <pre class="ph-terminal-code"><code><span class="ph-prompt">$</span> curl -fsSL https://raw.githubusercontent.com/anurmatov/phleet/main/install.sh | bash
<span class="ph-prompt">$</span> phleet init</code></pre>
        </div>

        <p class="ph-hero-note">
          SHA-256 verified binary (Windows binaries on
          <a href="https://github.com/anurmatov/phleet/releases" target="_blank" rel="noreferrer">GitHub Releases</a>).
          Starts core services + Web Chat and auto-opens the signed-in 3-step Setup Wizard.
        </p>
      </div>
    </section>

    <!-- Dashboard preview -->
    <section class="ph-section ph-preview-section">
      <div class="ph-container">
        <figure class="ph-window">
          <div class="ph-window-bar">
            <div class="ph-terminal-dots" aria-hidden="true">
              <span /><span /><span />
            </div>
            <span class="ph-window-url">http://localhost:3700</span>
          </div>
          <img
            :src="withBase('/media/phleet-dashboard.png')"
            alt="Phleet dashboard showing active agents, running Temporal workflows, and tasks awaiting approval"
            loading="eager"
          />
          <figcaption class="ph-caption">
            Live agent status, Temporal workflows waiting for your decision, versioned instructions, and built-in Web Chat.
          </figcaption>
        </figure>
      </div>
    </section>

    <!-- Core pillars -->
    <section class="ph-section">
      <div class="ph-container">
        <div class="ph-section-head">
          <span class="ph-eyebrow">Why Phleet</span>
          <h2 class="ph-h2">Built for operators who want ownership without glue code.</h2>
        </div>

        <div class="ph-grid-4">
          <article v-for="p in pillars" :key="p.title" class="ph-card">
            <span class="ph-card-tag">{{ p.tag }}</span>
            <h3 class="ph-card-title">{{ p.title }}</h3>
            <p class="ph-card-body">{{ p.body }}</p>
          </article>
        </div>
      </div>
    </section>

    <!-- Providers strip -->
    <section class="ph-section ph-band">
      <div class="ph-container">
        <div class="ph-section-head">
          <span class="ph-eyebrow">Providers</span>
          <h2 class="ph-h2">Mix cloud subscriptions and local models in one fleet.</h2>
          <p class="ph-section-sub">
            No host CLI installs needed — <code>phleet auth</code> runs headless login inside the
            pinned agent image and registers automatic 30-minute OAuth token refresh.
          </p>
        </div>

        <div class="ph-provider-grid">
          <div v-for="item in providers" :key="item.name" class="ph-provider">
            <div class="ph-provider-name">{{ item.name }}</div>
            <div class="ph-provider-detail">{{ item.detail }}</div>
          </div>
        </div>
      </div>
    </section>

    <!-- Architecture -->
    <section id="architecture" class="ph-section">
      <div class="ph-container">
        <div class="ph-section-head">
          <span class="ph-eyebrow">Architecture</span>
          <h2 class="ph-h2">Containers, queues, durable workflows, and isolated networks.</h2>
          <p class="ph-section-sub">
            Agents join <code>fleet-net</code> only — Qdrant, Temporal, and the secret proxy live on
            separate internal networks behind authenticated boundaries.
          </p>
        </div>

        <div class="ph-flow-grid">
          <div v-for="step in flowSteps" :key="step.n" class="ph-flow-step">
            <span class="ph-step-num">{{ step.n }}</span>
            <h3 class="ph-flow-title">{{ step.title }}</h3>
            <p class="ph-flow-body">{{ step.body }}</p>
          </div>
        </div>

        <div class="ph-diagram-frame">
          <img
            class="ph-theme-dark"
            :src="withBase('/media/phleet-architecture-dark.svg')"
            alt="Phleet architecture diagram: clients, edge control plane, RabbitMQ message bus, multi-provider agent containers, signed MCP tools, and isolated Temporal, Qdrant, and secret-proxy networks"
            loading="lazy"
          />
          <img
            class="ph-theme-light"
            :src="withBase('/media/phleet-architecture-light.svg')"
            alt="Phleet architecture diagram: clients, edge control plane, RabbitMQ message bus, multi-provider agent containers, signed MCP tools, and isolated Temporal, Qdrant, and secret-proxy networks"
            loading="lazy"
          />
        </div>

        <div class="ph-center-link">
          <a :href="withBase('/docs/architecture.html')">Explore full architecture &amp; consensus review docs →</a>
        </div>
      </div>
    </section>

    <!-- Quickstart walkthrough -->
    <section id="quickstart" class="ph-section ph-band">
      <div class="ph-container">
        <div class="ph-section-head">
          <span class="ph-eyebrow">Quickstart</span>
          <h2 class="ph-h2">From zero to your first Co-CTO in three steps.</h2>
          <p class="ph-section-sub">
            Requires Docker 24+ with Compose, ~4–8 GB RAM, and 20 GB free disk. Telegram and GitHub
            App are optional.
          </p>
        </div>

        <div class="ph-steps-3">
          <div class="ph-step-card">
            <span class="ph-step-badge">Step 1</span>
            <h3>Initialize the stack</h3>
            <pre><code>phleet init</code></pre>
            <p>After running the installer above, generates secrets in <code>~/.phleet/</code>, pulls pinned images, starts Web Chat, and opens the dashboard signed in.</p>
          </div>

          <div class="ph-step-card">
            <span class="ph-step-badge">Step 2</span>
            <h3>Connect a provider</h3>
            <pre><code>phleet auth claude
# or: codex | gemini</code></pre>
            <p>Authenticate via headless container login — or pick a local Ollama / LM Studio server directly in the browser wizard.</p>
          </div>

          <div class="ph-step-card">
            <span class="ph-step-badge">Step 3</span>
            <h3>Add optional profiles</h3>
            <pre><code>phleet enable telegram
phleet up</code></pre>
            <p>Turn on <code>telegram</code>, <code>voice</code>, <code>browser</code>, <code>secrets</code>, or <code>temporal-ui</code> whenever you need them.</p>
          </div>
        </div>

        <div class="ph-cta-banner">
          <div>
            <h3 class="ph-banner-title">Ready to run your own fleet?</h3>
            <p class="ph-banner-sub">Browse the full setup guide, security model, and release notes.</p>
          </div>
          <div class="ph-cta-row">
            <a class="ph-btn ph-btn-primary" :href="withBase('/docs/setup.html')">Setup guide</a>
            <a
              class="ph-btn ph-btn-secondary"
              href="https://github.com/anurmatov/phleet/releases"
              target="_blank"
              rel="noreferrer"
            >
              Releases
            </a>
          </div>
        </div>
      </div>
    </section>

    <!-- Footer -->
    <footer class="ph-footer">
      <div class="ph-container ph-footer-inner">
        <div class="ph-footer-brand">
          <img
            class="ph-logo-dark"
            :src="withBase('/media/phleet-logo-dark.svg')"
            alt="phleet"
            height="24"
          />
          <img
            class="ph-logo-light"
            :src="withBase('/media/phleet-logo-light.svg')"
            alt="phleet"
            height="24"
          />
          <p class="ph-footer-copy">Open-source multi-agent AI platform. Docs built directly from <code>anurmatov/phleet</code>.</p>
          <p class="ph-footer-attribution">
            Built by
            <a class="ph-built-by-link" href="https://anvarlab.com" target="_blank" rel="noopener noreferrer">
              <img class="ph-built-by-icon" :src="withBase('/media/anvarlab-mark.svg')" width="16" height="16" alt="" />
              anvarlab.com
            </a>
          </p>
        </div>

        <nav class="ph-footer-links" aria-label="Footer navigation">
          <a :href="withBase('/docs/')">Docs</a>
          <a :href="withBase('/docs/setup.html')">Setup</a>
          <a :href="withBase('/docs/architecture.html')">Architecture</a>
          <a :href="withBase('/docs/sign-in.html')">Sign-in</a>
          <a :href="withBase('/docs/changelog.html')">Changelog</a>
          <a href="https://github.com/anurmatov/phleet/releases" target="_blank" rel="noreferrer">Releases</a>
          <a href="https://github.com/anurmatov/phleet" target="_blank" rel="noreferrer">GitHub</a>
          <a :href="withBase('/support.html')">Support</a>
          <a :href="withBase('/privacy.html')">Privacy</a>
        </nav>
      </div>
    </footer>
  </div>
</template>

<style scoped>
.ph-home {
  color: var(--ph-text);
  background: var(--ph-bg);
}

.ph-container {
  max-width: 1120px;
  margin: 0 auto;
  padding: 0 24px;
}

/* ── Hero ─────────────────────────────────────────────────────────────────── */

.ph-hero {
  position: relative;
  overflow: hidden;
  padding: 72px 0 48px;
}

.ph-hero-bg {
  position: absolute;
  inset: 0;
  background-image:
    radial-gradient(60% 50% at 50% 0%, var(--ph-glow) 0%, transparent 72%),
    radial-gradient(var(--ph-dot) 1px, transparent 1px);
  background-size: 100% 100%, 28px 28px;
  pointer-events: none;
}

.ph-hero-inner {
  position: relative;
  display: flex;
  flex-direction: column;
  align-items: center;
  text-align: center;
}

.ph-pill {
  display: inline-flex;
  align-items: center;
  gap: 8px;
  padding: 6px 14px;
  margin-bottom: 24px;
  border-radius: 999px;
  border: 1px solid var(--ph-accent-line);
  background: var(--ph-accent-soft);
  color: var(--ph-accent);
  font-size: 12px;
  font-weight: 600;
  letter-spacing: 0.02em;
}

.ph-pill-dot {
  width: 7px;
  height: 7px;
  border-radius: 999px;
  background: var(--ph-accent);
}

.ph-h1 {
  max-width: 820px;
  margin: 0 0 20px;
  font-size: clamp(2.15rem, 4.8vw, 3.6rem);
  font-weight: 750;
  line-height: 1.08;
  letter-spacing: -0.035em;
  color: var(--ph-text);
}

.ph-lead {
  max-width: 660px;
  margin: 0 0 30px;
  font-size: clamp(1rem, 1.5vw, 1.15rem);
  line-height: 1.6;
  color: var(--ph-text-2);
}

.ph-cta-row {
  display: flex;
  flex-wrap: wrap;
  justify-content: center;
  gap: 12px;
  margin-bottom: 34px;
}

.ph-btn {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  height: 42px;
  padding: 0 20px;
  border-radius: 8px;
  font-size: 14px;
  font-weight: 600;
  text-decoration: none;
  transition: background 0.15s ease, border-color 0.15s ease, color 0.15s ease, transform 0.15s ease;
}

.ph-btn-primary {
  background: var(--ph-accent);
  color: var(--ph-on-accent);
}
.ph-btn-primary:hover {
  background: var(--ph-accent-strong);
  color: var(--ph-on-accent);
}

.ph-btn-secondary {
  background: var(--ph-surface);
  color: var(--ph-text);
  border: 1px solid var(--ph-border-strong);
}
.ph-btn-secondary:hover {
  background: var(--ph-surface-2);
  border-color: var(--ph-accent-line);
}

.ph-btn-ghost {
  color: var(--ph-text-2);
  border: 1px solid transparent;
}
.ph-btn-ghost:hover {
  color: var(--ph-accent);
}

/* ── Terminal quickstart box ──────────────────────────────────────────────── */

.ph-terminal {
  width: 100%;
  max-width: 780px;
  border-radius: 12px;
  border: 1px solid var(--ph-border-strong);
  background: var(--ph-surface);
  box-shadow: var(--ph-shadow-2);
  text-align: left;
  overflow: hidden;
}

.ph-terminal-bar {
  display: flex;
  align-items: center;
  gap: 12px;
  padding: 10px 14px;
  border-bottom: 1px solid var(--ph-border);
  background: var(--ph-surface-2);
}

.ph-terminal-dots {
  display: flex;
  gap: 6px;
}
.ph-terminal-dots span {
  width: 10px;
  height: 10px;
  border-radius: 999px;
  background: var(--ph-border-strong);
}

.ph-terminal-label {
  font-family: var(--vp-font-family-mono);
  font-size: 12px;
  color: var(--ph-text-3);
}

.ph-copy-btn {
  margin-left: auto;
  padding: 4px 11px;
  border-radius: 6px;
  border: 1px solid var(--ph-border-strong);
  background: var(--ph-surface);
  color: var(--ph-text-2);
  font-size: 12px;
  font-weight: 600;
  cursor: pointer;
  transition: border-color 0.15s ease, color 0.15s ease, background 0.15s ease;
}
.ph-copy-btn:hover {
  border-color: var(--ph-accent-line);
  color: var(--ph-text);
}
.ph-copy-btn.copied {
  border-color: var(--ph-accent-line);
  background: var(--ph-accent-soft);
  color: var(--ph-accent);
}

.ph-terminal-code {
  margin: 0;
  padding: 16px 20px;
  overflow-x: auto;
  font-family: var(--vp-font-family-mono);
  font-size: 13px;
  line-height: 1.7;
  color: var(--ph-text);
}

.ph-prompt {
  color: var(--ph-accent);
  user-select: none;
  margin-right: 6px;
}

.ph-hero-note {
  max-width: 640px;
  margin: 14px 0 0;
  font-size: 13px;
  line-height: 1.5;
  color: var(--ph-text-3);
}
.ph-hero-note a {
  color: var(--ph-text-2);
  text-decoration: underline;
  text-underline-offset: 2px;
}
.ph-hero-note a:hover {
  color: var(--ph-accent);
}

/* ── Sections ─────────────────────────────────────────────────────────────── */

.ph-section {
  padding: 64px 0;
}

.ph-delivery {
  padding-top: 0;
}

.ph-delivery-steps {
  list-style: none;
  padding: 0;
  margin: 0 0 32px;
}

.ph-delivery .ph-terminal,
.ph-delivery .ph-hero-note {
  margin-inline: auto;
}

.ph-delivery .ph-hero-note {
  text-align: center;
}

.ph-preview-section {
  padding-top: 12px;
  padding-bottom: 56px;
}

.ph-band {
  background: var(--ph-surface);
  border-top: 1px solid var(--ph-border);
  border-bottom: 1px solid var(--ph-border);
}

.ph-section-head {
  max-width: 680px;
  margin-bottom: 36px;
}

.ph-eyebrow {
  display: inline-block;
  margin-bottom: 10px;
  font-family: var(--vp-font-family-mono);
  font-size: 12px;
  font-weight: 600;
  letter-spacing: 0.08em;
  text-transform: uppercase;
  color: var(--ph-accent);
}

.ph-h2 {
  margin: 0 0 12px;
  font-size: clamp(1.6rem, 3vw, 2.25rem);
  font-weight: 700;
  line-height: 1.18;
  letter-spacing: -0.025em;
  color: var(--ph-text);
}

.ph-section-sub {
  margin: 0;
  font-size: 15px;
  line-height: 1.6;
  color: var(--ph-text-2);
}

.ph-section-sub code,
.ph-step-card p code,
.ph-footer-copy code {
  padding: 1px 6px;
  border-radius: 5px;
  background: var(--ph-surface-2);
  border: 1px solid var(--ph-border);
  font-family: var(--vp-font-family-mono);
  font-size: 0.88em;
}

/* ── Dashboard window preview ─────────────────────────────────────────────── */

.ph-window {
  margin: 0;
  border-radius: 14px;
  border: 1px solid var(--ph-border-strong);
  background: var(--ph-surface);
  box-shadow: var(--ph-shadow-2);
  overflow: hidden;
}

.ph-window-bar {
  display: flex;
  align-items: center;
  gap: 12px;
  padding: 10px 16px;
  border-bottom: 1px solid var(--ph-border);
  background: var(--ph-surface-2);
}

.ph-window-url {
  font-family: var(--vp-font-family-mono);
  font-size: 12px;
  color: var(--ph-text-3);
}

.ph-window img {
  display: block;
  width: 100%;
  height: auto;
}

.ph-caption {
  padding: 12px 16px;
  border-top: 1px solid var(--ph-border);
  font-size: 13px;
  color: var(--ph-text-2);
  text-align: center;
}

/* ── Pillars ──────────────────────────────────────────────────────────────── */

.ph-grid-4 {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 18px;
}

.ph-card {
  padding: 24px;
  border-radius: 12px;
  border: 1px solid var(--ph-border);
  background: var(--ph-surface);
  box-shadow: var(--ph-shadow-1);
}

.ph-card-tag {
  display: inline-block;
  margin-bottom: 12px;
  padding: 3px 9px;
  border-radius: 999px;
  background: var(--ph-accent-soft);
  color: var(--ph-accent);
  font-size: 11px;
  font-weight: 600;
  letter-spacing: 0.03em;
}

.ph-card-title {
  margin: 0 0 8px;
  font-size: 18px;
  font-weight: 680;
  letter-spacing: -0.015em;
}

.ph-card-body {
  margin: 0;
  font-size: 14.5px;
  line-height: 1.6;
  color: var(--ph-text-2);
}

/* ── Providers ────────────────────────────────────────────────────────────── */

.ph-provider-grid {
  display: grid;
  grid-template-columns: repeat(5, minmax(0, 1fr));
  gap: 14px;
}

.ph-provider {
  padding: 18px;
  border-radius: 10px;
  border: 1px solid var(--ph-border);
  background: var(--ph-bg);
}

.ph-provider-name {
  margin-bottom: 6px;
  font-size: 15px;
  font-weight: 680;
  color: var(--ph-text);
}

.ph-provider-detail {
  font-size: 13px;
  line-height: 1.5;
  color: var(--ph-text-2);
}

/* ── Flow & Architecture diagram ──────────────────────────────────────────── */

.ph-flow-grid {
  display: grid;
  grid-template-columns: repeat(5, minmax(0, 1fr));
  gap: 14px;
  margin-bottom: 28px;
}

.ph-flow-step {
  padding: 18px;
  border-radius: 10px;
  border: 1px solid var(--ph-border);
  background: var(--ph-surface);
}

.ph-step-num {
  display: inline-block;
  margin-bottom: 10px;
  font-family: var(--vp-font-family-mono);
  font-size: 12px;
  font-weight: 700;
  color: var(--ph-accent);
}

.ph-flow-title {
  margin: 0 0 6px;
  font-size: 15px;
  font-weight: 660;
}

.ph-flow-body {
  margin: 0;
  font-size: 13.5px;
  line-height: 1.55;
  color: var(--ph-text-2);
}

.ph-diagram-frame {
  border-radius: 14px;
  overflow: hidden;
  box-shadow: var(--ph-shadow-2);
}

.ph-diagram-frame img {
  width: 100%;
  height: auto;
}

.ph-center-link {
  margin-top: 20px;
  text-align: center;
}
.ph-center-link a {
  font-size: 14.5px;
  font-weight: 600;
  color: var(--ph-accent);
  text-decoration: none;
}
.ph-center-link a:hover {
  text-decoration: underline;
  text-underline-offset: 3px;
}

/* ── Quickstart steps ─────────────────────────────────────────────────────── */

.ph-steps-3 {
  display: grid;
  grid-template-columns: repeat(3, minmax(0, 1fr));
  gap: 18px;
  margin-bottom: 36px;
}

.ph-step-card {
  padding: 22px;
  border-radius: 12px;
  border: 1px solid var(--ph-border);
  background: var(--ph-bg);
  display: flex;
  flex-direction: column;
}

.ph-step-badge {
  display: inline-block;
  align-self: flex-start;
  margin-bottom: 10px;
  padding: 3px 9px;
  border-radius: 999px;
  background: var(--ph-accent-soft);
  color: var(--ph-accent);
  font-family: var(--vp-font-family-mono);
  font-size: 11px;
  font-weight: 600;
}

.ph-step-card h3 {
  margin: 0 0 12px;
  font-size: 17px;
  font-weight: 680;
}

.ph-step-card pre {
  margin: 0 0 12px;
  padding: 12px 14px;
  border-radius: 8px;
  border: 1px solid var(--ph-border);
  background: var(--ph-surface);
  overflow-x: auto;
  font-family: var(--vp-font-family-mono);
  font-size: 12.5px;
  line-height: 1.55;
  color: var(--ph-text);
}

.ph-step-card p {
  margin: 0;
  font-size: 13.5px;
  line-height: 1.55;
  color: var(--ph-text-2);
}

.ph-cta-banner {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 20px;
  padding: 26px 28px;
  border-radius: 14px;
  border: 1px solid var(--ph-accent-line);
  background: var(--ph-bg);
}

.ph-cta-banner .ph-cta-row {
  margin-bottom: 0;
}

.ph-banner-title {
  margin: 0 0 4px;
  font-size: 19px;
  font-weight: 700;
}

.ph-banner-sub {
  margin: 0;
  font-size: 14px;
  color: var(--ph-text-2);
}

/* ── Footer ───────────────────────────────────────────────────────────────── */

.ph-footer {
  padding: 40px 0;
  background: var(--ph-bg);
}

.ph-footer-inner {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: space-between;
  gap: 24px;
}

.ph-footer-brand > img {
  height: 24px;
  width: auto;
  margin-bottom: 10px;
}

.ph-footer-copy {
  margin: 0;
  font-size: 13px;
  color: var(--ph-text-3);
}

.ph-footer-attribution {
  margin: 6px 0 0;
  font-size: 12px;
  color: var(--ph-text-3);
}

.ph-footer-links {
  display: flex;
  flex-wrap: wrap;
  gap: 18px;
}

.ph-footer-links a {
  font-size: 13.5px;
  font-weight: 500;
  color: var(--ph-text-2);
  text-decoration: none;
}
.ph-footer-links a:hover {
  color: var(--ph-accent);
}

/* ── Responsive ───────────────────────────────────────────────────────────── */

@media (max-width: 960px) {
  .ph-provider-grid,
  .ph-flow-grid {
    grid-template-columns: repeat(2, minmax(0, 1fr));
  }
  .ph-steps-3 {
    grid-template-columns: 1fr;
  }
  .ph-cta-banner {
    flex-direction: column;
    align-items: flex-start;
  }
}

@media (max-width: 640px) {
  .ph-hero {
    padding: 48px 0 32px;
  }
  .ph-section {
    padding: 44px 0;
  }
  .ph-delivery {
    padding-top: 0;
  }
  .ph-grid-4,
  .ph-provider-grid,
  .ph-flow-grid {
    grid-template-columns: 1fr;
  }
}
</style>
