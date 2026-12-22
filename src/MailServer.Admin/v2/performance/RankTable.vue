<script setup lang="ts">
import { computed } from 'vue'
import type { Ranking, RankingKind, SqlTemplate } from '../../src/lib/performance'
import { count } from '../lib/format'
import { duration, moduleInfo, portion, precise, sortRanks, type SortField } from './model'

const props = defineProps<{ rows: Ranking[]; kind: RankingKind; templates: SqlTemplate[]; compact?: boolean }>()
const sort = defineModel<{ by: SortField; desc: boolean }>({ required: true })
defineEmits<{ select: [row: Ranking] }>()
const columns: { key: SortField; title: string; full?: boolean }[] = [
  { key: 'count', title: '次数' }, { key: 'slow', title: '慢' }, { key: 'errors', title: '错误' },
  { key: 'totalMilliseconds', title: '累计耗时' }, { key: 'p50', title: 'P50', full: true },
  { key: 'p95', title: 'P95' }, { key: 'p99', title: 'P99', full: true }, { key: 'maximumMilliseconds', title: '最大', full: true },
]
const fields = computed(() => columns.filter(c => !props.compact || !c.full))
const visible = computed(() => {
  const sorted = sortRanks(props.rows, sort.value.by, sort.value.desc)
  return props.compact ? sorted.slice(0, 4) : sorted
})
const max = computed(() => Math.max(0, ...props.rows.map(r => r.totalMilliseconds)))
function change(key: SortField) {
  sort.value = { by: key, desc: sort.value.by === key ? !sort.value.desc : true }
}
function sqlName(row: Ranking) {
  return props.templates.find(t => t.fingerprint === row.name)?.template || row.name
}
const numeric = (key: SortField) => ['count', 'slow', 'errors'].includes(key)
</script>

<template>
  <div class="rank-scroll" :class="{ compact }">
    <div v-if="!compact" class="sort-mobile">
      <v-select :model-value="sort.by" :items="columns" item-value="key" label="排序依据" hide-details
        @update:model-value="key => { if (key) sort = { by: key, desc: true } }" />
      <v-btn variant="outlined" :prepend-icon="sort.desc ? 'mdi-arrow-down' : 'mdi-arrow-up'" @click="change(sort.by)">{{ sort.desc ? '降序' : '升序' }}</v-btn>
    </div>
    <table>
      <thead><tr>
        <th scope="col">{{ kind === 'operation' ? '操作名称' : kind === 'stage' ? '阶段名称' : 'SQL 模板' }}</th>
        <th v-for="col in fields" :key="col.key" scope="col" :class="col.key"
          :aria-sort="sort.by === col.key ? (sort.desc ? 'descending' : 'ascending') : undefined">
          <button :title="col.title + '排序'" @click="change(col.key)">
            {{ col.title }}<v-icon v-if="col.key === sort.by" size="13">{{ sort.desc ? 'mdi-arrow-down' : 'mdi-arrow-up' }}</v-icon>
          </button>
        </th>
      </tr></thead>
      <tbody>
        <tr v-for="row in visible" :key="row.module + ':' + row.name">
          <td>
            <button class="name" :title="moduleInfo(row.module).name + ' · ' + (kind === 'sql' ? sqlName(row) : row.name)" @click="$emit('select', row)">
              <i :style="{ background: moduleInfo(row.module).color }" />
              <span>{{ kind === 'sql' ? sqlName(row) : row.name }}</span>
              <small>{{ moduleInfo(row.module).name }}<template v-if="kind === 'sql'"> · {{ row.name }}</template></small>
            </button>
          </td>
          <td v-for="col in fields" :key="col.key" :class="[col.key, { emphasis: row[col.key] }]" :data-label="col.title"
            :title="numeric(col.key) ? count(row[col.key]) : precise(row[col.key])">
            <div v-if="col.key === 'totalMilliseconds'" class="bar"><i :style="{ width: portion(row.totalMilliseconds, max) + '%' }" /></div>
            <span>{{ numeric(col.key) ? count(row[col.key]) : duration(row[col.key]) }}</span>
          </td>
        </tr>
      </tbody>
    </table>
  </div>
</template>

<style scoped>
.rank-scroll { overflow-x: auto; scrollbar-width: thin; container-type: inline-size; }
.sort-mobile { display: none; }
table { width: 100%; text-align: right; border-spacing: 0; font-size: 12.5px; line-height: 1.35; font-variant-numeric: tabular-nums; white-space: nowrap; }
th { background: #f5f7fa; color: #41516a; height: 29px; font-weight: 540; font-size: 12px; }
th, td { padding: 0 8px; }
th:first-child, td:first-child { padding-left: 15px; text-align: left; width: 100%; }
th:last-child, td:last-child { padding-right: 15px; }
th button { padding-block: 5px; white-space: nowrap; }
th[aria-sort], th button:hover { color: var(--color-primary); }
td { position: relative; height: 46px; }
.compact td { height: 37px; }
.compact .name { display: flex; gap: 6px; align-items: center; min-width: 0; }
.compact .name i { flex: none; }
.compact .name span { min-width: 0; flex: 1; }
.compact .name small { min-width: auto; width: auto; max-width: 40%; color: #687993; }
tr + tr td { border-top: 1px solid #ecf0f5; }
tr:hover td { background: #f8fbff; }
.name { display: grid; grid-template-columns: auto minmax(0,1fr); column-gap: 7px; align-items: center; width: 100%; text-align: left; }
.name i { width: 8px; height: 8px; border-radius: 3px; }
.name span, .name small { overflow: hidden; white-space: nowrap; text-overflow: ellipsis; width: 0; min-width: 100%; }
.name span { font-weight: 560; color: var(--text); }
.name small { grid-column: 2; color: var(--text-muted); font-size: 11px; }
.name:hover span { text-decoration: underline; color: var(--color-primary); }
.totalMilliseconds { min-width: 104px; }
.bar { position: absolute; inset: 25% 3px; pointer-events: none; }
.bar i { display: block; height: 100%; border-radius: 3px; background: #e1edff; }
td span { position: relative; }
td.totalMilliseconds { color: #2255b2; font-weight: 600; }
.errors.emphasis { color: #bb3933; }
.slow.emphasis { color: #9b5b0e; }
@container (max-width: 690px) {
  .compact th, .compact td { padding-inline: 6px; }
  .compact th:first-child, .compact td:first-child { padding-left: 11px; }
  .compact th:last-child, .compact td:last-child { padding-right: 11px; }
  .compact .totalMilliseconds { min-width: 83px; }
}
@container (max-width: 600px) {
  .compact .name { display: grid; column-gap: 5px; row-gap: 0; }
  .compact .name span, .compact .name small { min-width: 100%; width: 0; }
}
@container (max-width: 485px) {
  .compact :is(.slow, .errors) { display: none; }
  .compact td { font-size: 12px; }
  .compact .name { column-gap: 4px; }
}
@container (max-width: 355px) { .compact .count { display: none; } }
@container (max-width: 760px) {
  .sort-mobile { display: flex; gap: 10px; align-items: center; padding: 12px; background: #f6f9fd; }
  .sort-mobile .v-select { flex: 1; }
  .rank-scroll:not(.compact) table, .rank-scroll:not(.compact) tbody { display: block; }
  .rank-scroll:not(.compact) thead { display: none; }
  .rank-scroll:not(.compact) tr { display: grid; grid-template-columns: repeat(4,minmax(0,1fr)); gap: 8px 4px; padding: 10px 9px; border-top: 1px solid var(--border); }
  .rank-scroll:not(.compact) td { height: auto; border: 0; text-align: left; padding-inline: 4px; white-space: normal; min-width: 0; overflow-wrap: anywhere; }
  .rank-scroll:not(.compact) td::before { content: attr(data-label); display: block; color: var(--text-muted); font-size: 11px; margin-bottom: 1px; }
  .rank-scroll:not(.compact) td:first-child { grid-column: 1/-1; }
  .rank-scroll:not(.compact) .name span { width: auto; font-size: 13px; color: var(--color-primary-strong); white-space: normal; line-height: 1.5; }
  .rank-scroll:not(.compact) .bar { display: none; }
}
@container (max-width: 350px) {
  .rank-scroll:not(.compact) tr { grid-template-columns: repeat(2,minmax(0,1fr)); }
}
</style>
