<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { api } from '../../src/lib/api'
import { useAuthStore } from '../../src/stores/auth'
import QueueWorkspace from '../../src/views/delivery/QueueWorkspace.vue'
import DirectMxDiagnostic from '../../src/views/delivery/DirectMxDiagnostic.vue'
import TlsReportsWorkspace from '../../src/views/delivery/TlsReportsWorkspace.vue'
import type { DeliverySummary } from '../../src/views/delivery/types'
import { deliveryStatusPresentation, shortId } from '../../src/views/delivery/deliveryPresentation'
import StatusPill from '../../src/components/StatusPill.vue'
import { count } from '../lib/format'
import { useInspector } from '../lib/inspector'
import { useResource } from '../lib/useResource'
import ModuleHeader from '../components/ModuleHeader.vue'
import MetricStrip, { type Metric } from '../components/MetricStrip.vue'
import ModuleTabs from '../components/ModuleTabs.vue'
import LoadError from '../components/LoadError.vue'

const route = useRoute()
const router = useRouter()
const auth = useAuthStore()
const inspector = useInspector()
const revision = ref(0)
const { data, busy, error, load } = useResource(() => api<DeliverySummary>('/queues/summary'))
const allTabs = [
  { key: 'queue', title: '投递队列', icon: 'mdi-tray-full', description: '查询待发、重试与失败任务，查看投递尝试和远端响应。' },
  { key: 'history', title: '投递历史', icon: 'mdi-history', description: '查看已完成投递的时间、收件地址和远端结果。' },
  { key: 'bounces', title: '退信与失败', icon: 'mdi-email-remove-outline', description: '排查永久失败原因，核对退信与投递尝试记录。' },
  { key: 'diagnostic', title: 'Direct MX 诊断', icon: 'mdi-connection', description: '核对收件域的解析记录和邮件服务器连通性。' },
  { key: 'tls-reports', title: 'TLS 报告', icon: 'mdi-file-certificate-outline', description: '查看传输安全报告的投递结果和重试安排。' },
] as const
const tabs = computed(() => allTabs.filter(tab => tab.key !== 'tls-reports' || auth.canAllDomains('queue.read')))
const current = computed(() => tabs.value.find(tab => tab.key === route.query.tab) ?? allTabs[0])
const metrics = computed<Metric[]>(() => [
  { title: '等待处理', value: count(data.value?.pending), icon: 'mdi-clock-outline', tone: 'blue' },
  { title: '正在投递', value: count(data.value?.processing), icon: 'mdi-send-outline', tone: 'violet' },
  { title: '延迟重试', value: count(data.value?.deferred), icon: 'mdi-update', tone: 'orange' },
  { title: '永久失败', value: count(data.value?.failed), icon: 'mdi-email-alert-outline', tone: 'red', to: '/delivery?tab=bounces' },
  { title: '24 小时已投递', value: count(data.value?.deliveredLast24Hours), icon: 'mdi-email-check-outline', tone: 'teal', to: '/delivery?tab=history' },
])
function select(key: string) {
  if (current.value.key !== key) void router.push({ name: 'delivery', query: { tab: key } })
}
function refresh() {
  revision.value++
  void load()
}
onMounted(load)
</script>

<template>
  <ModuleTabs :tabs="[...tabs]" :active="current.key" label="投递中心" @select="select" />
  <div class="stack delivery">
    <ModuleHeader :title="current.title" :description="current.description" :scene="current.key === 'diagnostic' ? 'domains' : current.key === 'tls-reports' ? 'certificates' : 'delivery'">
      <template v-if="data && current.key !== 'diagnostic' && current.key !== 'tls-reports'">
        <span>近 24 小时失败 <b>{{ count(data.failedLast24Hours) }} 封</b></span>
        <span>平均单次尝试耗时 <b>{{ data.averageAttemptMillisecondsLast24Hours == null ? '—' : count(Math.round(data.averageAttemptMillisecondsLast24Hours)) + ' ms' }}</b></span>
      </template>
      <template #actions>
        <v-btn v-if="current.key !== 'diagnostic' && current.key !== 'tls-reports'" variant="outlined" prepend-icon="mdi-refresh" :loading="busy" @click="refresh">刷新数据</v-btn>
        <v-btn v-if="auth.can('operations.mail.read')" color="primary" prepend-icon="mdi-email-search-outline" to="/operations?tab=mail">邮件查询</v-btn>
      </template>
    </ModuleHeader>
    <DirectMxDiagnostic v-if="current.key === 'diagnostic'" />
    <TlsReportsWorkspace v-else-if="current.key === 'tls-reports'" />
    <template v-else>
      <LoadError v-if="error" :message="error" @retry="load" />
      <MetricStrip v-else :items="metrics" />
      <QueueWorkspace :key="current.key" :mode="current.key" :refresh-key="revision" @changed="load">
        <template #delete-summary="{ jobs }">
          <div class="job-summary">
            <article v-for="job in jobs" :key="job.id">
              <div><b>{{ job.recipient }}</b> <StatusPill v-bind="deliveryStatusPresentation(job.status)" /></div>
              <small>来自 {{ job.sender }} · {{ shortId(job.id) }}</small>
            </article>
          </div>
        </template>
        <template #trace="{ job }">
          <v-btn v-if="job.traceId && inspector.available" :aria-label="'追踪邮件 ' + job.recipient" title="追踪邮件"
            icon="mdi-email-search-outline" size="small" color="primary" variant="text" @click="inspector.open(job.traceId)" />
        </template>
      </QueueWorkspace>
    </template>
  </div>
</template>

<style scoped>
.job-summary { margin-bottom: 19px; border-block: 1px solid var(--border); }
.job-summary article { padding: 10px 0; }
.job-summary article + article { border-top: 1px solid var(--border); }
.job-summary article div { display: flex; align-items: center; justify-content: space-between; gap: 10px; }
.job-summary small { color: var(--text-secondary); }
</style>
