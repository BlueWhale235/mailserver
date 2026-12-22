<script setup lang="ts">
import { computed, onScopeDispose, ref, watch } from 'vue'
import { api } from '../../src/lib/api'
import type { PerformanceSettings, PerformanceSummary } from '../../src/lib/performance'
import StatusPill from '../../src/components/StatusPill.vue'
import ModuleHeader from '../components/ModuleHeader.vue'
import MetricStrip, { type Metric } from '../components/MetricStrip.vue'
import UtilityPage from '../components/UtilityPage.vue'
import LoadError from '../components/LoadError.vue'
import { count, time } from '../lib/format'
import { useResource } from '../lib/useResource'
import {
  canSummarize, duration, emptyFilters, endpoint, localInput, percent, presets,
  rangeError, recent, summaryQuery, totals,
} from './model'
import ModuleChart from './ModuleChart.vue'
import RankingPanel from './RankingPanel.vue'
import OperationTable from './OperationTable.vue'
import CollectorSettings from './CollectorSettings.vue'

const hours = ref(24)
const range = ref(recent(hours.value))
const custom = ref(false)
const draft = ref({ from: '', to: '' })
const filters = ref(emptyFilters())
const table = ref<InstanceType<typeof OperationTable>>()
const ranking = ref<InstanceType<typeof RankingPanel>>()
const configure = ref(false)
const processes = ref(false)
const now = ref(Date.now())
const timer = window.setInterval(() => { now.value = Date.now() }, 10_000)
onScopeDispose(() => window.clearInterval(timer))
const { data: settings, busy: reading, error: issue, load: readSettings } = useResource(() => api<PerformanceSettings>(endpoint + '/settings'))
const diagnosing = computed(() => !!settings.value?.diagnosticUntil && Date.parse(settings.value.diagnosticUntil) > now.value)
const { data, busy, error, load, reset } = useResource(() => api<PerformanceSummary>(summaryQuery(range.value, 'operation')))
const available = computed(() => canSummarize(range.value))
const report = computed(() => totals(data.value?.rankings ?? []))
const unhealthy = computed(() => data.value?.processes.some(p => p.storageUnavailable || p.droppedAggregates || p.droppedOperations || p.truncatedOperations))
const metrics = computed<Metric[]>(() => {
  const result = report.value
  return [
    { title: '操作次数', value: count(result.calls), tone: 'blue', icon: 'mdi-chart-timeline-variant', caption: count(result.slices.length) + ' 个模块 · ' + count(data.value?.rankings.length) + ' 种操作' },
    { title: '慢操作', value: count(result.slow), tone: 'orange', icon: 'mdi-timer-outline', caption: '占比 ' + percent(result.slow, result.calls) },
    { title: '错误与超时', value: count(result.errors), tone: 'red', icon: 'mdi-alert-circle-outline', caption: '占比 ' + percent(result.errors, result.calls) },
    { title: '平均处理耗时', value: duration(result.average), tone: 'teal', icon: 'mdi-speedometer', caption: '不含传输等待' },
  ]
})
watch(range, () => {
  if (available.value) void load()
  else reset()
}, { immediate: true })
void readSettings()

function choose(value: number) {
  hours.value = value
  range.value = recent(value)
}
function refresh() {
  range.value = hours.value ? recent(hours.value) : { ...range.value }
  void readSettings()
}
function openRange() {
  draft.value = { from: localInput(range.value.from), to: localInput(range.value.to) }
  custom.value = true
}
function applyRange() {
  if (rangeError(draft.value)) return
  range.value = { from: new Date(draft.value.from).toISOString(), to: new Date(draft.value.to).toISOString() }
  hours.value = 0
  custom.value = false
}
function selectModule(value: string) {
  filters.value = { ...filters.value, module: filters.value.module === value ? '' : value, operation: '' }
  void table.value?.reveal()
}
function selectRank(module: string, operation = '') {
  filters.value = { ...emptyFilters(), slowOnly: false, module, operation }
  void table.value?.reveal()
}
function openSettings(showProcesses: boolean) {
  processes.value = showProcesses
  configure.value = true
}
</script>

<template>
  <div class="stack performance">
    <ModuleHeader title="性能分析" scene="performance">
      <StatusPill v-if="settings" :label="settings.enabled ? '采集中' : '采集已关闭'" :tone="settings.enabled ? 'success' : 'neutral'" />
      <span v-if="settings?.enabled">正常采样 {{ count(settings.sampleRate * 100) }}%</span>
      <button v-if="diagnosing" class="link" @click="openSettings(false)">诊断至 {{ time(settings?.diagnosticUntil, 'clock') }}</button>
      <span v-if="hours" :title="time(range.from) + ' – ' + time(range.to)">截至 {{ time(range.to, 'clock') }}</span>
      <button v-else class="link" @click="openRange">{{ time(range.from) }} – {{ time(range.to) }}</button>
      <template #actions>
        <div class="periods" role="group" aria-label="查询时段">
          <button v-for="period in presets" :key="period.hours" :aria-pressed="hours === period.hours" @click="choose(period.hours)">{{ period.label }}</button>
          <button :aria-pressed="!hours" @click="openRange">自定义</button>
        </div>
        <v-btn variant="outlined" prepend-icon="mdi-refresh" :loading="busy || reading || table?.busy || ranking?.busy" @click="refresh">刷新</v-btn>
        <v-btn color="primary" prepend-icon="mdi-tune-variant" :disabled="reading || !settings" @click="openSettings(false)">采集设置</v-btn>
      </template>
    </ModuleHeader>
    <LoadError v-if="issue" :message="issue" @retry="readSettings" />
    <div v-if="!available" class="range-note">
      <v-icon size="18">mdi-calendar-range</v-icon>当前时段超过 30 天，仅查询操作明细。缩短到 30 天内可查看聚合指标和排名。
      <button class="link" @click="openRange">调整时间</button>
    </div>
    <LoadError v-else-if="error" :message="error" @retry="load" />
    <v-progress-linear v-else-if="busy && !data" indeterminate aria-label="正在读取性能指标" />
    <div v-else-if="data" class="stack report" :aria-busy="busy" :inert="busy">
      <div v-if="data.truncated || data.rankings.length >= 100 || unhealthy" class="range-note notice">
        <v-icon size="16">mdi-information-outline</v-icon>
        <span v-if="data.truncated">仅统计最近 20,000 条分钟聚合记录。</span>
        <span v-if="data.rankings.length >= 100">概览仅包含累计耗时最高的 100 种操作。</span>
        <span v-if="unhealthy">采集进程上报过存储异常、丢弃或截断记录。</span>
        <button v-if="settings && unhealthy" class="link" @click="openSettings(true)">查看进程</button>
      </div>
      <MetricStrip :items="metrics" />
      <div class="report-grid">
        <ModuleChart :report="report" :selected="filters.module" @filter="selectModule" />
        <RankingPanel ref="ranking" :operations="data" :range="range" @filter="selectRank" />
      </div>
    </div>
    <OperationTable ref="table" v-model="filters" :range="range" />
  </div>

  <UtilityPage v-model="custom" title="自定义时间" subtitle="按浏览器本地时间查询" scene="performance">
    <form id="performance-range" class="stack" @submit.prevent="applyRange">
      <v-text-field v-model="draft.from" type="datetime-local" label="开始时间" hide-details />
      <v-text-field v-model="draft.to" type="datetime-local" label="结束时间" hide-details />
      <v-alert v-if="rangeError(draft)" type="warning" variant="tonal">{{ rangeError(draft) }}</v-alert>
      <p v-else-if="!canSummarize(draft)" class="muted">超过 30 天时，仅查询操作明细。</p>
      <p v-else class="muted">明细最长可查 90 天，聚合指标和排名最长可查 30 天。查询区间不含结束时间。</p>
    </form>
    <template #actions>
      <v-btn variant="outlined" @click="custom = false">取消</v-btn>
      <v-btn color="primary" variant="flat" type="submit" form="performance-range" :disabled="!!rangeError(draft)">应用时间</v-btn>
    </template>
  </UtilityPage>
  <CollectorSettings v-if="settings" v-model="configure" v-model:settings="settings" :diagnosing="diagnosing" :show-processes="processes" />
</template>

<style scoped>
.performance { --gap: 10px; }
.performance :deep(.module-header) { padding-block: 7px; min-height: 79px; }
.performance :deep(.module-header .flow-art) { height: 65px; width: min(27%, 350px); }
.performance :deep(.header-meta) { gap: 4px 10px; }
.report :deep(.metric) { padding-block: 8px; }
.report :deep(.metric strong) { display: inline; font-size: clamp(19px, 1.55vw, 24px); }
.report :deep(.metric small) { display: inline-block; margin-inline-start: 8px; }
.report :deep(.metric-title) { margin-bottom: 1px; }
.periods button { white-space: nowrap; min-height: 32px; padding-inline: 10px; }
.report[aria-busy=true] { opacity: .55; }
.report-grid { display: grid; grid-template-columns: minmax(358px, 35%) minmax(0,1fr); gap: var(--gap); }
.range-note { display: flex; align-items: center; gap: 5px 9px; flex-wrap: wrap; border-radius: 6px; font-size: 12.5px; color: #38567f; background: #eaf2ff; padding: 9px 13px; }
.notice { color: #87551e; background: #fff3df; }
@media (max-width: 1260px) {
  .performance :deep(.module-header .row-actions) { max-width: 330px; }
  .performance :deep(.module-header .flow-art) { width: 26%; }
  .report-grid { grid-template-columns: minmax(325px, 37%) minmax(0,1fr); }
  .report :deep(.metric) { gap: 8px; padding-inline: 10px; }
  .report :deep(.metric small) { font-size: 11px; margin-inline-start: 5px; }
}
@media (max-width: 1100px) {
  .report :deep(.metric small) { display: block; margin-inline-start: 0; }
  .report :deep(.metric-title) { margin-bottom: 0; }
  .report :deep(.metric) { padding-block: 6px; line-height: 1.4; }
}
@media (max-width: 940px) and (min-width: 761px) { .report-grid { grid-template-columns: minmax(302px, 39%) minmax(0,1fr); } }
@media (max-width: 760px) {
  .report-grid { grid-template-columns: minmax(0,1fr); }
  .performance :deep(.module-header .row-actions) { max-width: none; }
  .performance :deep(.module-header .flow-art) { width: 100%; height: auto; }
  .performance :deep(.header-meta) { gap: 4px 7px; }
  .periods { flex-wrap: wrap; }
  .periods button { padding-inline: 9px; }
}
@media (max-width: 545px) {
  .performance :deep(.module-header .row-actions) { justify-content: space-between; gap: 7px; }
  .periods { width: 100%; }
  .periods button { padding-inline: 5px; flex: 1; }
  .performance :deep(.module-header .v-btn) { flex: 1; }
  .report :deep(.metric > span) { height: 29px; width: 29px; }
  .report :deep(.metric > span .v-icon) { font-size: 18px !important; }
}
@media (max-width: 360px) { .report :deep(.metric > span) { display: none; } }
</style>
