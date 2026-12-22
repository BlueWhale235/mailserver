import { createApp } from 'vue'
import GatewaySession from './GatewaySession.vue'
import PreviewSession from './PreviewSession.vue'
import './style.css'

const app = createApp(import.meta.env.MODE === 'gateway' ? GatewaySession : PreviewSession)
app.config.globalProperties.$assetBase = import.meta.env.MODE === 'gateway' ? '/app/' : '/'
if (import.meta.env.MODE === 'gateway') {
  const readerScript = '/mail-reader.js'
  import(/* @vite-ignore */ readerScript).then(() => app.mount('#app'))
} else {
  app.mount('#app')
}
