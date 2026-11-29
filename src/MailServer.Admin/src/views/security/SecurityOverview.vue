<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue'
import { api } from '../../lib/api'
import { useAuthStore } from '../../stores/auth'
import TrendChart from '../../components/TrendChart.vue'
import SecurityEventTable from './SecurityEventTable.vue'
import type { SecurityEvent } from './securityEvents'

interface Point { time: string; loginFailures: number; mailQuarantined: number }
const auth = useAuthStore()
const canReview = computed(() => auth.canAnyDomain('domain.quarantine.read'))
const canProtect = computed(() => auth.can('firewall.read'))
const canSeeEvents = computed(() => auth.can('audit.read'))
const pending = ref<number | null>(null)
const hasReviewTask = computed(() => canReview.value && (pending.value ?? 0) > 0)
const enabledRules = ref<number | null>(null)
const protection = ref<boolean | null>(null)
const days = ref(1)
const trend = ref<Point[]>([])
const trendLoading = ref(false)
const trendFailed = ref(false)
const recent = ref<SecurityEvent[]>([])
const recentLoading = ref(false)
const recentFailed = ref(false)
let trendVersion = 0
const series = computed(() => [
  { name: '登录失败', data: trend.value.map(point => point.loginFailures) },
  { name: '邮件隔离', data: trend.value.map(point => point.mailQuarantined) },
])
async function loadTrend() {
  if (!canSeeEvents.value) return
  const version = ++trendVersion
  trendLoading.value = true
  trendFailed.value = false
  try {
    const points = await api<Point[]>(`/security/events/trend?days=${days.value}`)
    if (version === trendVersion) trend.value = points
  } catch {
    if (version === trendVersion) { trend.value = []; trendFailed.value = true }
  } finally {
    if (version === trendVersion) trendLoading.value = false
  }
}
async function loadRecent() {
  recentLoading.value = true
  try { recent.value = (await api<{ items: SecurityEvent[] }>('/security/events?pageSize=5')).items }
  catch { recentFailed.value = true }
  finally { recentLoading.value = false }
}
onMounted(() => {
  if (canReview.value) void api<number>('/quarantine/pending-count').then(count => { pending.value = count }).catch(() => {})
  if (canProtect.value) {
    void api<{ totalCount: number }>('/firewall/rules/search?page=1&pageSize=20&isEnabled=true').then(data => { enabledRules.value = data.totalCount }).catch(() => {})
    void api<{ enabled: boolean }>('/security/connection-protection').then(data => { protection.value = data.enabled }).catch(() => {})
  }
  if (canSeeEvents.value) { void loadTrend(); void loadRecent() }
})
watch(days, loadTrend)
</script>

<template>
  <div class="security-metrics">
    <router-link v-if="canReview" :to="{ name: 'quarantine' }" class="panel security-metric">
      <span class="metric-icon pending"><v-icon>mdi-email-lock-outline</v-icon></span>
      <div><span>待审核邮件</span><strong class="pending-count">{{ pending ?? '—' }}<small v-if="pending !== null"> 封</small></strong></div>
    </router-link>
    <router-link v-if="canProtect" :to="{ name: 'security-firewall' }" class="panel security-metric">
      <span class="metric-icon"><v-icon>mdi-shield-outline</v-icon></span>
      <div><span>已启用 IP 规则</span><strong>{{ enabledRules ?? '—' }}<small v-if="enabledRules !== null"> 条</small></strong></div>
    </router-link>
    <router-link v-if="canProtect" :to="{ name: 'security-protection' }" class="panel security-metric">
      <span class="metric-icon protected"><v-icon>mdi-shield-check-outline</v-icon></span>
      <div><span>连接与登录保护</span><strong :class="{ 'protection-on': protection }">{{ protection === null ? '—' : protection ? '已启用' : '已停用' }}</strong></div>
    </router-link>
  </div>
  <div v-if="hasReviewTask || canSeeEvents" class="security-overview-grid" :class="{ 'with-tasks': hasReviewTask && canSeeEvents }">
    <section v-if="canSeeEvents" class="panel security-panel">
      <div class="overview-heading">
        <h2>安全事件趋势</h2>
        <v-btn-toggle v-model="days" density="compact" mandatory color="primary" aria-label="趋势时间范围">
          <v-btn :value="1">最近 24 小时</v-btn><v-btn :value="7">最近 7 天</v-btn>
        </v-btn-toggle>
      </div>
      <v-progress-linear v-if="trendLoading" indeterminate />
      <p v-if="trendFailed" class="text-medium-emphasis py-8">安全事件趋势加载失败。</p>
      <TrendChart v-else title="安全事件趋势" :times="trend.map(point => point.time)" :series="series" unit="次" compact />
    </section>
    <section v-if="hasReviewTask" class="panel security-panel">
      <h2>待处理</h2>
      <div class="review-task">
        <v-icon>mdi-email-outline</v-icon>
        <strong>隔离邮件待审核</strong>
        <v-btn color="primary" :to="{ name: 'quarantine' }">前往审核</v-btn>
      </div>
    </section>
  </div>
  <section v-if="canSeeEvents" class="panel security-panel">
    <div class="overview-heading mb-3">
      <h2>最近安全事件</h2>
      <v-btn variant="text" color="primary" :to="{ name: 'security-events' }">查看全部</v-btn>
    </div>
    <SecurityEventTable :rows="recent" :loading="recentLoading" :failed="recentFailed" compact />
  </section>
</template>

<style scoped>
.security-metrics { display: grid; grid-template-columns: repeat(auto-fit, minmax(min(220px, 100%), 1fr)); gap: 16px; margin-bottom: 18px; }
.security-metrics:empty { display: none; }
.security-metric { display: flex; align-items: center; gap: 16px; padding: 18px; color: var(--text); }
.security-metric:hover { border-color: var(--color-primary) !important; }
.metric-icon { display: grid; place-items: center; width: 48px; height: 48px; flex: none; border-radius: 10px; background: var(--bg-app); color: var(--text-secondary); }
.metric-icon.pending { background: #fff3db; color: #a86608; }
.metric-icon.protected { background: #e8f7f0; color: #11865c; }
.security-metric strong { display: block; margin-top: 3px; font-size: 26px; }
.security-metric small { font-size: 16px; }
.pending-count { color: #a86608; }
.protection-on { color: #11865c; }
.security-overview-grid { display: grid; gap: 16px; margin-bottom: 18px; }
.security-overview-grid.with-tasks { grid-template-columns: minmax(0, 2fr) minmax(0, 1fr); }
.overview-heading, .review-task { display: flex; align-items: center; flex-wrap: wrap; gap: 12px; justify-content: space-between; }
h2 { margin: 0; font-size: 17px; }
.review-task { justify-content: flex-start; margin-top: 20px; }
.review-task .v-btn { margin-inline-start: auto; }
@media (max-width: 1100px) { .security-overview-grid.with-tasks { grid-template-columns: 1fr; } }
</style>
