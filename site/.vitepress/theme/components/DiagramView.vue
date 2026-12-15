<script setup lang="ts">
import { ref } from 'vue'
import { useData, withBase } from 'vitepress'

defineProps<{ dark: string, light: string, alt: string }>()
const { isDark } = useData()
const dialog = ref<HTMLDialogElement>()
const zoom = ref(100)
const viewport = ref<HTMLDivElement>()

function open() {
  dialog.value?.showModal()
  viewport.value?.scrollTo(0, 0)
  const width = dialog.value?.clientWidth || 720
  // Open at a legible size even on phones. The viewport scrolls in both directions.
  zoom.value = Math.max(100, Math.ceil(720 / width * 100))
}
</script>

<template>
  <div class="diagram">
    <button type="button" class="preview" aria-haspopup="dialog" @click="open">
      <img class="ph-theme-dark" :src="withBase(dark)" :alt="alt" loading="lazy">
      <img class="ph-theme-light" :src="withBase(light)" :alt="alt" loading="lazy">
      <span>Expand diagram ↗</span>
    </button>
    <dialog ref="dialog" aria-label="Expanded diagram" @click.self="dialog?.close()">
      <div class="controls">
        <button type="button" aria-label="Zoom out" :disabled="zoom <= 50" @click="zoom = Math.max(50, zoom - 25)">−</button>
        <button type="button" aria-label="Fit to width" @click="zoom = 100">Fit</button>
        <button type="button" aria-label="Zoom in" :disabled="zoom >= 400" @click="zoom = Math.min(400, zoom + 25)">+</button>
        <output>{{ zoom }}%</output>
        <button type="button" autofocus @click="dialog?.close()">Close</button>
      </div>
      <div ref="viewport" class="viewport" tabindex="0" role="region" aria-label="Scrollable diagram">
        <img :style="{ width: zoom + '%' }" :src="withBase(isDark ? dark : light)" :alt="alt">
      </div>
    </dialog>
  </div>
</template>

<style scoped>
.diagram { margin: 24px 0; }
.preview { display: block; width: 100%; cursor: zoom-in; }
.preview img { width: 100%; }
.preview span { display: block; padding: 8px; color: var(--ph-accent); font-weight: 600; font-size: 14px; }
.preview:hover span { text-decoration: underline; }
:global(html:has(.diagram dialog[open])) { overflow: hidden; }
dialog {
  width: min(96vw, 1200px);
  max-width: none;
  max-height: 94dvh;
  margin: auto;
  padding: 0;
  background: var(--ph-bg);
  border: 1px solid var(--ph-border-strong);
  border-radius: 14px;
  color: var(--ph-text);
}
dialog::backdrop { background: rgb(0 0 0 / 72%); }
.controls {
  display: flex;
  gap: 4px;
  align-items: center;
  padding: 6px;
  background: var(--ph-surface);
  border-bottom: 1px solid var(--ph-border);
  font-size: 14px;
}
.controls button {
  min-width: 44px;
  min-height: 44px;
  padding: 0 8px;
  border-radius: 8px;
  background: var(--ph-surface-2);
  font-weight: 600;
}
.controls button:disabled { opacity: .45; }
.controls button:hover:not(:disabled) { background: var(--ph-accent-soft); }
.controls button:last-child { margin-left: auto; }
output { margin-left: 4px; }
.viewport { overflow: auto; max-height: calc(94dvh - 60px); overscroll-behavior: contain; }
.viewport img { max-width: none; display: block; height: auto; margin: 0 auto; }
</style>
