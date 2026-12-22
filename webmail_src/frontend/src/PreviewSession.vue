<script setup>
import { ref } from 'vue'
import App from './App.vue'

const key = 'webmail-preview-signed-out'
function wasSignedOut() {
  try { return sessionStorage.getItem(key) === 'yes' } catch { return false }
}
const signedOut = ref(wasSignedOut())
function changeSession(value) {
  signedOut.value = value
  try {
    if (value) sessionStorage.setItem(key, 'yes')
    else sessionStorage.removeItem(key)
  } catch { /* Keep this preview usable if browser storage is disabled. */ }
}
</script>

<template>
  <App v-if="!signedOut" @sign-out="changeSession(true)" />
  <main v-else class="signed-out">
    <img src="/webmail-mark.svg" alt="Webmail" width="52" height="52">
    <h1>已退出演示账户</h1>
    <button class="button primary" type="button" @click="changeSession(false)">进入演示邮箱</button>
  </main>
</template>

<style scoped>
.signed-out { height:100dvh; display:grid; place-content:center; justify-items:center; gap:16px; }
.signed-out h1 { font-size:20px; margin:0; }
</style>
