<script setup lang="ts">
// Shows the generated interactive diagram on the page, under a toggle, and offers it in a new tab.
// Why a component and not a markdown link: the diagrams are static files outside the VitePress route table, and VitePress's client
// router tries to open an internal link as a page, which shows a not-found page. An iframe and a target="_blank" link are not routed.
// withBase puts the site's base path (/sinew/ on GitHub Pages) in front, which a raw href in markdown would not get.
import { computed } from 'vue'
import { withBase } from 'vitepress'

const props = defineProps<{ name: string; height?: number }>()
const url = computed(() => withBase(`/diagrams/${props.name}.html`))
</script>

<template>
  <details class="diagram-interactive">
    <summary>Open the interactive version</summary>
    <iframe :src="url" :height="height ?? 640" loading="lazy" title="Interactive diagram" />
    <p><a :href="url" target="_blank" rel="noopener">Open the interactive version in a new tab</a></p>
  </details>
</template>

<style scoped>
.diagram-interactive { margin: 1rem 0; }
.diagram-interactive summary { cursor: pointer; font-weight: 600; }
.diagram-interactive iframe { width: 100%; border: 1px solid var(--vp-c-divider); border-radius: 8px; margin-top: 0.75rem; }
</style>
