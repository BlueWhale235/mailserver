<script setup lang="ts">
import { showNotification, useNotificationMessage } from '../lib/notifications'
import { computed, onMounted, ref } from 'vue'
import { api } from '../lib/api'
import PageHeader from '../components/PageHeader.vue'
import TrendChart from '../components/TrendChart.vue'
import StatusPill from '../components/StatusPill.vue'

interface Dashboard {
  domains: number
  accounts: number
  aliases: number
  pendingDeliveries: number
  failedDeliveries: number
  storedBytes: number
  directMxHealthyDomains: number
  directMxAttentionDomains: number
  directMxUncheckedDomains: number
  expiringCertificates: number
  deliveredLast24Hours: number
  failedLast24Hours: number
  oldestPendingDeliveryAt: string | null
  generatedAt: string
}

interface TrafficBucket {
  from: string
  to: string
  storedMessages: number
  delivered: number
  temporaryFailures: number
  permanentFailures: number
}
interface Traffic { days: number; generatedAt: string; p95DeliveryMilliseconds: number | null; buckets: TrafficBucket[] }

const data = ref<Dashboard | null>(null)
const traffic = ref<Traffic | null>(null)
const trafficSeries = computed(() => {
  const buckets = traffic.value?.buckets ?? []
  return [
    { name: '新入库邮件', data: buckets.map(b => b.storedMessages) },
    { name: '成功投递', data: buckets.map(b => b.delivered) },
    { name: '临时失败', data: buckets.map(b => b.temporaryFailures) },
    { name: '永久失败', data: buckets.map(b => b.permanentFailures) }
  ]
})
const trafficDays = ref<1 | 7>(1)
const loading = ref(false)
const trafficLoading = ref(false)
const trafficError = useNotificationMessage('error')
let trafficRequest = 0
const readinessAttention = computed(() =>
  (data.value?.directMxAttentionDomains ?? 0) + (data.value?.directMxUncheckedDomains ?? 0))

async function loadOverview() {
  loading.value = true
  try {
    data.value = await api<Dashboard>('/overview')
  } catch (cause) {
    data.value = null
    showNotification('error', cause instanceof Error ? cause.message : '系统概览加载失败')
  } finally {
    loading.value = false
  }
  await loadTraffic()
}

async function loadTraffic() {
  const request = ++trafficRequest
  trafficLoading.value = true
  trafficError.value = ''
  try {
    const result = await api<Traffic>(`/overview/traffic?days=${trafficDays.value}`)
    if (request === trafficRequest) traffic.value = result
  } catch (cause) {
    if (request === trafficRequest) {
      traffic.value = null
      trafficError.value = cause instanceof Error ? cause.message : '流量统计加载失败'
    }
  } finally {
    if (request === trafficRequest) trafficLoading.value = false
  }
}

function selectTrafficDays(days: 1 | 7) {
  if (trafficDays.value === days) return
  trafficDays.value = days
  void loadTraffic()
}

function dateTime(value: string) {
  return new Date(value).toLocaleString('zh-CN', { hour12: false })
}

function bytes(value: number) {
  if (!value) return '0 B'
  const units = ['B', 'KB', 'MB', 'GB', 'TB']
  const index = Math.min(Math.floor(Math.log(value) / Math.log(1024)), units.length - 1)
  return `${(value / 1024 ** index).toFixed(index > 2 ? 1 : 0)} ${units[index]}`
}

onMounted(loadOverview)
</script>

<template>
  <PageHeader title="系统概览">
    <v-btn variant="outlined" prepend-icon="mdi-refresh" :loading="loading" @click="loadOverview">刷新</v-btn>
  </PageHeader>

  <v-alert v-if="data && readinessAttention" class="readiness-alert" color="warning" variant="tonal" icon="mdi-alert-outline">
    <b>Direct MX 就绪性需要关注</b>
    <span>{{ data.directMxAttentionDomains }} 个域检查失败，{{ data.directMxUncheckedDomains }} 个域尚未完成检查。告警不会阻止外发。</span>
    <template #append>
      <div class="readiness-actions">
        <v-btn v-if="data.directMxAttentionDomains" color="error" variant="outlined" to="/domains?readiness=Unhealthy">查看检查失败域</v-btn>
        <v-btn v-if="data.directMxUncheckedDomains" color="primary" variant="outlined" to="/domains?readiness=PendingConfiguration">查看未检查域</v-btn>
      </div>
    </template>
  </v-alert>
  <v-alert v-else-if="data && data.directMxHealthyDomains > 0" class="readiness-alert" color="success" variant="tonal" icon="mdi-check-circle-outline">
    <b>Direct MX 域检查正常</b><span>{{ data.directMxHealthyDomains }} 个活动域已通过当前检查。</span>
  </v-alert>
  <v-alert v-else-if="data" class="readiness-alert" color="info" variant="tonal" icon="mdi-information-outline">
    <b>尚无已检查的活动域</b><span>添加并检查邮件域后，此处会显示 Direct MX 就绪状态。</span>
    <template #append><v-btn variant="text" to="/domains">查看域</v-btn></template>
  </v-alert>

  <section v-if="data" class="dashboard-grid">
    <v-card class="panel" flat>
      <div class="panel-head"><div><h2>Direct MX 就绪性</h2><p>活动域的最新 DNS 与投递前置检查</p></div><v-btn variant="text" to="/domains">管理域</v-btn></div>
      <div class="health-list">
        <div class="ready"><span><v-icon size="18">mdi-check-circle</v-icon>已就绪</span><b>{{ data?.directMxHealthyDomains ?? 0 }}</b></div>
        <div class="attention"><span><v-icon size="18">mdi-alert-circle</v-icon>需关注</span><b>{{ data?.directMxAttentionDomains ?? 0 }}</b></div>
        <div class="unchecked"><span><v-icon size="18">mdi-help-circle</v-icon>未检查</span><b>{{ data?.directMxUncheckedDomains ?? 0 }}</b></div>
      </div>
    </v-card>
    <v-card class="panel" flat>
      <div class="panel-head"><div><h2>需要处理</h2></div><StatusPill :label="readinessAttention || data.expiringCertificates || data.failedDeliveries ? '需关注' : '正常'" :tone="readinessAttention || data.expiringCertificates || data.failedDeliveries ? 'warning' : 'success'" /></div>
      <div class="health-list">
        <div :class="{ attention: data.expiringCertificates > 0 }"><span><v-icon size="18">mdi-certificate-outline</v-icon>30 天内到期证书</span><b>{{ data.expiringCertificates }}</b></div>
        <div :class="{ failed: data.failedDeliveries > 0 }"><span><v-icon size="18">mdi-email-alert-outline</v-icon>失败投递</span><router-link to="/delivery?tab=bounces" :aria-label="`查看失败投递（${data.failedDeliveries}）`">{{ data.failedDeliveries }}</router-link></div>
        <div :class="{ attention: data.pendingDeliveries > 0 }"><span><v-icon size="18">mdi-tray-full</v-icon>待投递</span><router-link to="/delivery?tab=queue" :aria-label="`查看待投递（${data.pendingDeliveries}）`">{{ data.pendingDeliveries }}</router-link></div>
      </div>
    </v-card>
  </section>
  <section v-if="data" class="operations-board" aria-label="邮箱资源与投递概况">
    <article class="board-panel">
      <h2><v-icon size="20" aria-hidden="true">mdi-server-outline</v-icon>邮箱资源</h2>
      <dl>
        <div><dt>管理域<small>{{ data.directMxHealthyDomains }} 个 Direct MX 已就绪</small></dt><dd>{{ data.domains.toLocaleString() }}</dd></div>
        <div><dt>邮箱账号<small>{{ data.aliases.toLocaleString() }} 个别名</small></dt><dd>{{ data.accounts.toLocaleString() }}</dd></div>
        <div><dt>邮件存储</dt><dd>{{ bytes(data.storedBytes) }}</dd></div>
      </dl>
    </article>
    <article class="board-panel">
      <h2><v-icon size="20" aria-hidden="true">mdi-send-outline</v-icon>投递概况</h2>
      <dl>
        <div><dt>待投递队列<small v-if="data.oldestPendingDeliveryAt">最早入队 {{ dateTime(data.oldestPendingDeliveryAt) }}</small></dt><dd :class="{ queued: data.pendingDeliveries > 0 }">{{ data.pendingDeliveries.toLocaleString() }}</dd></div>
        <div><dt>失败投递<small>近 24 小时 {{ data.failedLast24Hours.toLocaleString() }} 封</small></dt><dd :class="{ failed: data.failedDeliveries > 0 }">{{ data.failedDeliveries.toLocaleString() }}</dd></div>
        <div><dt>成功投递<small>近 24 小时</small></dt><dd>{{ data.deliveredLast24Hours.toLocaleString() }}</dd></div>
      </dl>
    </article>
  </section>


  <v-card class="panel overview-traffic" flat>
    <div class="panel-head">
      <div><h2>邮件流量</h2><p>按入库时间与投递尝试时间统计；失败次数按尝试计算</p></div>
      <div class="traffic-controls">
        <v-btn size="small" :variant="trafficDays === 1 ? 'flat' : 'outlined'" :color="trafficDays === 1 ? 'primary' : undefined" @click="selectTrafficDays(1)">24 小时</v-btn>
        <v-btn size="small" :variant="trafficDays === 7 ? 'flat' : 'outlined'" :color="trafficDays === 7 ? 'primary' : undefined" @click="selectTrafficDays(7)">7 天</v-btn>
      </div>
    </div>
    <v-progress-linear v-if="trafficLoading" indeterminate color="primary" />
    <v-btn v-if="trafficError" variant="text" size="small" @click="loadTraffic">重试</v-btn>
    <template v-else-if="traffic">
      <div class="traffic-summary">
        <span>成功投递 P95：{{ traffic.p95DeliveryMilliseconds == null ? '暂无数据' : `${traffic.p95DeliveryMilliseconds} 毫秒` }}</span>
        <span>更新于 {{ dateTime(traffic.generatedAt) }}</span>
      </div>
      <TrendChart title="邮件流量" unit="封 / 次" :times="traffic.buckets.map(b => b.from)" :series="trafficSeries" />
    </template>
  </v-card>


  <p v-if="data" class="overview-updated">概览数据更新于 {{ dateTime(data.generatedAt) }}</p>
</template>

<style scoped>
.health-list > div { --status-color: var(--text-secondary); }
.health-list > .ready { --status-color: var(--color-success); }
.health-list > .attention { --status-color: #995b00; }
.health-list > .failed { --status-color: #b52f41; }
.health-list .v-icon, .health-list b, .health-list a { color: var(--status-color); }
.health-list b, .health-list a, .board-panel dd {
  margin: 0;
  text-align: end;
  font-size: clamp(18px, 1.5vw, 24px);
  font-weight: 650;
  line-height: 1.35;
  font-variant-numeric: tabular-nums;
}
.health-list a { min-width: 2.5em; text-decoration: underline; text-underline-offset: 3px; }
.readiness-actions { gap: 8px; }
.operations-board {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 16px;
  margin-block: 18px;
}
.board-panel { min-width: 0; border: 1px solid var(--border); border-radius: 12px; background: white; }
.board-panel h2 {
  display: flex; align-items: center; gap: 10px;
  margin: 0; padding: 15px 18px; border-bottom: 1px solid var(--border);
  font-size: 16px; line-height: 1.4;
}
.board-panel h2 .v-icon { color: var(--color-primary); }
.board-panel dl { margin: 0; padding-inline: 18px; }
.board-panel dl > div {
  display: flex; justify-content: space-between; align-items: center; gap: 12px;
  min-height: 70px; padding-block: 10px;
}
.board-panel dl > div + div { border-top: 1px solid var(--border); }
.board-panel dt { font-size: 14px; font-weight: 600; }
.board-panel small { display: block; margin-top: 3px; font-size: 12px; font-weight: 400; color: var(--text-secondary); }
.board-panel dd.queued { color: #995b00; }
.board-panel dd.failed { color: #b52f41; }
@media (max-width: 620px) { .operations-board { grid-template-columns: 1fr; } }

.overview-traffic { margin-top: 20px; margin-bottom: 20px; }
.traffic-controls { display: flex; gap: 8px; }
.traffic-summary { display: flex; justify-content: space-between; gap: 16px; padding: 0 20px 14px; color: var(--color-text-muted); font-size: 13px; }
.overview-updated { margin-top: 16px; text-align: right; color: var(--color-text-muted); font-size: 12px; }

</style>
