<script setup lang="ts">
import { ref } from 'vue'
import { withBase } from 'vitepress'

const budgets = [600, 750]
const budget = ref(budgets[0])
</script>

<template>
  <div class="trip">
    <div class="request">
      <p>“Plan a weekend for six. We’d prefer the lakeside cabin if it fits our budget.”</p>
      <div role="group" aria-label="Trip budget">
        <button v-for="amount in budgets" :key="amount" type="button"
          :aria-pressed="budget === amount" @click="budget = amount">${{ amount }}</button>
      </div>
    </div>
    <ol>
      <li>
        <h3>Researcher</h3>
        <p>Both cabins sleep six. The forest cabin costs $360 for two nights and the lakeside cabin costs $490.</p>
      </li>
      <li>
        <h3>Budget helper</h3>
        <p>Allow $120 for food and $60 for fuel. That brings the forest trip to $540 and the lakeside trip to $670.</p>
      </li>
      <li aria-live="polite" aria-atomic="true">
        <h3>Trip planner</h3>
        <p v-if="budget < 670">Pick the forest cabin and hike on Saturday. At $90 per person, you’ll have ${{ budget - 540 }} left.</p>
        <p v-else>Pick the lakeside cabin and swim on Saturday. The group has ${{ budget - 670 }} left after food and fuel.</p>
      </li>
    </ol>
    <a :href="withBase('/docs/architecture.html#how-a-task-flows')">See how agents exchange tasks →</a>
  </div>
</template>

<style scoped>
.trip {
  padding: clamp(18px, 4vw, 36px);
  background: var(--ph-surface);
  border-radius: 16px;
  border: 1px solid var(--ph-border-strong);
}
.request, .request div { display: flex; align-items: center; gap: 12px; }
.request { justify-content: space-between; flex-wrap: wrap; }
.request p { max-width: 590px; font-weight: 600; font-size: 19px; line-height: 1.5; }
button {
  padding: 0 18px;
  min-height: 44px;
  border: 1px solid var(--ph-border-strong);
  border-radius: 8px;
  font-weight: 600;
}
button:hover { border-color: var(--ph-accent); }
button[aria-pressed="true"] { background: var(--ph-accent); color: var(--ph-on-accent); }
ol {
  display: grid;
  grid-template-columns: repeat(3, minmax(0, 1fr));
  margin: 26px 0;
  padding: 0;
  list-style: none;
  gap: 40px;
}
li {
  position: relative;
  padding: 18px;
  border: 1px solid var(--ph-border);
  background: var(--ph-bg);
  border-radius: 12px;
}
li:last-child { background: var(--ph-accent-soft); border-color: var(--ph-accent-line); }
li + li::before {
  content: '→';
  position: absolute;
  top: 50%;
  left: -21px;
  transform: translate(-50%, -50%);
  color: var(--ph-accent);
  font-size: 22px;
}
h3 { font-weight: 650; margin-bottom: 8px; }
li p { font-size: 15px; color: var(--ph-text-2); line-height: 1.55; }
a { font-size: 14px; font-weight: 600; color: var(--ph-accent); }
a:hover { text-decoration: underline; }
@media (max-width: 900px) {
  ol { grid-template-columns: 1fr; }
  li + li::before { content: '↓'; top: -21px; left: 50%; }
}
</style>
