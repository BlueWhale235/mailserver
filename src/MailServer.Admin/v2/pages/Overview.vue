<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue'
import { api } from '../../src/lib/api'
import { useAuthStore } from '../../src/stores/auth'
import StatusPill from '../../src/components/StatusPill.vue'
import DeliveryJobDetailDialog from '../../src/views/delivery/DeliveryJobDetailDialog.vue'
import { deliveryStatusPresentation } from '../../src/views/delivery/deliveryPresentation'
import type { DeliveryJob, PagedResult } from '../../src/views/delivery/types'
import { bytes, count, time } from '../lib/format'
import { useOverview, type Traffic } from '../lib/overview'
import { useInspector } from '../lib/inspector'
import { useResource } from '../lib/useResource'
import MetricStrip, { type Metric } from '../components/MetricStrip.vue'
import ModuleHeader from '../components/ModuleHeader.vue'
import LoadError from '../components/LoadError.vue'
import SeriesChart from '../components/SeriesChart.vue'

const auth = useAuthStore()
const inspector = useInspector()
const overview = useOverview()
const data = computed(() => overview.data)
const canQueue = computed(() => auth.can('queue.read'))
const canDomains = computed(() => auth.canAnyDomain('domain.read'))
const days = ref(1)
const { data: traffic, busy, error, load: loadTraffic, reset } = useResource(() => api<Traffic>('/overview/traffic?days=' + days.value))
const { data: queue, busy: queueBusy, error: queueError, load: loadQueue } = useResource(() =>
  api<PagedResult<DeliveryJob>>('/queues?scope=Active&page=1&pageSize=5'))
const detail = ref<DeliveryJob | null>(null)
const refreshing = computed(() => overview.busy || busy.value || queueBusy.value)
function refresh() {
  void overview.load()
  void loadTraffic()
  if (canQueue.value) void loadQueue()
}
watch(days, () => { reset(); void loadTraffic() })
onMounted(refresh)

const mx = computed(() => {
  const row = data.value
  return [
    { name: '已就绪', value: row?.directMxHealthyDomains ?? 0, status: 'Healthy', color: '#17ae87' },
    { name: '检查失败', value: row?.directMxAttentionDomains ?? 0, status: 'Unhealthy', color: '#eea839' },
    { name: '未完成检查', value: row?.directMxUncheckedDomains ?? 0, status: 'PendingConfiguration', color: '#b4c3d7' },
  ]
})
const active = computed(() => mx.value.reduce((sum, item) => sum + item.value, 0))
const indicator = computed(() => {
  let start = 0
  if (!active.value) return '#e7edf5'
  return 'conic-gradient(' + mx.value.map(item => {
    const end = start + item.value / active.value * 100
    const stop = item.color + ' ' + start + '% ' + end + '%'
    start = end
    return stop
  }).join(',') + ')'
})
const metrics = computed<Metric[]>(() => {
  const row = data.value
  return [
    { title: '邮件域', icon: 'mdi-earth', value: count(row?.domains), tone: 'blue',
      caption: row ? count(active.value) + ' 个已启用' : '—', to: canDomains.value ? '/domains' : '' },
    { title: '邮箱账号', icon: 'mdi-account-multiple-outline', value: count(row?.accounts), tone: 'violet',
      caption: count(row?.aliases) + ' 个别名', to: auth.canAnyDomain('domain.account.read') || auth.canAnyDomain('domain.alias.read') ? '/account-domains' : '' },
    { title: '邮件存储', icon: 'mdi-database-outline', value: bytes(row?.storedBytes), tone: 'slate', caption: '已入库邮件总量' },
    { title: '成功投递', icon: 'mdi-email-check-outline', value: count(row?.deliveredLast24Hours), tone: 'teal', caption: '最近 24 小时',
      to: canQueue.value ? '/delivery?tab=history' : '' },
    { title: '待投递', icon: 'mdi-clock-outline', value: count(row?.pendingDeliveries), tone: 'orange',
      caption: '等待发送或重试', to: canQueue.value ? '/delivery?tab=queue' : '' },
    { title: '失败投递', icon: 'mdi-email-alert-outline', value: count(row?.failedDeliveries), tone: 'red',
      caption: '近 24 小时 ' + count(row?.failedLast24Hours) + ' 封', to: canQueue.value ? '/delivery?tab=bounces' : '' },
  ]
})
const lines = computed(() => {
  const buckets = traffic.value?.buckets ?? []
  return [
    { name: '新入库邮件', data: buckets.map(b => b.storedMessages) },
    { name: '成功投递', data: buckets.map(b => b.delivered) },
    { name: '临时失败', data: buckets.map(b => b.temporaryFailures) },
    { name: '永久失败', data: buckets.map(b => b.permanentFailures) },
  ]
})
</script>

<template>
  <div class="stack dashboard">
    <ModuleHeader title="系统概览" scene="overview">
      <template v-if="data">
        <span>数据更新于 {{ time(data.generatedAt) }}</span>
        <span v-if="overview.pending.length" class="status-pill is-warning"><i />{{ overview.pending.length }} 类告警需关注</span>
        <span v-else class="status-pill is-success"><i />暂无待处理告警</span>
      </template>
      <template #actions>
        <v-btn variant="outlined" prepend-icon="mdi-refresh" :loading="refreshing" @click="refresh">刷新数据</v-btn>
        <v-btn v-if="auth.can('domain.manage')" color="primary" prepend-icon="mdi-plus" to="/domains/new">添加邮件域</v-btn>
        <v-btn v-else color="primary" prepend-icon="mdi-chart-line" to="/monitor">资源监控</v-btn>
      </template>
    </ModuleHeader>
    <LoadError v-if="overview.error" :message="overview.error" @retry="overview.load" />
    <MetricStrip v-else :items="metrics" />

    <div class="overview-grid">
      <section class="sheet traffic">
        <div class="sheet-heading">
          <h2>邮件流量</h2>
          <div class="periods" aria-label="流量时间范围">
            <button v-for="n in [1, 7]" :key="n" :aria-pressed="days === n" @click="days = n">{{ n === 1 ? '24 小时' : '7 天' }}</button>
          </div>
        </div>
        <LoadError v-if="error" :message="error" @retry="loadTraffic" />
        <SeriesChart v-else-if="traffic" title="邮件流量" :times="traffic.buckets.map(b => b.from)" :days="days" :lines="lines" />
        <div v-else class="empty-state"><v-progress-circular indeterminate size="22" color="primary" /></div>
        <div v-if="traffic" class="chart-note">
          <span>入库按邮件数统计，投递按尝试次数统计</span>
          <span>成功投递 P95 <b>{{ traffic.p95DeliveryMilliseconds == null ? '暂无数据' : count(traffic.p95DeliveryMilliseconds) + ' ms' }}</b></span>
        </div>
      </section>

      <section class="sheet inbox">
        <div class="sheet-heading">
          <h2>待处理事项</h2>
          <router-link v-if="canQueue" class="link" to="/delivery">投递中心 <v-icon size="15">mdi-chevron-right</v-icon></router-link>
        </div>
        <p v-if="!data" class="empty-state">{{ overview.busy ? '正在读取告警…' : '暂无告警数据' }}</p>
        <template v-else>
          <component :is="item.to ? 'router-link' : 'div'" v-for="item in overview.alerts" :key="item.title" :to="item.to" class="attention-row">
            <span :class="'tint-' + (item.count ? item.tone : 'slate')"><v-icon size="17">{{ item.icon }}</v-icon></span>
            {{ item.title }}
            <b>{{ count(item.count) }}</b><v-icon v-if="item.to" size="17">mdi-chevron-right</v-icon>
          </component>
          <div class="oldest"><v-icon size="16">mdi-clock-time-four-outline</v-icon>
            {{ data.oldestPendingDeliveryAt ? '最早入队时间 ' + time(data.oldestPendingDeliveryAt) : '当前没有等待投递的邮件' }}
          </div>
        </template>
      </section>

      <section v-if="canQueue" class="sheet jobs">
        <div class="sheet-heading">
          <h2>投递队列 <small v-if="queue">{{ count(queue.totalCount) }} 个任务</small></h2>
          <router-link class="link" to="/delivery?tab=queue">全部任务 <v-icon size="15">mdi-chevron-right</v-icon></router-link>
        </div>
        <LoadError v-if="queueError" :message="queueError" @retry="loadQueue" />
        <v-table v-else class="table-frame">
          <thead><tr><th>发件人</th><th>收件人</th><th>状态</th><th>尝试</th><th>更新时间</th><th>操作</th></tr></thead>
          <tbody>
            <tr v-for="job in queue?.items" :key="job.id">
              <td :title="job.sender">{{ job.sender || '空发件人' }}</td><td :title="job.recipient">{{ job.recipient }}</td>
              <td><StatusPill v-bind="deliveryStatusPresentation(job.status)" /></td><td>{{ job.attempts }}</td>
              <td :title="time(job.updatedAt)">{{ time(job.updatedAt, 'clock') }}</td>
              <td>
                <button class="link" :aria-label="'查看投递详情 ' + job.recipient" @click="detail = job">详情</button>
                <button v-if="inspector.available && job.traceId" class="link ml-2" :aria-label="'追踪邮件 ' + job.recipient" @click="inspector.open(job.traceId)">追踪</button>
              </td>
            </tr>
            <tr v-if="!queue?.items.length"><td colspan="6" class="text-center py-6">{{ queueBusy ? '正在加载…' : '当前投递队列为空' }}</td></tr>
          </tbody>
        </v-table>
        <DeliveryJobDetailDialog :model-value="!!detail" :job="detail" @update:model-value="value => { if (!value) detail = null }" />
      </section>

      <section v-if="data" class="sheet mx" :class="{ full: !canQueue }">
        <div class="sheet-heading">
          <h2>Direct MX 就绪状态</h2>
          <router-link v-if="canDomains" class="link" to="/domains">管理域 <v-icon size="15">mdi-chevron-right</v-icon></router-link>
        </div>
        <div class="mx-grid">
          <div class="ring" :style="{ background: indicator }">
            <div><strong>{{ count(active) }}</strong>启用域</div>
          </div>
          <div class="mx-list">
            <component :is="canDomains ? 'router-link' : 'div'" v-for="item in mx" :key="item.name"
              :to="'/domains?readiness=' + item.status">
              <i :style="{ background: item.color }" />{{ item.name }}<b>{{ count(item.value) }}</b>
            </component>
          </div>
        </div>
        <p class="mx-note">
          <v-icon size="16">mdi-information-outline</v-icon>
          {{ active ? '统计已启用域的最近一次检查结果。检查告警不会阻止外发。' : '启用邮件域并运行 DNS 检查后，这里会显示就绪状态。' }}
        </p>
      </section>
    </div>
  </div>
</template>

<style scoped>
.overview-grid { display: grid; grid-template-columns: minmax(0, 2fr) minmax(300px, 1fr); gap: var(--gap); }
.sheet-heading .link, .jobs .link { font-size: 12.5px; }
.sheet-heading small { color: var(--text-muted); font-weight: 450; margin-left: 7px; }
.traffic, .inbox, .mx { display: flex; flex-direction: column; }
.traffic { --plot-height: clamp(206px, 24vh, 310px); }
.traffic .sheet-heading { margin-bottom: 4px; }
.chart-note, .oldest, .mx-note { border-top: 1px solid var(--border); padding-top: 10px; display: flex; align-items: center; gap: 6px; color: var(--text-muted); font-size: 12px; }
.chart-note { justify-content: space-between; flex-wrap: wrap; margin-top: 8px; }
.chart-note b { margin-left: 5px; color: var(--text-secondary); }
.attention-row { display: flex; align-items: center; gap: 9px; flex: 1; min-height: 44px; padding: 5px 0; font-size: 13px; }
.attention-row + .attention-row { border-top: 1px solid #e8ecf1; }
.attention-row b, .mx-list b { margin-left: auto; font-size: 16px; font-variant-numeric: tabular-nums; }
.attention-row > span { width: 29px; height: 29px; display: grid; place-items: center; border-radius: 7px; }
.attention-row > .v-icon { color: #74839b; }
a.attention-row:hover, .mx-list a:hover { color: var(--color-primary); }
.oldest { margin-top: 8px; }
.jobs td { white-space: nowrap; max-width: clamp(130px, 12vw, 250px); overflow: hidden; text-overflow: ellipsis; }
.jobs :deep(.v-table) { --v-table-row-height: 40px; }
.mx-grid { display: flex; gap: clamp(18px, 2vw, 48px); align-items: center; justify-content: center; flex: 1; padding: 15px 0; }
.ring { width: clamp(106px, 9.7vw, 150px); aspect-ratio: 1; border-radius: 50%; display: grid; place-items: center; }
.ring div { width: 74%; aspect-ratio: 1; border-radius: 50%; display: grid; place-items: center; align-content: center; background: white; font-size: 12px; color: var(--text-muted); }
.ring strong { font-size: 25px; color: var(--text); line-height: 1.3; }
.mx-list { flex: 1; max-width: 215px; font-size: 13px; }
.mx-list > * { display: flex; align-items: center; gap: 8px; padding-block: 5px; }
.mx-list i { width: 8px; height: 8px; border-radius: 50%; }
.mx-note { align-items: flex-start; }
.mx-note .v-icon { margin-top: 2px; }
@media (max-width: 1050px) { .overview-grid { grid-template-columns: minmax(0, 1.7fr) minmax(282px, 1fr); } }
@media (max-width: 820px) { .overview-grid { grid-template-columns: minmax(0, 1fr); } }
</style>
