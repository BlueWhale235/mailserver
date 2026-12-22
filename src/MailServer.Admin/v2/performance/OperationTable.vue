<script setup lang="ts">
import { computed, onScopeDispose, ref, shallowRef, watch } from 'vue'
import { api } from '../../src/lib/api'
import type { Operation, OperationPage } from '../../src/lib/performance'
import StatusPill from '../../src/components/StatusPill.vue'
import { count, time } from '../lib/format'
import { waitForPageExits } from '../lib/pageMotion'
import UtilityPage from '../components/UtilityPage.vue'
import LoadError from '../components/LoadError.vue'
import OperationDetail from './OperationDetail.vue'
import {
  advancedKeys, duration, emptyFilters, filterError, moduleInfo, moduleOptions, operationQuery,
  phases, precise, state, statusOptions, type Filters, type Range,
} from './model'

const props = defineProps<{ range: Range }>()
const filters = defineModel<Filters>({ required: true })
const root = ref<globalThis.HTMLElement>()
const advanced = ref(false)
const draft = ref(emptyFilters())
const chips = computed(() => advancedKeys.filter(field => filters.value[field.key]))
const selected = ref('')
const items = shallowRef<Operation[]>([])
const cursor = ref<string | null>(null)
const busy = ref(false)
const error = ref('')
let generation = 0
onScopeDispose(() => { ++generation })

async function load(append = false) {
  if (append && (busy.value || !cursor.value)) return
  const request = ++generation
  if (!append) {
    items.value = []
    cursor.value = null
  }
  busy.value = true
  error.value = ''
  try {
    const page = await api<OperationPage>(operationQuery(props.range, filters.value, cursor.value))
    if (generation !== request) return
    items.value = append ? [...items.value, ...page.items] : page.items
    cursor.value = page.nextCursor
  } catch (cause) {
    if (generation === request) error.value = cause instanceof Error ? cause.message : '读取操作失败'
  } finally {
    if (generation === request) busy.value = false
  }
}
watch([() => props.range, filters], () => void load(), { immediate: true, deep: true })
function apply() {
  const values = { ...draft.value }
  for (const { key } of advancedKeys) values[key] = values[key].trim()
  if (filterError(values)) return
  filters.value = values
  advanced.value = false
}
async function reveal() {
  await waitForPageExits()
  const top = root.value?.getBoundingClientRect().top ?? 0
  if (top > window.innerHeight - 230 || top < 60) root.value?.scrollIntoView({ block: 'start' })
}
function trace(traceId: string) {
  filters.value = { ...emptyFilters(), slowOnly: false, traceId }
  void reveal()
}
defineExpose({ busy, reveal })
</script>

<template>
  <section ref="root" class="panel records" aria-label="操作明细">
    <div class="table-toolbar">
      <h2>操作明细</h2>
      <div class="periods" role="group" aria-label="明细类型">
        <button :aria-pressed="filters.slowOnly" @click="filters.slowOnly = true">仅慢操作</button>
        <button :aria-pressed="!filters.slowOnly" @click="filters.slowOnly = false">全部采样</button>
      </div>
      <v-select v-model="filters.module" :items="moduleOptions" aria-label="筛选模块" hide-details />
      <v-select v-model="filters.status" :items="statusOptions" aria-label="筛选状态" hide-details />
      <v-btn variant="outlined" prepend-icon="mdi-filter-variant" @click="draft = { ...filters }; advanced = true">高级筛选{{ chips.length ? ' (' + chips.length + ')' : '' }}</v-btn>
      <v-btn variant="text" @click="filters = emptyFilters()">重置</v-btn>
    </div>
    <div v-if="chips.length" class="chips">
      <button v-for="field in chips" :key="field.key" :title="'移除' + field.title" @click="filters[field.key] = ''">
        {{ field.title }} · {{ filters[field.key] }}{{ field.key === 'minimumMilliseconds' ? ' ms' : '' }}<v-icon size="14">mdi-close</v-icon>
      </button>
    </div>
    <div v-if="items.length" class="table-wrap">
      <table>
        <thead><tr>
          <th>开始时间 <v-icon size="13">mdi-arrow-down</v-icon></th>
          <th>模块</th><th>操作 / 追踪 ID</th><th>状态</th><th>总耗时</th>
          <th><i class="dot processing" /> 处理 <i class="dot waiting" /> 等待</th>
          <th>SQL 次数 / 耗时</th><th>操作</th>
        </tr></thead>
        <tbody>
          <tr v-for="row in items" :key="row.id" :class="{ selected: selected === row.id }">
            <td class="start"><time :datetime="row.startedAt">{{ time(row.startedAt, 'clock') }}</time><small>{{ time(row.startedAt, 'date') }}</small></td>
            <td class="module"><i class="dot" :style="{ background: moduleInfo(row.module).color }" /> {{ moduleInfo(row.module).name }}</td>
            <td class="operation">
              <button class="link" :title="row.name" @click="selected = row.id">{{ row.name }}</button>
              <small :title="row.traceId">{{ row.traceId }}</small>
            </td>
            <td class="status">
              <StatusPill v-bind="state(row.status)" />
              <span v-if="row.slow" class="slow">慢</span>
              <v-icon v-if="row.truncated" size="16" color="warning" title="阶段详情已截断" aria-label="阶段详情已截断">mdi-alert-circle-outline</v-icon>
            </td>
            <td class="elapsed" :title="precise(row.durationMilliseconds)"><b>{{ duration(row.durationMilliseconds) }}</b></td>
            <td class="phases">
              <div class="strip" :class="{ empty: row.durationMilliseconds <= 0 }" :title="'处理 ' + precise(row.processingMilliseconds) + ' · 等待 ' + precise(phases(row).wait)">
                <i class="processing" :style="{ width: phases(row).processing + '%' }" />
              </div>
              <div class="readout"><span>{{ duration(row.processingMilliseconds) }}</span><span>{{ duration(phases(row).wait) }}</span></div>
            </td>
            <td class="sql" :title="precise(row.sqlMilliseconds)"><b>{{ count(row.sqlCount) }}</b> 次 <span> / {{ duration(row.sqlMilliseconds) }}</span></td>
            <td class="action"><v-btn size="small" variant="outlined" @click="selected = row.id">详情</v-btn></td>
          </tr>
        </tbody>
      </table>
    </div>
    <LoadError v-if="error" :message="error" @retry="load(!!cursor)" />
    <v-progress-linear v-else-if="busy && !items.length" indeterminate aria-label="读取操作明细" />
    <div v-else-if="!items.length" class="empty-state">
      <v-icon size="31">mdi-text-search</v-icon>
      <h3>没有符合条件的{{ filters.slowOnly ? '慢操作' : '操作记录' }}</h3>
      <p>可调整筛选条件或时间范围。正常操作只按采样率保留明细。</p>
      <button v-if="filters.slowOnly" class="link" @click="filters.slowOnly = false">查看全部采样</button>
    </div>
    <div v-if="items.length" class="table-footer">
      <span>已显示 {{ count(items.length) }} 条{{ cursor ? '' : ' · 已全部加载' }}</span>
      <v-btn v-if="cursor && !error" size="small" variant="outlined" :loading="busy" @click="load(true)">加载更多</v-btn>
      <button v-if="items.length > 12" class="link" @click="root?.scrollIntoView()">回到列表顶部 <v-icon size="14">mdi-arrow-up</v-icon></button>
    </div>
  </section>

  <UtilityPage v-model="advanced" title="高级筛选" scene="operations" :width="450" subtitle="只筛选操作明细，保留当前统计范围">
    <form id="performance-filter" class="filters" @submit.prevent="apply">
      <v-select v-model="draft.module" label="模块" :items="moduleOptions" hide-details />
      <v-select v-model="draft.status" label="状态" :items="statusOptions" hide-details />
      <v-text-field v-for="field in advancedKeys" :key="field.key" v-model="draft[field.key]"
        :label="field.title" :hint="field.hint" persistent-hint autocomplete="off" class="full"
        :inputmode="field.key === 'minimumMilliseconds' ? 'decimal' : ['messageId', 'deliveryJobId'].includes(field.key) ? 'numeric' : 'text'" />
      <v-checkbox v-model="draft.slowOnly" class="full" label="仅查看慢操作" hide-details />
      <v-alert v-if="filterError(draft)" type="warning" variant="tonal" class="full">{{ filterError(draft) }}</v-alert>
    </form>
    <template #actions>
      <v-btn variant="text" @click="draft = emptyFilters()">重置</v-btn>
      <v-btn variant="outlined" @click="advanced = false">取消</v-btn>
      <v-btn color="primary" variant="flat" type="submit" form="performance-filter" :disabled="!!filterError(draft)">应用筛选</v-btn>
    </template>
  </UtilityPage>
  <OperationDetail v-model="selected" @trace="trace" />
</template>

<style scoped>
.records { font-size: 13px; container-type: inline-size; }
.records .table-toolbar { padding-block: 9px; }
.table-toolbar h2 { font-size: 15px; margin-right: auto; }
.table-toolbar .v-select { flex: 0 1 145px; }
.table-toolbar .periods { margin-right: 4px; }
.table-toolbar .periods button { min-height: 32px; }
.chips { padding: 0 15px 11px; display: flex; flex-wrap: wrap; gap: 6px; }
.chips button { display: flex; align-items: center; gap: 5px; padding: 4px 6px 4px 9px; border-radius: 5px; font-size: 12px; color: var(--color-primary-strong); background: var(--color-primary-soft); overflow-wrap: anywhere; }
.chips button:hover { background: #e1edff; }
.table-wrap { overflow: auto; }
table { width: 100%; border-spacing: 0; white-space: nowrap; text-align: left; line-height: 1.4; font-size: 13px; }
th { font-weight: 570; color: #394962; font-size: 12.5px; background: #f5f7fa; }
td, th { padding: 6px 13px; }
th:first-child, td:first-child { padding-left: 16px; }
th:last-child, td:last-child { text-align: right; padding-right: 16px; }
tr + tr td { border-top: 1px solid #e4e9f0; }
tbody tr:hover, tr.selected { background: #f6f9ff; }
.dot { width: 8px; height: 8px; border-radius: 3px; display: inline-block; margin-right: 2px; }
.processing { background: #5888ed; }
.waiting, .strip { background: #f2b745; }
.waiting { margin-left: 8px; }
.operation { width: 26%; }
.operation button, .operation small { display: block; width: 0; min-width: 100%; overflow: hidden; white-space: nowrap; text-align: left; text-overflow: ellipsis; }
td small { display: block; margin-top: 2px; color: var(--text-muted); font-size: 11.5px; }
.operation small { font-family: Consolas, ui-monospace, monospace; }
.slow { border-radius: 4px; background: #fff1d5; color: #985e0b; font-size: 11px; padding: 2px 5px; margin-left: 5px; }
.strip { height: 5px; border-radius: 3px; width: 100%; overflow: hidden; }
.strip.empty { background: #dde6ef; }
.strip i { display: block; height: 100%; }
.readout { font-size: 11.5px; color: var(--text-secondary); display: flex; gap: 12px; justify-content: space-between; margin-top: 4px; }
.phases { width: 16%; }
.sql span { color: var(--text-secondary); }
.action .v-btn { height: 26px; padding-inline: 8px; }
.filters { display: grid; grid-template-columns: repeat(2, minmax(0,1fr)); gap: 14px 12px; }
@media (max-width: 1270px) { td, th { padding-inline: 8px; } .operation { width: 21%; } }
@container (max-width: 824px) {
  .table-toolbar .v-select { flex: 1 1 116px; }
  table, tbody { display: block; }
  thead { display: none; }
  tbody tr { display: grid; gap: 4px 12px; grid-template-columns: minmax(0,1fr) auto auto auto; grid-template-areas: 'operation module status action' 'operation start elapsed sql' 'phases phases phases phases'; align-items: center; border-top: 1px solid var(--border); padding: 8px 12px; }
  tr td, tr td:first-child, tr td:last-child { padding: 0; width: auto; }
  tr + tr td { border: 0; }
  .operation { grid-area: operation; width: auto; }
  .module { grid-area: module; font-size: 12px; }
  .status { grid-area: status; }
  .start { grid-area: start; display: flex; flex-direction: row-reverse; justify-content: start; gap: 5px; align-items: baseline; font-size: 12px; }
  .elapsed { grid-area: elapsed; }
  .sql { grid-area: sql; font-size: 12px; text-align: right; }
  .sql::before { content: 'SQL '; color: var(--text-secondary); }
  .action { grid-area: action; }
  .phases { grid-area: phases; display: flex; gap: 10px; align-items: center; width: auto; }
  .readout { margin-top: 0; gap: 8px; }
  .readout span:first-child::before { content: '处理 '; }
  .readout span:last-child::before { content: '等待 '; }
}
@container (max-width: 728px) {
  .table-toolbar { display: grid; grid-template-columns: repeat(2, minmax(0,1fr)); }
  .table-toolbar .periods { justify-self: end; margin-right: 0; }
  .table-toolbar .periods button { padding-inline: 7px; }
  .table-toolbar .v-select { max-width: none; }
}
@container (max-width: 550px) {
  tbody tr { grid-template-columns: minmax(0,1fr) auto auto; grid-template-areas: 'module status action' 'operation operation operation' 'start start elapsed' 'phases phases phases' 'sql sql sql'; gap: 4px; }
  .elapsed { text-align: right; }
  .sql { text-align: left; font-size: 11.5px; }
  .operation button { font-size: 14px; }
}
@container (max-width: 357px) {
  .table-toolbar .periods button { padding-inline: 5px; font-size: 11.5px; }
}
</style>
