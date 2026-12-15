<script setup lang="ts">
import { ref } from 'vue'

const examples = ['Spending', 'Group chat', 'Coding'] as const
const active = ref<typeof examples[number]>('Spending')

const chats = {
  Spending: {
    channel: 'Web Chat',
    agent: 'Budget helper',
    prompt: 'Where did my spending change? Here are the monthly totals.',
    context: 'May → June\nGroceries $260 → $285\nDining out $90 → $60\nTransit $40 → $55',
    reply: 'June was $10 higher overall. Dining out fell by $30, which offset most of the increase in groceries and transit.',
    replies: [
      { ask: 'Show the math', answer: 'Groceries +$25, dining out −$30, transit +$15. That adds up to +$10.' },
      { ask: 'Compare totals', answer: 'May came to $390. June came to $400, about 2.6% more.' },
    ],
  },
  'Group chat': {
    channel: 'Telegram',
    agent: 'Quiz host',
    prompt: 'Give our family a riddle. Let us guess before you tell us the answer.',
    reply: 'I get smaller every time I take a bath. What am I?',
    replies: [
      { ask: 'Give us a hint', answer: 'I’m very good at making bubbles, and I’m slippery when wet.' },
      { ask: 'Is it soap?', answer: 'A bar of soap! One point for the family. Who wants to write the next one?' },
    ],
  },
}
const followUp = ref<number>()

const revised = ref(false)
const merged = ref(false)

const primary = ref<HTMLButtonElement>()

function requestChanges() {
  revised.value = true
  primary.value?.focus()
}

function approveOrRestart() {
  if (!merged.value) {
    merged.value = true
    return
  }

  revised.value = false
  merged.value = false
}
</script>

<template>
  <section id="demo" aria-labelledby="example-heading">
    <header>
      <h2 id="example-heading">Interactive examples</h2>
      <div class="choices" role="group" aria-label="Choose an example">
        <button v-for="name in examples" :key="name" type="button"
          :aria-pressed="active === name" @click="active = name; followUp = undefined">
          {{ name }}
        </button>
      </div>
    </header>

    <template v-if="active === 'Coding'">
      <ol>
        <li>
          <strong>You</strong> · Web Chat
          <p>“Let me export filtered orders as a CSV.”</p>
        </li>
        <li>
          <strong>Developer</strong> · Codex
          <p>After you approved the design, I added an export button and opened a pull request.</p>
        </li>
        <li class="finding">
          <strong>Reviewer</strong> · Gemini
          <p>83 orders match, but the CSV only has the first 25.</p>
        </li>
        <li>
          <strong>Developer</strong> · Codex
          <p>Fixed pagination. The test covers all 83 rows on four pages.</p>
        </li>
      </ol>

      <div class="decision">
        <div aria-live="polite" aria-atomic="true">
          <p v-if="revised" class="feedback">
            <strong>You</strong> · “Test an empty result too.”<br>
            <strong>Codex</strong> · Added a test for a header-only CSV.
          </p>
          <p class="checks">
            <span>✓ Review passed</span><span>✓ CI passed</span>
            <code>{{ revised ? 'a7c90ef' : '2b8df13' }}</code>
          </p>
          <p v-if="merged">Merged the commit you approved.</p>
          <p v-else-if="revised">The new commit needs your approval.</p>
          <p v-else>Waiting for your decision in Workflows.</p>
        </div>
        <div class="actions">
          <button type="button" ref="primary" class="primary" @click="approveOrRestart">
            {{ merged ? 'Replay example' : 'Approve merge' }}
          </button>
          <button v-if="!merged && !revised" type="button" @click="requestChanges">
            Request changes
          </button>
        </div>
      </div>
    </template>
    <template v-else>
      <ol>
        <li>
          <strong>You</strong> · {{ chats[active].channel }}
          <p>{{ chats[active].prompt }}</p>
          <p v-if="active === 'Spending'" class="totals">{{ chats.Spending.context }}</p>
        </li>
        <li>
          <strong>{{ chats[active].agent }}</strong>
          <p>{{ chats[active].reply }}</p>
        </li>
      </ol>
      <div class="decision">
        <div aria-live="polite" aria-atomic="true">
          <p v-if="followUp === undefined">Try a follow-up</p>
          <p v-else>
            <strong>You</strong> · {{ chats[active].replies[followUp].ask }}<br>
            <strong>{{ chats[active].agent }}</strong> · {{ chats[active].replies[followUp].answer }}
          </p>
        </div>
        <div class="actions">
          <button v-for="(reply, index) in chats[active].replies" :key="reply.ask"
            type="button" :aria-pressed="followUp === index"
            @click="followUp = followUp === index ? undefined : index">
            {{ reply.ask }}
          </button>
        </div>
      </div>
    </template>
  </section>
</template>

<style scoped>
section {
  scroll-margin-top: 84px;
  background: var(--ph-surface);
  border: 1px solid var(--ph-border-strong);
  border-radius: 16px;
  box-shadow: var(--ph-shadow-2);
  font-size: 14px;
  line-height: 1.45;
  overflow: hidden;
}
.choices, .checks, .actions {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 10px;
}
header {
  padding: 15px 22px;
  border-bottom: 1px solid var(--ph-border);
  font-weight: 600;
}
.choices { margin-top: 12px; }
.choices button { flex: 1; padding-inline: 6px; }
.totals {
  white-space: pre-line;
  font: 13px/1.6 var(--vp-font-family-mono);
  padding: 12px;
  border-radius: 8px;
  background: var(--ph-surface-2);
}
.checks span {
  color: var(--ph-accent);
}
code {
  margin-left: auto;
  font: 12px var(--vp-font-family-mono);
  color: var(--ph-text-2);
}
ol {
  margin: 22px 24px;
  padding: 0;
  list-style: none;
}
li {
  position: relative;
  padding: 0 0 16px 24px;
  font-size: 13px;
  color: var(--ph-text-2);
}
li:last-child { padding-bottom: 0; }
li:not(:last-child)::before {
  content: '';
  position: absolute;
  top: 9px;
  bottom: -8px;
  left: 4px;
  border-left: 1px solid var(--ph-border-strong);
}
li::after {
  content: '';
  position: absolute;
  top: 4px;
  left: 0;
  width: 9px;
  height: 9px;
  border-radius: 50%;
  background: var(--ph-accent);
  box-shadow: 0 0 0 4px var(--ph-surface);
}
li:first-child::after { background: var(--ph-text-2); }
.finding::after { background: #e39b36; }
li p {
  margin: 3px 0 0;
  font-size: 14px;
  color: var(--ph-text);
}
.decision {
  background: var(--ph-surface-2);
  border-top: 1px solid var(--ph-border);
  padding: 18px 24px 22px;
}
.checks {
  font-size: 13px;
  font-weight: 600;
  margin-bottom: 6px;
}
.feedback { margin-bottom: 14px; }
.actions { margin-top: 14px; }
button {
  min-height: 44px;
  padding: 9px 14px;
  border: 1px solid var(--ph-border-strong);
  border-radius: 7px;
  font-size: 13px;
  font-weight: 600;
  background: var(--ph-surface);
}
button:hover { border-color: var(--ph-accent); }
.primary, button[aria-pressed="true"] {
  background: var(--ph-accent-soft);
  border-color: var(--ph-accent-line);
  color: var(--ph-accent);
}
@media (max-width: 480px) {
  header, .decision { padding: 16px; }
  .choices { gap: 5px; }
  ol { margin: 18px 16px; }
  button { flex: 1; padding-inline: 6px; }
}
</style>
