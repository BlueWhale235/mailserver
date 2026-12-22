import { createApp } from 'vue'
import { createPinia } from 'pinia'
import '@mdi/font/css/materialdesignicons.css'
import 'vuetify/styles'
import App from '../src/App.vue'
import router from './router'
import theme from './theme'
import './styles/material.css'
import './styles/workspaces.css'
import './styles/side-pages.css'

createApp(App)
  .provide('admin.animateNotices', true)
  .use(createPinia()).use(router).use(theme)
  .mount('#app')
