<script setup lang="ts">
import { ref } from 'vue'
import { withBase } from 'vitepress'

const installSnippet =
  'curl -fsSL https://raw.githubusercontent.com/anurmatov/phleet/main/install.sh | bash\nphleet init'

const views = [
  { id: 'office', label: '3D Office', caption: 'Walk past glass bays to see who’s working and who’s waiting for you.' },
  { id: 'agents', label: 'Agents', caption: 'Check tasks, queues and provider limits across your fleet.' },
  { id: 'activity', label: 'Live activity', caption: 'Follow each tool call as your agents work together.' },
  { id: 'desk', label: 'At the desk', caption: 'Inspect a glowing monitor to open Activity, Chat or Logs without leaving the office.' },
  { id: 'board', label: 'Workflows', caption: 'Spot a pending review on the wall board and open the workflow to decide.' },
  { id: 'servers', label: 'Server Room', caption: 'Inspect a server blade to check health, read logs or restart a service.' },
  { id: 'lounge', label: 'Coffee Lounge', caption: 'When a task finishes, the agent walks back to the Coffee Lounge.' },
  { id: 'nap', label: 'Off duty', caption: 'A quick espresso or a long nap? Look around the lounge to see how long each agent has been idle.' },
]
const selected = ref(views[0])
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
          <span class="ph-eyebrow">Open source · Self-hosted · MIT</span>
          <h1 class="ph-h1">Talk to one lead agent. <span>Your fleet handles the rest.</span></h1>
          <p class="ph-lead">
            Self-host persistent AI agents. Mix local models (Ollama, LM Studio, MLX) with Claude, Codex or Gemini subscriptions.
            Approve decisions in Web Chat or on iOS.
          </p>
          <div class="ph-cta-row">
            <a class="ph-btn ph-btn-primary" href="#quickstart">Get started</a>
            <a class="ph-btn ph-btn-secondary" href="#mobile">App Store</a>
            <a class="ph-btn" href="https://github.com/anurmatov/phleet">GitHub ↗</a>
          </div>
        </div>
        <div id="video">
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
              <img :src="withBase('/phleet-intro-poster.jpg')" width="1920" height="1080" alt="" />
              <span aria-hidden="true">▶</span>
            </button>
          </div>
          <div class="ph-center-link">
            <a href="https://youtu.be/hH6Pya5ltv4" target="_blank" rel="noopener noreferrer">Watch on YouTube ↗</a>
          </div>
        </div>
      </div>
    </section>

    <section id="architecture" class="ph-section ph-band" aria-label="How Phleet works">
      <div class="ph-container ph-pillars">
        <article>
          <h2>One lead agent, zero babysitting</h2>
          <p>Tell your lead what you need. It delegates to specialists, each in its own Docker container with scoped tools, persistent memory and schedules.</p>
          <a :href="withBase('/docs/agents.html#give-an-agent-a-role')">Give an agent a role →</a>
        </article>
        <article>
          <h2>Durable workflows &amp; approval gates</h2>
          <p>Temporal keeps work moving across restarts. Set approval gates so your team pauses when you need to review a plan or approve a merge.</p>
          <a :href="withBase('/docs/workflows.html')">Explore workflows →</a>
        </article>
        <article>
          <h2>Your hardware, any model</h2>
          <p>Keep private work on your Mac with MLX. Give another agent a cloud model for code review. Switch providers without rebuilding your team.</p>
          <a :href="withBase('/docs/providers/local-models.html')">Set up local models →</a>
        </article>
      </div>
    </section>

    <section id="dashboard" class="ph-section">
      <div class="ph-container">
        <div class="ph-section-head">
          <span class="ph-eyebrow">See it live</span>
          <h2 class="ph-h2">One dashboard. A walkable 3D office.</h2>
        </div>
        <div class="ph-views" role="group" aria-label="Dashboard screenshots">
          <button v-for="view in views" :key="view.id" type="button"
            :aria-pressed="selected.id === view.id" @click="selected = view">{{ view.label }}</button>
        </div>
        <figure class="ph-window">
          <a :href="withBase('/media/home/' + selected.id + '.jpg')" target="_blank" rel="noopener noreferrer">
            <img :src="withBase('/media/home/' + selected.id + '.jpg')" width="2560" height="1600"
              :alt="'Open full-size screenshot: ' + selected.label" loading="lazy" />
          </a>
          <figcaption aria-live="polite">{{ selected.caption }}</figcaption>
        </figure>
        <div class="ph-center-link">
          <a :href="withBase('/docs/first-workflow.html')">Walk through a coding workflow →</a>
        </div>
      </div>
    </section>

    <section id="mobile" class="ph-section ph-band">
      <div class="ph-container ph-mobile">
        <div>
          <span class="ph-eyebrow">Live on the App Store</span>
          <h2 class="ph-h2">Phleet Console for iOS</h2>
          <p class="ph-lead">Chat with your lead, dictate a message or attach a file. At an approval gate, review the change, choose a response and tap to confirm.</p>
          <p class="ph-section-sub">
            Scan the dashboard QR code to pair over Tailscale HTTPS or a Cloudflare Tunnel with zero open router ports.
            No server yet? Try the built-in demo.
          </p>
          <div class="ph-cta-row">
            <a class="ph-btn ph-btn-primary" href="https://apps.apple.com/app/phleet-console/id6812988884"
              target="_blank" rel="noopener noreferrer">Download on the App Store</a>
            <a class="ph-btn ph-btn-secondary" :href="withBase('/docs/phone-setup-code.html')">Phone setup guide</a>
          </div>
        </div>
        <div class="ph-phones">
          <a :href="withBase('/media/home/ios-chat.webp')" target="_blank" rel="noopener noreferrer">
            <img :src="withBase('/media/home/ios-chat.webp')" width="1016" height="2160" loading="lazy"
              alt="Chat with an attachment button and a release review waiting for merge approval" />
          </a>
          <a :href="withBase('/media/home/ios-setup.webp')" target="_blank" rel="noopener noreferrer">
            <img :src="withBase('/media/home/ios-setup.webp')" width="1016" height="2160" loading="lazy"
              alt="Phleet Console setup with Scan setup code and Preview demo" />
          </a>
        </div>
      </div>
    </section>

    <section id="quickstart" class="ph-section">
      <div class="ph-container">
        <div class="ph-section-head">
          <span class="ph-eyebrow">Quickstart</span>
          <h2 class="ph-h2">Start your fleet in two commands.</h2>
          <p class="ph-section-sub">
            On Linux or macOS with Docker Compose installed, <code>phleet init</code> opens the setup wizard.
            <a :href="withBase('/docs/setup.html')">Full setup guide →</a>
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

        <div class="ph-providers">
          <a :href="withBase('/docs/providers/')">Providers →</a>
          <span><b>Local</b> Ollama, LM Studio, MLX</span>
          <span><b>Cloud</b> Claude, Codex, Gemini</span>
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
          <a href="https://x.com/phleetorg" target="_blank" rel="noopener noreferrer">X</a>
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
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: clamp(36px, 6vw, 82px);
  align-items: center;
}

.ph-intro .ph-eyebrow { margin-bottom: 22px; }

.ph-h1 {
  margin: 0 0 24px;
  font-size: clamp(2.8rem, 5.1vw, 4.15rem);
  font-weight: 750;
  line-height: 1.04;
  text-wrap: balance;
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

.ph-intro .ph-cta-row, .ph-mobile .ph-cta-row { margin-top: 28px; }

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
  white-space: pre-wrap;
  overflow-wrap: anywhere;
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

.ph-section[id], #video { scroll-margin-top: var(--vp-nav-height); }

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
  text-wrap: balance;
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

.ph-views, .ph-providers {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
}

.ph-views { margin-bottom: 16px; }
.ph-views button {
  padding: 8px 14px;
  font-size: 14px;
  font-weight: 600;
  border: 1px solid var(--ph-border-strong);
  border-radius: 24px;
}

.ph-views button:hover, .ph-views button[aria-pressed="true"] {
  color: var(--ph-accent);
  background: var(--ph-accent-soft);
  border-color: var(--ph-accent-line);
}

.ph-window img {
  display: block;
  width: 100%;
  height: auto;
  cursor: zoom-in;
}

.ph-window figcaption {
  padding: 16px;
  text-align: center;
  color: var(--ph-text-2);
}

.ph-mobile, .ph-phones {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  align-items: center;
  gap: 48px;
}

.ph-phones { gap: 18px; }
.ph-phones img {
  display: block;
  width: 100%;
  height: auto;
  cursor: zoom-in;
  filter: drop-shadow(0 10px 14px rgb(0 0 0 / 18%));
}

.ph-providers {
  gap: 10px 28px;
  font-size: 15px;
  color: var(--ph-text-2);
}
.ph-providers b { margin-right: 6px; color: var(--ph-text); }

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

.ph-pillars {
  display: grid;
  grid-template-columns: repeat(3, minmax(0, 1fr));
  gap: 18px;
}

.ph-pillars article {
  display: flex;
  flex-direction: column;
  padding: 26px;
  border: 1px solid var(--ph-border-strong);
  border-radius: 14px;
  background: var(--ph-bg);
}

.ph-pillars h2 {
  font-size: 23px;
  font-weight: 700;
  line-height: 1.2;
  letter-spacing: -0.025em;
  text-wrap: balance;
}

.ph-pillars p {
  flex: 1;
  margin: 14px 0 20px;
  font-size: 15px;
  line-height: 1.55;
  color: var(--ph-text-2);
}

.ph-pillars a, .ph-section-sub a, .ph-providers a {
  color: var(--ph-accent);
  font-size: 14px;
  font-weight: 600;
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
  .ph-hero-inner, .ph-pillars, .ph-mobile {
    grid-template-columns: minmax(0, 1fr);
  }
  .ph-container { max-width: 700px; }
  .ph-hero { padding: 44px 0; }
}

@media (max-width: 640px) {
  .ph-section { padding: 44px 0; }
  .ph-views button { padding: 8px 10px; font-size: 13px; }
  .ph-mobile { gap: 24px; }
  .ph-providers { flex-direction: column; }
  .ph-phones { gap: 10px; }
  .ph-container { padding: 0 18px; }
  .ph-btn { padding: 0 12px; }
  .ph-cta-row { gap: 8px; }
  .ph-hero { padding: 28px 0; }
  .ph-hero-inner { gap: 20px; }
  .ph-h1 { font-size: clamp(2.25rem, 10.4vw, 3rem); }
}
@media (max-width: 374px) {
  .ph-eyebrow { font-size: 11px; letter-spacing: 0.04em; }
  .ph-btn { flex: 1 0 100%; }
  .ph-intro .ph-btn { flex: 0 0 auto; }
}
</style>
