import DefaultTheme from 'vitepress/theme'
import type { Theme } from 'vitepress'
import DiagramInteractive from './DiagramInteractive.vue'
import './custom.css'

// Default theme with Sinew colours and layout tweaks, plus one small component for the interactive diagrams.
export default {
  extends: DefaultTheme,
  enhanceApp({ app }) {
    app.component('DiagramInteractive', DiagramInteractive)
  }
} satisfies Theme
