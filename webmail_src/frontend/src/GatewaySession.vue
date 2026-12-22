<script setup>
import { nextTick, onMounted, onUnmounted, ref } from 'vue'
import App from './App.vue'
import { requestWebmail } from './gateway.js'

const mailbox = ref(null)
const accountId = ref('')
const address = ref('')
const password = ref('')
const remember = ref(false)
const privateMode = ref(false)
try { privateMode.value = sessionStorage.getItem('webmail-no-local-drafts') === 'yes' } catch {}
const error = ref('')
const busy = ref(false)
const locked = ref(false)
const login = ref(null)
const app = ref(null)
let csrfToken = ''
const initialPath = location.pathname.startsWith('/mail') && new URLSearchParams(location.search).get('folder') !== 'starred'
  ? location.pathname.slice(1) + location.search : 'mail'

async function openMailbox(session) {
  if (!session.authenticated || !session.accountId ||
      (mailbox.value && (session.accountId !== accountId.value || session.address !== mailbox.value.address))) {
    throw new Error('请使用原邮箱账户重新登录。')
  }
  csrfToken = session.csrfToken
  if (mailbox.value) {
    app.value.resume(session.csrfToken)
  } else {
    let data
    try {
      data = await requestWebmail(initialPath)
    } catch (failure) {
      // A saved revision can retire the draft referenced by a stale compose URL.
      if (failure.status !== 404 || location.hash !== '#mode=compose') throw failure
      data = await requestWebmail('mail')
      history.replaceState(null, '', '/mail')
    }
    if (data.address !== session.address) throw new Error('登录账户已更改，请重试。')
    accountId.value = session.accountId
    mailbox.value = data
  }
  locked.value = false
  login.value.close()
}

async function load() {
  busy.value = true
  error.value = ''
  try {
    const session = await requestWebmail('session')
    csrfToken = session.csrfToken
    if (session.authenticated) await openMailbox(session)
    else if (session.expired) error.value = '会话已结束，请重新登录。'
  } catch (failure) {
    error.value = failure.message
  } finally {
    busy.value = false
  }
}

async function signIn() {
  if (busy.value) return
  busy.value = true
  error.value = ''
  try {
    csrfToken ||= (await requestWebmail('session')).csrfToken
    await requestWebmail('session', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'X-Webmail-CSRF': csrfToken },
      body: JSON.stringify({ address: mailbox.value?.address || address.value, password: password.value, remember: remember.value && !privateMode.value }),
    })
    password.value = ''
    try { sessionStorage.setItem('webmail-no-local-drafts', privateMode.value ? 'yes' : 'no') } catch {}
    await openMailbox(await requestWebmail('session'))
  } catch (failure) {
    csrfToken = ''
    error.value = failure.message
  } finally {
    busy.value = false
  }
}

async function signOut() {
  if (busy.value) return
  busy.value = true
  try {
    const session = await requestWebmail('session')
    if (session.authenticated && session.accountId === accountId.value) {
      await requestWebmail('session', { method: 'DELETE', headers: { 'X-Webmail-CSRF': session.csrfToken } })
    }
    mailbox.value = null
    location.replace('/login')
  } catch (failure) {
    error.value = failure.message
  } finally {
    busy.value = false
  }
}

function expired() {
  if (!mailbox.value || locked.value) return
  locked.value = true
  address.value = mailbox.value.address
  password.value = ''
  csrfToken = ''
  error.value = '会话已结束，请重新登录以继续编辑。'
  login.value.showModal()
  nextTick(() => login.value.querySelector('[type=password]')?.focus())
}

onMounted(() => {
  window.addEventListener('webmail-expired', expired)
  login.value.showModal()
  load()
})
onUnmounted(() => window.removeEventListener('webmail-expired', expired))
</script>

<template>
  <App v-if="mailbox" ref="app" :private-mode="privateMode" :initial-mailbox="mailbox" :account-id="accountId" :locked="locked"
    @sign-out="signOut" @session-expired="expired" />
  <dialog ref="login" class="gateway-login" aria-label="邮箱登录" @cancel.prevent>
    <form v-if="!mailbox || locked" @submit.prevent="signIn">
      <img :src="`${$assetBase}webmail-logo.svg`" alt="Webmail" width="146" height="39">
      <label>邮箱地址<input v-model="address" type="email" autocomplete="username" required :readonly="locked"></label>
      <label>密码<input v-model="password" type="password" autocomplete="current-password" required></label>
      <label class="remember"><input v-model="remember" :disabled="privateMode" type="checkbox">在此设备上保持登录</label>
      <label v-if="!locked" class="remember"><input v-model="privateMode" type="checkbox">公共电脑，本标签页不保存本机草稿</label>
      <button class="button primary" type="submit" :disabled="busy">{{ busy ? '请稍候…' : '登录' }}</button>
      <button v-if="locked" class="text-button" type="button" :disabled="busy" @click="signOut">退出并切换账户</button>
      <p v-if="error" role="alert">{{ error }}</p>
    </form>
  </dialog>
  <p v-if="mailbox && !locked && error" class="notice visible" role="alert">{{ error }}</p>
</template>

<style scoped>
.gateway-login { border: 0; border-radius: 12px; padding: 0; width: min(360px, 92vw); color: inherit; }
.gateway-login::backdrop { background: #e6edf5; }
.gateway-login form { display: grid; gap: 16px; padding: 28px; }
.gateway-login img { margin: 0 auto 8px; }
.gateway-login label { display: grid; gap: 6px; }
.gateway-login .remember { display: flex; align-items: center; }
.gateway-login input { min-width: 0; padding: 9px 10px; border: 1px solid #c8d5e4; border-radius: 5px; }
.gateway-login p { color: #aa2936; }
</style>
