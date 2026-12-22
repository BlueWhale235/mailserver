import { defineConfig } from 'vite'
import vue from '@vitejs/plugin-vue'

export default defineConfig(({ mode }) => ({
  plugins: [vue()],
  resolve: {
    alias: [
      { find: './vendor/vue.runtime-3.5.42.js', replacement: 'vue' },
      { find: './editor/editor.js', replacement: new URL('./src/editor.js', import.meta.url).pathname.replace(/^\/(\w:)/, '$1') },
    ],
  },
  base: mode === 'gateway' ? '/app/' : './',
  build: mode === 'gateway' ? { outDir: '../wwwroot/app', emptyOutDir: true, copyPublicDir: false } : {},
}))
