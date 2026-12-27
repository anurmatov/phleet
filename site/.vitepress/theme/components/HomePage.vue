<script setup lang="ts">
import { ref } from 'vue'
import { withBase } from 'vitepress'
import TripWorkflow from './TripWorkflow.vue'
import AgentExamples from './AgentExamples.vue'

const installSnippet =
  'curl -fsSL https://raw.githubusercontent.com/anurmatov/phleet/main/install.sh | bash\nphleet init'

const playingIntro = ref(false)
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
</script>

<template>
  <div class="ph-home">
    <!-- Hero -->
    <section class="ph-hero">
      <div class="ph-hero-bg" aria-hidden="true" />
      <div class="ph-container ph-hero-inner">
        <div class="ph-intro">
          <span class="ph-eyebrow">Open source · Self-hosted AI agents</span>
          <h1 class="ph-h1">Run your own <span>team of AI agents.</span></h1>
          <p class="ph-lead">
            Give each agent a role, a personality, and tools. Compare spending in Web Chat,
            host a quiz in your family’s Telegram group, or ask two agents to write and review code together.
          </p>
          <p class="ph-lead">
            Run Phleet in Docker with your existing Claude, Codex, or Gemini subscription.
            You can also use local models through Ollama or LM Studio.
          </p>
          <div class="ph-cta-row">
            <a class="ph-btn ph-btn-primary" href="#quickstart">Get started</a>
            <a class="ph-btn ph-btn-secondary" href="#demo">Try the examples</a>
          </div>
          <a class="ph-text-link" :href="withBase('/docs/agents.html#give-an-agent-a-role')">Give an agent a role →</a>
          <a class="ph-text-link ph-intro-video-link" href="#video">Watch 80s intro →</a>
        </div>
        <AgentExamples />
      </div>
    </section>

    <section id="video" class="ph-section">
      <div class="ph-container">
        <div class="ph-video">
          <div class="ph-section-head">
            <h2 class="ph-h2">Watch the 80-second Phleet intro.</h2>
          </div>
          <div class="ph-video-frame">
            <iframe
              v-if="playingIntro"
              src="https://www.youtube-nocookie.com/embed/hH6Pya5ltv4?autoplay=1&amp;rel=0"
              title="80-second Phleet intro video"
              allow="autoplay; encrypted-media; picture-in-picture"
              allowfullscreen
              referrerpolicy="strict-origin-when-cross-origin"
            />
            <button
              v-else
              class="ph-video-play"
              type="button"
              aria-label="Play 80-second Phleet intro video"
              @click="playingIntro = true"
            >
              <img :src="withBase('/phleet-intro-poster.jpg')" width="1920" height="1080" alt="" loading="lazy" />
              <span aria-hidden="true">▶</span>
            </button>
          </div>
          <div class="ph-center-link">
            <a href="https://youtu.be/hH6Pya5ltv4" target="_blank" rel="noopener noreferrer">Watch on YouTube ↗</a>
          </div>
        </div>
      </div>
    </section>

    <section id="quickstart" class="ph-section ph-band">
      <div class="ph-container">
        <div class="ph-section-head">
          <span class="ph-eyebrow">Quickstart</span>
          <h2 class="ph-h2">Start with one agent in Web Chat.</h2>
          <p class="ph-section-sub">
            You’ll need Docker with Compose v2, about 4–8 GB of RAM and 20 GB of disk space.
            GitHub and Telegram are optional for your first chat.
          </p>
        </div>

        <!-- Copyable quickstart terminal -->
        <div class="ph-terminal" role="region" aria-label="Install quickstart">
          <div class="ph-terminal-bar">
            <div class="ph-terminal-dots" aria-hidden="true">
              <span /><span /><span />
            </div>
            <span class="ph-terminal-label">macOS &amp; Linux</span>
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

        <div class="ph-steps-3">
          <div class="ph-step-card">
            <h3>1. Open the dashboard</h3>
            <p><code>phleet init</code> starts the services and opens the setup wizard.
              Run <code>phleet open</code> to get back to it.</p>
          </div>
          <div class="ph-step-card">
            <h3>2. Connect a model</h3>
            <p>Run <code>phleet auth claude</code> in your terminal, substituting <code>codex</code>
              or <code>gemini</code> as needed. For a local model, select your server in the wizard.</p>
          </div>
          <div class="ph-step-card">
            <h3>3. Launch your Co-CTO</h3>
            <p>Skip integrations and launch your lead agent. Try asking in Web Chat,
              “Host a family quiz. Ask one riddle at a time and let us guess.”</p>
          </div>
        </div>

        <div class="ph-cta-row">
          <a class="ph-btn ph-btn-primary" :href="withBase('/docs/setup.html')">Full setup guide</a>
          <a class="ph-btn ph-btn-secondary" :href="withBase('/docs/providers/')">Compare providers</a>
        </div>
      </div>
    </section>

    <section id="architecture" class="ph-section">
      <div class="ph-container">
        <div class="ph-section-head">
          <span class="ph-eyebrow">Meet your fleet</span>
          <h2 class="ph-h2">A different role for each agent.</h2>
          <p class="ph-section-sub">
            Talk to any chat-enabled agent directly. Choose its instructions and model, then
            grant the tools it needs. Here’s one way to set up four agents.
          </p>
        </div>

        <div class="ph-diagram-frame">
          <picture v-for="mode in ['dark', 'light']" :key="mode" :class="'ph-theme-' + mode">
            <source media="(max-width: 680px)" width="360" height="546" :srcset="withBase('/media/phleet-roles-mobile-' + mode + '.svg')">
            <img
              width="960" height="410"
              :src="withBase('/media/phleet-roles-' + mode + '.svg')"
              alt="Reach a budget helper, quiz host, researcher or developer by Web Chat, Telegram or iOS. You choose each agent’s tools, memory and schedules."
              loading="lazy"
            />
          </picture>
        </div>

        <div class="ph-center-link">
          <a :href="withBase('/docs/architecture.html')">Explore the system architecture →</a>
        </div>

        <div id="collaboration" class="ph-section-head">
          <span class="ph-eyebrow">Interactive example</span>
          <h2 class="ph-h2">One trip, three agents.</h2>
          <p class="ph-section-sub">
            Each agent builds on the previous result. Change the group budget to see how the
            plan changes. The sample prices are fictional.
          </p>
        </div>
        <TripWorkflow />
      </div>
    </section>

    <!-- Dashboard preview -->
    <section class="ph-section ph-band">
      <div class="ph-container">
        <div class="ph-section-head">
          <span class="ph-eyebrow">Dashboard</span>
          <h2 class="ph-h2">Manage your agents in one place.</h2>
          <p class="ph-section-sub">
            Start a conversation with an agent, change its instructions, or schedule a recurring task.
            When agents work together, follow their progress and make decisions in Workflows.
          </p>
        </div>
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
            loading="lazy"
          />
        </figure>
        <div class="ph-center-link">
          <a :href="withBase('/docs/first-workflow.html')">Walk through a coding workflow →</a>
          <a href="https://youtu.be/DIx7Y3GfmGc">Watch a real PR · 5 min →</a>
        </div>
      </div>
    </section>

    <section class="ph-section">
      <div class="ph-container">
        <div class="ph-section-head">
          <span class="ph-eyebrow">Providers</span>
          <h2 class="ph-h2">Choose a model for each job.</h2>
          <p class="ph-section-sub">
            Use a local model for your budget helper and a cloud model for your quiz host,
            or run several agents on the same provider. Cloud agents send prompts and context to their provider.
          </p>
        </div>
        <div class="ph-models">
          <div>
            <h3>Use a subscription</h3>
            <p class="ph-section-sub">
              <code>phleet auth</code> runs the provider CLI in a temporary container.
              Sign in with OAuth and Phleet schedules a refresh every 30 minutes.
              Your plan’s limits still apply.
            </p>
            <a class="ph-text-link" :href="withBase('/docs/providers/')">Sign-in and quotas →</a>
          </div>
          <div>
            <h3>Run inference locally</h3>
            <p class="ph-section-sub">
              Connect Ollama or LM Studio to a Codex agent, or use an Anthropic-compatible
              server with a Claude agent. Mix local and cloud agents on the same task.
            </p>
            <a class="ph-text-link" :href="withBase('/docs/providers/local-models.html')">Local model setup →</a>
          </div>
        </div>
      </div>
    </section>

    <section id="mobile" class="ph-section ph-band">
      <div class="ph-container">
        <div class="ph-section-head">
          <span class="ph-eyebrow">iOS app</span>
          <h2 class="ph-h2">Phleet Console for iOS.</h2>
          <p class="ph-section-sub">
            Your phone talks straight to your own Phleet server — no Phleet account and no cloud server in between.
            Reach it from outside your home network with Tailscale (stays 100% private on your tailnet) or a Cloudflare Tunnel (works on any phone with no VPN), with zero open router ports; try the built-in demo before connecting.
          </p>
        </div>
        <div class="ph-cta-row">
          <a
            class="ph-btn ph-btn-primary"
            href="https://apps.apple.com/app/phleet-console/id6812988884"
            target="_blank"
            rel="noopener noreferrer"
          >Download on the App Store</a>
          <a class="ph-btn ph-btn-secondary" :href="withBase('/docs/phone-setup-code.html')">Phone setup guide</a>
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
  padding: 56px 0;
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
  display: grid;
  grid-template-columns: 1fr 1fr;
  gap: clamp(36px, 6vw, 82px);
  align-items: center;
}

.ph-intro .ph-eyebrow { margin-bottom: 22px; }

.ph-h1 {
  margin: 0 0 24px;
  font-size: clamp(2.8rem, 5.1vw, 4.15rem);
  font-weight: 750;
  line-height: 1.04;
  letter-spacing: -0.045em;
}

.ph-h1 span { display: block; text-wrap: balance; color: var(--ph-accent); }

.ph-lead {
  margin: 0 0 16px;
  font-size: clamp(1rem, 1.45vw, 1.125rem);
  line-height: 1.55;
  color: var(--ph-text-2);
}

.ph-cta-row {
  display: flex;
  flex-wrap: wrap;
  gap: 12px;
}

.ph-intro .ph-cta-row { margin-top: 28px; }

.ph-text-link {
  display: inline-block;
  margin-top: 18px;
  font-size: 14px;
  font-weight: 600;
  color: var(--ph-accent);
}

.ph-text-link:hover { text-decoration: underline; }

.ph-btn {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  gap: 8px;
  height: 44px;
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

/* ── Terminal quickstart box ──────────────────────────────────────────────── */

.ph-terminal {
  width: 100%;
  margin-bottom: 28px;
  border-radius: 12px;
  border: 1px solid var(--ph-border-strong);
  background: var(--ph-surface);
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

/* ── Sections ─────────────────────────────────────────────────────────────── */

.ph-section {
  padding: 64px 0;
}

#quickstart, #mobile { scroll-margin-top: var(--vp-nav-height); }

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

.ph-models {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 36px;
}

.ph-models h3, .ph-step-card h3 {
  margin-bottom: 10px;
  font-size: 18px;
  font-weight: 650;
}

#collaboration { margin-top: 64px; scroll-margin-top: 90px; }

.ph-diagram-frame {
  border-radius: 14px;
  overflow: hidden;
  box-shadow: var(--ph-shadow-2);
}

.ph-diagram-frame img {
  display: block;
  width: 100%;
  height: auto;
}

.ph-center-link {
  display: flex;
  flex-wrap: wrap;
  justify-content: center;
  gap: 10px 24px;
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

.ph-step-card p {
  margin: 0;
  font-size: 13.5px;
  line-height: 1.55;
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
  .ph-hero-inner, .ph-steps-3 {
    grid-template-columns: minmax(0, 1fr);
  }
  .ph-container { max-width: 700px; }
  .ph-hero { padding: 44px 0; }
}

@media (max-width: 640px) {
  .ph-section { padding: 44px 0; }
  .ph-models { grid-template-columns: 1fr; }
  .ph-container { padding: 0 18px; }
  .ph-btn { padding: 0 12px; }
  .ph-cta-row { gap: 8px; }
  .ph-hero { padding: 34px 0; }
  .ph-h1 { font-size: clamp(2.25rem, 10.4vw, 3rem); }
}
@media (max-width: 374px) {
  .ph-eyebrow { font-size: 11px; letter-spacing: 0.04em; }
  .ph-btn { flex: 1 0 100%; }
}
</style>
