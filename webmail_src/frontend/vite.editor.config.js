import { defineConfig } from 'vite'
import vue from '@vitejs/plugin-vue'

export default defineConfig({
  plugins: [vue()],
  build: {
    outDir: '../wwwroot/editor',
    copyPublicDir: false,
    emptyOutDir: true,
    lib: { entry: 'src/standalone.js', formats: ['es'], fileName: () => 'editor.js', cssFileName: 'editor' },
    rolldownOptions: {
      external: ['vue'],
      output: { paths: { vue: '../vendor/vue.runtime-3.5.42.js' } }
    }
  }
})
