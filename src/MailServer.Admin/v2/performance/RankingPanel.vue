<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { api } from '../../src/lib/api'
import type { PerformanceSummary, Ranking, RankingKind } from '../../src/lib/performance'
import { useResource } from '../lib/useResource'
import { count } from '../lib/format'
import UtilityPage from '../components/UtilityPage.vue'
import LoadError from '../components/LoadError.vue'
import RankTable from './RankTable.vue'
import { duration, moduleInfo, precise, rankingKinds, summaryQuery, type Range, type SortField } from './model'

const props = defineProps<{ operations: PerformanceSummary; range: Range }>()
const emit = defineEmits<{ filter: [module: string, operation?: string] }>()
const kind = ref<RankingKind>('operation')
const sort = ref<{ by: SortField; desc: boolean }>({ by: 'totalMilliseconds', desc: true })
const expandedSort = ref({ ...sort.value })
const all = ref(false)
const selected = ref<Ranking | null>(null)
const search = ref('')
const { data, busy, error, load, reset } = useResource(() => api<PerformanceSummary>(summaryQuery(props.range, kind.value)))
const current = computed(() => kind.value === 'operation' ? props.operations : data.value)
const info = computed(() => rankingKinds.find(r => r.kind === kind.value)!)
const template = computed(() => current.value?.sql.find(t => t.fingerprint === selected.value?.name))
const results = computed(() => {
  const key = search.value?.trim().toLowerCase() || ''
  return (current.value?.rankings ?? []).filter(row => !key || [row.name, moduleInfo(row.module).name,
    current.value?.sql.find(s => s.fingerprint === row.name)?.template].some(value => value?.toLowerCase().includes(key)))
})
watch([kind, () => props.range], () => {
  reset()
  search.value = ''
  if (kind.value !== 'operation') void load()
})
function select(row: Ranking) {
  if (kind.value !== 'operation') selected.value = row
  else filter(row)
}
function filter(row: Ranking) {
  all.value = false
  selected.value = null
  emit('filter', row.module, kind.value === 'operation' ? row.name : undefined)
}
defineExpose({ busy })
</script>

<template>
  <section class="panel rankings">
    <div class="panel-head">
      <h2>耗时排名</h2>
      <div class="periods" role="group" aria-label="排名类型">
        <button v-for="item in rankingKinds" :key="item.kind" :aria-pressed="item.kind === kind" @click="kind = item.kind">{{ item.name }}</button>
      </div>
      <button class="link" :disabled="!current?.rankings.length" @click="search = ''; expandedSort = { ...sort }; all = true">
        全部排名<v-icon size="16">mdi-chevron-right</v-icon>
      </button>
    </div>
    <LoadError v-if="error" :message="error" @retry="load" />
    <v-progress-linear v-else-if="busy" indeterminate aria-label="读取耗时排名" />
    <p v-else-if="!current?.rankings.length" class="empty">所选时段没有{{ info.name }}聚合数据</p>
    <template v-else>
      <RankTable v-model="sort" :kind="kind" :rows="current.rankings" :templates="current.sql" compact @select="select" />
      <footer>
        <span>{{ info.unit }} · 分位值为估算值</span>
        <span v-if="current.truncated || current.rankings.length >= 100" class="limited">仅含部分聚合记录</span>
        <span v-else>{{ kind === 'operation' ? '选择操作可筛选明细' : '选择名称查看详情' }}</span>
      </footer>
    </template>
  </section>

  <UtilityPage v-model="all" :title="info.name + '耗时排名'" :width="860" scene="performance"
    :subtitle="'共 ' + count(current?.rankings.length) + ' 项 · 按' + info.unit + '统计'">
    <template #tools>
      <div class="tools">
        <v-text-field v-model="search" :placeholder="kind === 'sql' ? '搜索模块、SQL 模板或指纹' : '搜索模块或名称'"
          aria-label="搜索排名" prepend-inner-icon="mdi-magnify" clearable hide-details @click:clear="search = ''" />
        <span class="muted">匹配 {{ count(results.length) }} 项</span>
      </div>
    </template>
    <div class="stack">
      <p class="hint">按分钟聚合，错误包含超时。P50、P95、P99 是根据直方图估算的耗时上界，可能高于实测最大值。</p>
      <p v-if="current?.truncated || (current?.rankings.length ?? 0) >= 100" class="limited">
        {{ current?.truncated ? '仅统计最近 20,000 条分钟聚合记录。' : '' }}
        {{ (current?.rankings.length ?? 0) >= 100 ? '仅显示累计耗时最高的 100 项。' : '' }}
      </p>
      <div v-if="current && results.length" class="table-frame">
        <RankTable v-model="expandedSort" :rows="results" :kind="kind" :templates="current.sql" @select="select" />
      </div>
      <p v-else class="empty">未找到匹配的排名</p>
    </div>
  </UtilityPage>

  <UtilityPage :model-value="!!selected" :title="info.name + '耗时详情'" :width="510" scene="performance"
    :subtitle="selected && moduleInfo(selected.module).name || ''" @update:model-value="selected = null">
    <div v-if="selected" class="stack">
      <h3>{{ selected.name }}</h3>
      <pre v-if="kind === 'sql'">{{ template?.template ?? '未保留 SQL 模板' }}</pre>
      <dl>
        <div><dt>执行次数</dt><dd>{{ count(selected.count) }}</dd></div>
        <div><dt>慢{{ info.name }}</dt><dd>{{ count(selected.slow) }}</dd></div>
        <div><dt>错误与超时</dt><dd>{{ count(selected.errors) }}</dd></div>
        <div><dt>累计耗时</dt><dd>{{ precise(selected.totalMilliseconds) }}</dd></div>
        <div><dt>平均耗时</dt><dd>{{ precise(selected.count ? selected.totalMilliseconds / selected.count : null) }}</dd></div>
        <div><dt>最大耗时</dt><dd>{{ precise(selected.maximumMilliseconds) }}</dd></div>
        <div v-for="p in (['p50', 'p95', 'p99'] as const)" :key="p"><dt>{{ p.toUpperCase() }} 估算</dt><dd>{{ duration(selected[p]) }}</dd></div>
      </dl>
      <p class="hint">{{ kind === 'sql' ? 'SQL 耗时只统计客户端执行时间。' : '阶段耗时包含子阶段，嵌套阶段不能直接相加。' }}下方入口按模块查看已保留的操作，具体{{ info.name }}可在操作详情里核对。</p>
    </div>
    <template #actions>
      <v-btn v-if="selected" color="primary" variant="flat" @click="filter(selected)">查看 {{ moduleInfo(selected.module).name }} 的操作</v-btn>
    </template>
  </UtilityPage>
</template>

<style scoped>
.rankings { display: flex; flex-direction: column; min-width: 0; }
.panel-head { padding-block: 7px; gap: 7px 14px; }
.panel-head .link { margin-left: auto; font-size: 12.5px; }
.link:disabled { color: var(--text-muted); cursor: default; }
footer { padding: 5px 15px 7px; display: flex; justify-content: space-between; gap: 4px 8px; flex-wrap: wrap; margin-top: auto; color: var(--text-muted); font-size: 12px; }
.limited { color: #98570d; }
.empty { margin: auto; padding: 30px 10px; font-size: 13px; text-align: center; color: var(--text-secondary); }
.tools { display: flex; align-items: center; gap: 12px; flex: none; font-size: 13px; padding: 13px var(--page-pad); background: #f8faff; border-bottom: 1px solid var(--border); }
.tools .v-input { flex: 1; }
h3, pre { overflow-wrap: anywhere; }
pre { padding: 12px 14px; font-size: 13px; border-radius: 6px; white-space: pre-wrap; color: #24447d; background: #f0f5ff; }
dl { display: grid; grid-template-columns: repeat(3, minmax(0,1fr)); gap: 1px; border: 1px solid var(--border); background: var(--border); border-radius: 6px; overflow: hidden; }
dl div { padding: 10px; background: white; }
dt, .hint { font-size: 12.5px; color: var(--text-secondary); }
dd { margin: 0; font-weight: 600; overflow-wrap: anywhere; font-variant-numeric: tabular-nums; }
@media (max-width: 540px) {
  .panel-head { gap: 6px; }
  .periods button { padding-inline: 8px; }
  footer { padding-inline: 10px; font-size: 11px; }
  dl { grid-template-columns: repeat(2, minmax(0,1fr)); }
}
</style>
