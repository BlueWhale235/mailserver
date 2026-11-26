<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { api, jsonBody } from '../lib/api'
import StatusPill from './StatusPill.vue'

interface DomainProbe {
  sender: string
  recipient: string
  createdAt: string
  expiresAt: string
  repliedAt?: string | null
  status: 'Pending' | 'Processing' | 'Deferred' | 'Delivered' | 'Failed'
  nextAttemptAt?: string | null
  queueItemAvailable: boolean
  route?: 'Relay' | 'DirectMx' | null
  stage?: string | null
  remoteHost?: string | null
  remoteAddress?: string | null
  tlsProtocol?: string | null
  tlsCipherSuite?: string | null
  smtpStatusCode?: string | null
  smtpResponse?: string | null
}

const props = defineProps<{ domainId: string; domainName: string; canManage: boolean }>()
const sender = ref('')
const recipient = ref('')
const probe = ref<DomainProbe | null>(null)
const loading = ref(false)
const sending = ref(false)
const error = ref('')
let generation = 0

const endpoint = computed(() => `/domains/${props.domainId}/dns/mail-test`)
const canSend = computed(() => props.canManage && !loading.value && !sending.value
  && sender.value.trim().toLowerCase().endsWith(`@${props.domainName.toLowerCase()}`)
  && /^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(recipient.value.trim()))

const outboundStatus = computed(() => {
  const value = probe.value
  if (!value) return null
  switch (value.status) {
    case 'Delivered': return { label: '远端已接收', tone: 'success' as const }
    case 'Failed': return { label: '外发失败', tone: 'danger' as const }
    default:
      if (!value.queueItemAvailable) return { label: '投递任务已移除', tone: 'warning' as const }
      if (value.status === 'Deferred') return { label: '等待重试', tone: 'warning' as const }
      return { label: value.status === 'Processing' ? '正在投递' : '等待投递', tone: 'neutral' as const }
  }
})

const inboundStatus = computed(() => {
  const value = probe.value
  if (!value) return null
  if (value.repliedAt) return { label: '入站已验证', tone: 'success' as const }
  if (Date.parse(value.expiresAt) <= Date.now()) return { label: '等待回信已超时', tone: 'warning' as const }
  return { label: '等待站外回信', tone: 'neutral' as const }
})

const routeLabel = computed(() => ({ Relay: '中继出口', DirectMx: 'Direct MX' }[probe.value?.route ?? 'DirectMx']))

function formatTime(value: string) {
  return new Date(value).toLocaleString('zh-CN', { hour12: false })
}

async function refresh() {
  if (loading.value || sending.value) return
  const requestGeneration = generation
  loading.value = true
  error.value = ''
  try {
    const result = await api<{ probe: DomainProbe | null }>(endpoint.value)
    if (requestGeneration !== generation) return
    probe.value = result.probe
    if (result.probe && !sender.value) sender.value = result.probe.sender
  } catch (cause) {
    if (requestGeneration === generation) error.value = cause instanceof Error ? cause.message : '无法读取验收状态'
  } finally {
    if (requestGeneration === generation) loading.value = false
  }
}

async function send() {
  if (!canSend.value) return
  const requestGeneration = generation
  sending.value = true
  error.value = ''
  try {
    const result = await api<DomainProbe>(endpoint.value, {
      method: 'POST', body: jsonBody({ sender: sender.value.trim(), recipient: recipient.value.trim() }),
    })
    if (requestGeneration === generation) probe.value = result
  } catch (cause) {
    if (requestGeneration === generation) error.value = cause instanceof Error ? cause.message : '无法发送验收邮件'
  } finally {
    if (requestGeneration === generation) sending.value = false
  }
}

watch(() => props.domainId, () => {
  generation++
  sender.value = ''
  recipient.value = ''
  probe.value = null
  loading.value = false
  sending.value = false
  void refresh()
}, { immediate: true })
</script>

<template>
  <section class="mail-probe" aria-label="邮件收发验收">
    <header>
      <div>
        <h3>邮件收发验收</h3>
        <p>发送一封真实测试邮件，再从站外测试邮箱直接回复。重复测试以最近一次为准。</p>
      </div>
      <v-btn variant="outlined" size="small" prepend-icon="mdi-refresh" :loading="loading" :disabled="sending" @click="refresh">刷新状态</v-btn>
    </header>

    <v-form v-if="canManage" class="mail-probe-form" @submit.prevent="send">
      <v-text-field v-model="sender" label="本域回信邮箱" type="email" :placeholder="`mailbox@${domainName}`"
        maxlength="254" required hide-details="auto" :disabled="sending" />
      <v-text-field v-model="recipient" label="站外测试邮箱" type="email" maxlength="254"
        required hide-details="auto" :disabled="sending" />
      <v-btn type="submit" color="primary" prepend-icon="mdi-send-outline" :loading="sending" :disabled="!canSend">发送测试邮件</v-btn>
    </v-form>

    <v-alert v-if="error" density="compact" variant="tonal" type="error" role="alert">{{ error }}</v-alert>

    <div v-if="probe && outboundStatus && inboundStatus" class="mail-probe-result" aria-live="polite">
      <div class="d-flex flex-wrap ga-2">
        <StatusPill v-bind="outboundStatus" />
        <StatusPill v-bind="inboundStatus" />
      </div>
      <dl>
        <div><dt>测试地址</dt><dd>{{ probe.sender }} → {{ probe.recipient }}</dd></div>
        <div><dt>发起时间</dt><dd>{{ formatTime(probe.createdAt) }}</dd></div>
        <div v-if="probe.route"><dt>投递路由</dt><dd>{{ routeLabel }}</dd></div>
        <div v-if="probe.stage"><dt>最新阶段</dt><dd>{{ probe.stage }}</dd></div>
        <div v-if="probe.remoteHost"><dt>远端主机</dt><dd>{{ probe.remoteHost }}<template v-if="probe.remoteAddress"> · {{ probe.remoteAddress }}</template></dd></div>
        <div v-if="probe.tlsProtocol || probe.status === 'Delivered'"><dt>TLS</dt><dd>{{ [probe.tlsProtocol, probe.tlsCipherSuite].filter(Boolean).join(' · ') || '未记录 TLS' }}</dd></div>
        <div v-if="probe.smtpStatusCode || probe.smtpResponse"><dt>投递响应</dt><dd>{{ [probe.smtpStatusCode, probe.smtpResponse].filter(Boolean).join(' · ') }}</dd></div>
        <div v-if="probe.status === 'Deferred' && probe.nextAttemptAt"><dt>下次重试</dt><dd>{{ formatTime(probe.nextAttemptAt) }}</dd></div>
        <div v-if="probe.repliedAt"><dt>收到回信</dt><dd>{{ formatTime(probe.repliedAt) }}</dd></div>
        <div v-else><dt>回信截止</dt><dd>{{ formatTime(probe.expiresAt) }}</dd></div>
      </dl>
    </div>
  </section>
</template>

<style scoped>
.mail-probe { display: grid; gap: 14px; border-top: thin solid rgba(var(--v-border-color), var(--v-border-opacity)); padding-top: 18px; margin-top: 18px; }
.mail-probe header, .mail-probe-form { display: flex; align-items: center; gap: 12px; flex-wrap: wrap; }
.mail-probe header { justify-content: space-between; }
.mail-probe header p, dt { color: rgba(var(--v-theme-on-surface), var(--v-medium-emphasis-opacity)); }
.mail-probe-form :deep(.v-input) { flex: 1 1 225px; }
.mail-probe-result { display: grid; gap: 12px; }
dl { display: grid; grid-template-columns: repeat(auto-fit, minmax(min(250px, 100%), 1fr)); gap: 10px 18px; }
dt { font-size: 0.8125rem; }
dd { margin: 0; overflow-wrap: anywhere; white-space: pre-wrap; }
</style>
