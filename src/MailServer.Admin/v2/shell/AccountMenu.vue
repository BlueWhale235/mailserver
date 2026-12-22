<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { useRouter } from 'vue-router'
import { useAuthStore } from '../../src/stores/auth'
import { api, jsonBody } from '../../src/lib/api'
import UtilityPage from '../components/UtilityPage.vue'
import { time } from '../lib/format'
import { waitForPageExits } from '../lib/pageMotion'
import { showNotification } from '../../src/lib/notifications'

const router = useRouter()
const auth = useAuthStore()
const name = computed(() => auth.session?.userName || '管理员')
const initial = computed(() => Array.from(name.value)[0]?.toUpperCase())
const role = computed(() => auth.permissions.fullAccess ? '超级管理员' : '管理员')
const signOutBusy = ref(false)
const open = ref(false)
const changing = ref(false)
const saving = ref(false)
const empty = () => ({ current: '', password: '', confirm: '' })
const form = ref(empty())
const valid = computed(() => form.value.current && form.value.password.length >= 12 && form.value.password === form.value.confirm)
watch(changing, () => { form.value = empty() })

async function logout() {
  if (signOutBusy.value) return
  signOutBusy.value = true
  try {
    open.value = false
    await waitForPageExits()
    await auth.logout()
    await router.replace({ name: 'login' })
  } catch (error) {
    showNotification('error', error instanceof Error ? error.message : '退出失败，请重试。')
  } finally { signOutBusy.value = false }
}

async function changePassword() {
  if (!valid.value || saving.value) return
  saving.value = true
  try {
    await api('/admins/me/password', {
      method: 'POST',
      body: jsonBody({ currentPassword: form.value.current, newPassword: form.value.password }),
    })
    changing.value = false
    open.value = false
    showNotification('success', '密码已更新，下次登录时请使用新密码。')
  } catch (error) {
    showNotification('error', error instanceof Error ? error.message : '修改密码失败。')
  } finally { saving.value = false }
}
</script>

<template>
  <button class="account-button" :title="name" :aria-label="'账号菜单，' + name" aria-haspopup="dialog" :aria-expanded="open" @click="open = true">
    <span class="avatar">{{ initial }}</span>
    <span class="caption"><b>{{ name }}</b><small>{{ role }}</small></span>
    <v-icon size="17">mdi-chevron-right</v-icon>
  </button>
  <UtilityPage v-model="open" title="我的账号" scene="accounts" :width="410">
    <div class="identity">
      <span class="avatar">{{ initial }}</span>
      <div><strong>{{ name }}</strong><small>{{ role }}</small></div>
    </div>
    <dl>
      <dt>权限范围</dt><dd>{{ auth.permissions.fullAccess ? '全部管理功能' : '按管理员授权' }}</dd>
      <template v-if="auth.session?.expiresAt"><dt>登录有效期至</dt><dd>{{ time(auth.session.expiresAt) }}</dd></template>
    </dl>
    <div class="menu-surface">
      <button @click="changing = true"><v-icon size="19">mdi-lock-reset</v-icon>修改密码<v-icon size="17">mdi-chevron-right</v-icon></button>
      <a href="../admin/"><v-icon size="19">mdi-swap-horizontal</v-icon>切换到旧版控制台<v-icon size="17">mdi-arrow-right</v-icon></a>
    </div>
    <template #actions><v-btn color="error" variant="tonal" prepend-icon="mdi-logout" :loading="signOutBusy" @click="logout">退出登录</v-btn></template>
  </UtilityPage>
  <v-dialog v-model="changing" max-width="480" :persistent="saving">
    <v-card title="修改登录密码">
      <form @submit.prevent="changePassword">
        <v-card-text class="password-fields">
          <v-text-field v-model="form.current" type="password" label="当前密码" autocomplete="current-password" autofocus required />
          <v-text-field v-model="form.password" type="password" label="新密码" autocomplete="new-password" hint="至少 12 个字符" persistent-hint required />
          <v-text-field v-model="form.confirm" type="password" label="确认新密码" autocomplete="new-password" required
            :error-messages="form.confirm && form.password !== form.confirm ? '两次输入的密码不一致' : ''" />
        </v-card-text>
        <v-card-actions>
          <v-btn :disabled="saving" @click="changing = false">取消</v-btn>
          <v-btn type="submit" variant="flat" color="primary" :disabled="!valid" :loading="saving">保存密码</v-btn>
        </v-card-actions>
      </form>
    </v-card>
  </v-dialog>
</template>

<style scoped>
.avatar { width: 32px; height: 32px; display: inline-grid; place-items: center; flex: none; border-radius: 50%; color: #1c4c9e; background: #dfebff; font: 600 16px var(--font-family); }
.account-button { display: flex; align-items: center; gap: 9px; text-align: left; padding: 4px; border-radius: 6px; }
.account-button:hover { background: var(--bg-app); }
.caption { display: grid; line-height: 1.45; }
.caption b { max-width: 135px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; font-size: 13px; }
.caption small { font-size: 11px; color: var(--text-secondary); }
@media (max-width: 940px) { .caption, .account-button .v-icon { display: none; } }
dl { display: grid; grid-template-columns: auto 1fr; gap: 8px; padding: 13px; background: #f5f8fd; border-radius: 7px; font-size: 13px; margin-bottom: 16px; }
dt { color: var(--text-secondary); }
dd { margin: 0; text-align: right; }
.identity { display: flex; padding: 4px 2px 18px; gap: 14px; align-items: center; }
.identity .avatar { width: 48px; height: 48px; font-size: 22px; }
.identity strong { font-size: 16px; font-weight: 500; overflow-wrap: anywhere; }
.identity small { display: block; font-size: 12px; color: var(--text-secondary); margin-top: 2px; }
.password-fields { display: grid; gap: 20px; }
</style>
