<script setup lang="ts">
import { useConfirmation } from '../lib/useConfirmation'
import { showNotification, useNotificationMessage } from '../lib/notifications'
import { computed, onMounted, ref } from 'vue'
import { onBeforeRouteLeave } from 'vue-router'
import PageHeader from './PageHeader.vue'
import { api, jsonBody } from '../lib/api'
import { useAuthStore } from '../stores/auth'

interface LoginPolicy { windowMinutes: number; maximumFailures: number; blockMinutes: number }
interface Quota { perMinute: number; burst: number; maximumConcurrent: number }
interface ProtectionSettings {
  enabled: boolean
  smtpLogin: LoginPolicy
  imapLogin: LoginPolicy
  smtpInbound: Quota
  smtpSubmission: Quota
  imap: Quota
  maximumTrackedSources: number
  tlsHandshakeSeconds: number
  preAuthenticationSeconds: number
}
const confirmAction = useConfirmation()
const defaults: ProtectionSettings = {
  enabled: true,
  smtpLogin: { windowMinutes: 15, maximumFailures: 5, blockMinutes: 30 },
  imapLogin: { windowMinutes: 15, maximumFailures: 5, blockMinutes: 30 },
  smtpInbound: { perMinute: 120, burst: 30, maximumConcurrent: 16 },
  smtpSubmission: { perMinute: 60, burst: 20, maximumConcurrent: 10 },
  imap: { perMinute: 60, burst: 20, maximumConcurrent: 20 },
  maximumTrackedSources: 4096,
  tlsHandshakeSeconds: 10,
  preAuthenticationSeconds: 120,
}
const auth = useAuthStore()
const canManage = computed(() => auth.can('firewall.manage'))
const loading = ref(false)
const saving = ref(false)
const error = useNotificationMessage('error')
const saved = ref<ProtectionSettings | null>(null)
const form = ref<ProtectionSettings>(globalThis.structuredClone(defaults))
const dirty = computed(() => saved.value !== null && JSON.stringify(saved.value) !== JSON.stringify(form.value))
const loginGroups = [
  { key: 'smtpLogin' as const, label: 'SMTP 发信登录' },
  { key: 'imapLogin' as const, label: 'IMAP 登录' },
]
const connectionGroups = [
  { key: 'smtpInbound' as const, label: '普通 SMTP 收信' },
  { key: 'smtpSubmission' as const, label: 'SMTP 认证发信' },
  { key: 'imap' as const, label: 'IMAP' },
]
async function load() {
  if (!auth.can('firewall.read') || saving.value) return
  loading.value = true; error.value = ''
  try {
    const result = await api<ProtectionSettings>('/security/connection-protection')
    saved.value = globalThis.structuredClone(result)
    form.value = globalThis.structuredClone(result)
  } catch (cause) { error.value = cause instanceof Error ? cause.message : '连接防护设置加载失败' }
  finally { loading.value = false }
}
function restoreDefaults() { form.value = globalThis.structuredClone(defaults) }
function validate(): string | null {
  const fields: Array<[number, number, number]> = [
    [form.value.maximumTrackedSources, 128, 65536],
    [form.value.tlsHandshakeSeconds, 1, 120],
    [form.value.preAuthenticationSeconds, 1, 3600],
  ]
  for (const policy of [form.value.smtpLogin, form.value.imapLogin])
    fields.push([policy.windowMinutes, 1, 1440], [policy.maximumFailures, 1, 1000], [policy.blockMinutes, 0, 10080])
  for (const quota of [form.value.smtpInbound, form.value.smtpSubmission, form.value.imap])
    fields.push([quota.perMinute, 1, 100000], [quota.burst, 1, 100000], [quota.maximumConcurrent, 1, 10000])
  return fields.every(([value, min, max]) => Number.isSafeInteger(value) && value >= min && value <= max)
    ? null : '请输入允许范围内的整数。'
}
async function save() {
  if (!auth.can('firewall.manage') || saving.value || !dirty.value) return
  error.value = validate() ?? ''
  if (error.value) return
  saving.value = true
  try {
    const result = await api<ProtectionSettings>('/security/connection-protection', {
      method: 'PUT', body: jsonBody(form.value),
    })
    saved.value = globalThis.structuredClone(result)
    form.value = globalThis.structuredClone(result)
    showNotification('success', '连接防护设置已保存，将在各邮件服务下次配置检查时生效。')
  } catch (cause) { error.value = cause instanceof Error ? cause.message : '保存失败' }
  finally { saving.value = false }
}
onBeforeRouteLeave(() => !saving.value && (!dirty.value || confirmAction('连接防护设置尚未保存，确定离开？')))
onMounted(() => void load())
</script>

<template>
  <section v-if="auth.can('firewall.read')">
    <PageHeader title="连接与登录保护">
      <v-btn v-if="canManage && saved" variant="outlined" prepend-icon="mdi-restore" :disabled="saving || loading" @click="restoreDefaults">恢复默认值</v-btn>
      <v-btn v-if="canManage && saved" color="primary" prepend-icon="mdi-content-save-outline" :loading="saving" :disabled="!dirty || loading" @click="save">保存防护设置</v-btn>
    </PageHeader>
    <v-progress-linear v-if="loading" indeterminate color="primary" />
    <v-btn v-if="!saved && error" variant="outlined" @click="load">重试</v-btn>
    <template v-if="saved">
      <div class="protection-grid">
        <section class="panel security-panel">
          <h2>登录失败封禁</h2>
          <p class="protection-help">连接限制始终生效。封禁时长设为 0 分钟可关闭对应服务的登录失败封禁。</p>
          <div v-for="group in loginGroups" :key="group.key" class="login-policy">
            <h3>{{ group.label }}</h3>
            <div class="protection-fields">
              <v-text-field v-model.number="form[group.key].windowMinutes" type="number" min="1" max="1440" label="统计窗口（分钟）" :readonly="!canManage || saving"/>
              <v-text-field v-model.number="form[group.key].maximumFailures" type="number" min="1" max="1000" label="失败阈值（次）" :readonly="!canManage || saving"/>
              <v-text-field v-model.number="form[group.key].blockMinutes" type="number" min="0" max="10080" label="封禁时长（分钟）" :readonly="!canManage || saving"/>
            </div>
          </div>
        </section>
        <section class="panel security-panel">
          <h2>每 IP 连接限制</h2>
          <v-table class="protection-matrix">
            <thead><tr><th>服务</th><th>每分钟额度</th>
              <th>突发容量
                <v-tooltip location="top" max-width="320" open-on-focus>
                  <template #activator="{ props: tip }">
                    <v-btn v-bind="tip" type="button" icon variant="text" size="24" aria-label="突发容量说明">
                      <v-icon size="16">mdi-help-circle-outline</v-icon>
                    </v-btn>
                  </template>
                  同一 IP 在这项服务上的新连接额度，初始为满额。每放行一个新连接消耗 1 个额度，用完后会拒绝新连接。额度按“每分钟额度”逐步补回，最多攒到“突发容量”。例如每分钟 120 个，平均每 0.5 秒补回 1 个。达到“同时连接”上限时，还需等已有连接断开。
                </v-tooltip>
              </th>
              <th>同时连接</th></tr></thead>
            <tbody>
              <tr v-for="group in connectionGroups" :key="group.key">
                <th scope="row">{{ group.label }}</th>
                <td><v-text-field v-model.number="form[group.key].perMinute" type="number" min="1" :aria-label="group.label + '每分钟额度'" :readonly="!canManage || saving" hide-details /></td>
                <td><v-text-field v-model.number="form[group.key].burst" type="number" min="1" :aria-label="group.label + '突发容量'" :readonly="!canManage || saving" hide-details /></td>
                <td><v-text-field v-model.number="form[group.key].maximumConcurrent" type="number" min="1" :aria-label="group.label + '同时连接'" :readonly="!canManage || saving" hide-details /></td>
              </tr>
            </tbody>
          </v-table>
        </section>
      </div>
      <section class="panel security-panel">
        <h2>记录与超时</h2>
        <div class="protection-fields">
          <v-text-field v-model.number="form.maximumTrackedSources" type="number" min="128" max="65536" label="最多记录 IP 数" :readonly="!canManage || saving"/>
          <v-text-field v-model.number="form.tlsHandshakeSeconds" type="number" min="1" max="120" label="TLS 握手超时（秒）" :readonly="!canManage || saving"/>
          <v-text-field v-model.number="form.preAuthenticationSeconds" type="number" min="1" max="3600" label="登录前最长等待（秒）" :readonly="!canManage || saving"/>
        </div>
      </section>
    </template>
  </section>
</template>

<style scoped>
.protection-help { margin: 0 0 16px; color: var(--text-secondary); font-size: 13px; }
.protection-grid { display: grid; grid-template-columns: minmax(340px, 1fr) minmax(460px, 1.4fr); gap: 16px; margin-bottom: 16px; }
.protection-fields { display: grid; grid-template-columns: repeat(3, minmax(0, 1fr)); gap: 12px; }
.protection-matrix :deep(table) { min-width: 420px; }
.protection-matrix :deep(tbody th) { white-space: nowrap; }
.protection-matrix :deep(td) { min-width: 86px; }
h2 { margin: 0 0 14px; font-size: 17px; }
h3 { margin: 0 0 10px; font-size: 13px; }
.login-policy + .login-policy { margin-top: 16px; }
@media (max-width: 1200px) { .protection-grid { grid-template-columns: 1fr; } }
@media (max-width: 670px) {
  .protection-fields { grid-template-columns: 1fr; }
}
</style>
