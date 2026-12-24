import { defineConfig } from 'vite'
import { sereinNotices } from '@serein/ui/notices'
import { build, release } from './tools/version.mjs'

export default defineConfig({
  base: './',
  resolve: { dedupe: ['react', 'react-dom'] },
  define: {
    'import.meta.env.WINFLUX_LABEL': JSON.stringify('构建号 ' + build),
    'import.meta.env.WINFLUX_RELEASE': JSON.stringify('Winflux ' + release),
  },
  plugins: [sereinNotices(), {
    name: 'local-dev-websocket',
    apply: 'serve',
    transformIndexHtml: html => html.replace("connect-src 'none'", "connect-src 'self' ws://127.0.0.1:*"),
  }],
  build: {
    license: { fileName: 'THIRD-PARTY.md' },
    target: 'chrome140',
    assetsInlineLimit: 0,
    rollupOptions: {
      onwarn(warning, report) {
        // Astryx and Motion mark React client components in this client-only UI.
        if (warning.code === 'MODULE_LEVEL_DIRECTIVE' && warning.message.includes('use client')) return
        report(warning)
      },
      output: {
        manualChunks(id) {
          if (!id.includes('/node_modules/')) return
          id = '/' + id.split('/node_modules/').at(-1)
          if (id.includes('/@astryxdesign/')) {
            if (id.includes('/Table/')) return
            if (/\/(theme|i18n|locales|gestures|motion|keyboard|utils|icons)\//.test(id)) return 'astryx-base'
          }
          if (id.includes('/react-dom/') || id.includes('/react/') || id.includes('/scheduler/')) return 'react'
          if (id.includes('/motion-') || id.includes('/framer-motion/')) return 'motion'
        },
      },
    },
  },
})
