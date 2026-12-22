<script setup lang="ts">
import { computed, ref } from 'vue'
import type { OperationDetail, Stage } from '../../src/lib/performance'
import StatusPill from '../../src/components/StatusPill.vue'
import { count } from '../lib/format'
import { duration, percent, precise, state, timeline } from './model'

const props = defineProps<{ detail: OperationDetail }>()
const elapsed = computed(() => props.detail.operation.durationMilliseconds)
const stages = computed(() => timeline(props.detail.stages, elapsed.value))
const queries = computed(() => stages.value.filter(s => s.sqlFingerprint))
const templates = computed(() => new Map(props.detail.sql.map(item => [item.fingerprint, item])))
const sql = ref(false)
const help = ref(false)
const expanded = ref('')
const type = (stage: Stage) => stage.sqlFingerprint ? 'sql' : stage.category === 'wait' ? 'wait' : 'processing'
const hasError = (stage: Stage) => !!stage.errorType || ['error', 'timeout'].includes(stage.status)
const stageType = { processing: '处理', wait: '等待', sql: 'SQL' }
</script>

<template>
  <section class="timing" aria-label="阶段耗时">
    <header>
      <button :aria-pressed="!sql" @click="sql = false">阶段时间线 <span>{{ count(stages.length) }}</span></button>
      <button :aria-pressed="sql" @click="sql = true">SQL 明细 <span>{{ count(queries.length) }}</span></button>
      <button class="help" :aria-expanded="help" @click="help = !help"><v-icon size="15">mdi-help-circle-outline</v-icon> 耗时口径</button>
    </header>
    <div v-if="help" class="guide">
      <div><strong>处理与等待</strong>处理耗时扣除了上传和响应等待。投递前的排队与重试退避单独记录。</div>
      <div><strong>阶段与自身</strong>阶段耗时包含子阶段，自身耗时扣除直接子阶段的时间并集。嵌套和并行耗时不能累加。</div>
      <div><strong>SQL</strong>累计 SQL 只统计客户端执行时间，时间线还包括读取过程。database.open 也可能从连接池中取用连接。</div>
    </div>
    <template v-if="!sql">
      <div class="legend">
        <span v-for="(name, key) in stageType" :key="key"><i :class="key" />{{ name }}</span>
        <span v-if="stages.some(hasError)"><i class="failed" />异常</span>
        <span class="hint">选择阶段查看细节</span>
      </div>
      <div v-if="stages.length" class="waterfall">
        <div class="grid labels">
          <span>阶段</span>
          <div class="scale"><span v-for="n in [0, 1, 2]" :key="n">{{ duration(n * elapsed / 2) }}</span></div>
          <span>耗时</span><span>自身</span><span>状态</span>
        </div>
        <div v-for="stage in stages" :key="stage.id" class="stage" :class="{ problem: hasError(stage) }">
          <button class="grid" :aria-expanded="expanded === stage.id" @click="expanded = expanded === stage.id ? '' : stage.id">
            <span class="name" :style="{ paddingLeft: Math.min(stage.depth, 4) * 10 + 'px' }">
              <v-icon size="14">{{ expanded === stage.id ? 'mdi-chevron-down' : 'mdi-chevron-right' }}</v-icon>
              <span>{{ stage.name }}<small v-if="stage.errorType">{{ stage.errorType }}</small></span>
            </span>
            <span class="track" :title="precise(stage.offsetMilliseconds) + ' – ' + precise(stage.offsetMilliseconds + stage.durationMilliseconds)">
              <i :class="hasError(stage) ? 'failed' : type(stage)" :style="{ left: stage.start + '%', width: stage.width + '%' }" />
            </span>
            <span class="number" :title="precise(stage.durationMilliseconds)">{{ duration(stage.durationMilliseconds) }}</span>
            <span class="number self" :title="precise(stage.selfMilliseconds)">{{ duration(stage.selfMilliseconds) }}</span>
            <StatusPill v-bind="state(stage.status)" />
          </button>
          <div v-if="expanded === stage.id" class="extra">
            <div>起止时间 <b>{{ precise(stage.offsetMilliseconds) }} – {{ precise(stage.offsetMilliseconds + stage.durationMilliseconds) }}</b></div>
            <div>占总耗时 <b>{{ percent(stage.durationMilliseconds, elapsed) }}</b></div>
            <div v-if="stage.executionMilliseconds != null">SQL 执行 <b>{{ precise(stage.executionMilliseconds) }}</b></div>
            <div v-if="stage.rows != null">行数 <b>{{ count(stage.rows) }}</b></div>
            <pre v-if="stage.sqlFingerprint">{{ templates.get(stage.sqlFingerprint)?.template || stage.sqlFingerprint }}</pre>
          </div>
        </div>
      </div>
      <div v-else class="no-data">该操作没有保留阶段记录</div>
    </template>
    <template v-else>
      <p class="summary">执行 {{ count(detail.operation.sqlCount) }} 次 · 累计 {{ precise(detail.operation.sqlMilliseconds) }} · 已保留 {{ count(queries.length) }} 条</p>
      <article v-for="(query, index) in queries" :key="query.id">
        <div class="sql-head">
          <strong>#{{ index + 1 }}</strong>
          <code>{{ query.sqlFingerprint }}</code>
          <StatusPill v-bind="state(query.status)" />
        </div>
        <pre>{{ templates.get(query.sqlFingerprint!)?.template || '未保留 SQL 模板' }}</pre>
        <div class="extra">
          <div>执行 <b>{{ precise(query.executionMilliseconds) }}</b></div>
          <div>含读取 <b>{{ precise(query.durationMilliseconds) }}</b></div>
          <div>起点 <b>{{ precise(query.offsetMilliseconds) }}</b></div>
          <div v-if="query.rows != null">行数 <b>{{ count(query.rows) }}</b></div>
          <div v-if="query.errorType" class="text-error">{{ query.errorType }}</div>
        </div>
      </article>
      <div v-if="!queries.length" class="no-data">该操作没有保留 SQL 明细</div>
    </template>
  </section>
</template>

<style scoped>
.timing { min-width: 0; font-size: 12px; }
header, .legend, .legend span, .sql-head, .extra { display: flex; align-items: center; }
header { gap: 20px; border-bottom: 1px solid var(--border); }
header button { color: var(--text-secondary); padding: 7px 0; margin-bottom: -1px; border-bottom: 2px solid transparent; font-weight: 560; font-size: 14px; white-space: nowrap; }
header button[aria-pressed=true] { color: var(--color-primary-strong); border-color: var(--color-primary); }
header button span { margin-left: 2px; font-size: 12px; }
header .help { font-weight: 450; font-size: 12px; margin-left: auto; }
header .help:hover { color: var(--color-primary); }
.guide { padding: 10px 12px; color: #405372; background: #f2f7ff; border-radius: 6px; margin-top: 9px; display: grid; gap: 3px; }
.guide strong { color: #214d9e; margin-right: 8px; }
.legend { gap: 13px; color: var(--text-secondary); padding: 9px 0; }
.legend span { gap: 5px; }
.legend i { width: 9px; height: 9px; border-radius: 2px; }
.legend .hint { margin-left: auto; color: var(--text-muted); }
.processing { background: #4982ee; }
.wait { background: #eda433; }
.sql { background: #936add; }
.failed { background: #e06053; }
.waterfall, article { border: 1px solid var(--border); border-radius: 7px; overflow: hidden; }
.grid { width: 100%; display: grid; align-items: center; grid-template-columns: minmax(135px, 1fr) minmax(160px, 1.36fr) 79px 79px 59px; text-align: right; gap: 10px; padding: 0 11px; font-variant-numeric: tabular-nums; }
.labels { background: #f5f7fa; color: var(--text-secondary); font-weight: 560; font-size: 11.5px; min-height: 32px; }
.labels span:first-child { text-align: left; }
.labels span:last-child { text-align: center; }
.scale { display: flex; justify-content: space-between; color: var(--text-muted); font-size: 11px; white-space: nowrap; }
.stage { border-top: 1px solid #e6ebf2; }
.stage button { min-height: 39px; text-align: right; }
.stage.problem { background: #fff8f6; }
.stage button:hover, .stage button[aria-expanded=true] { background: #f5f9ff; }
.stage button:focus-visible { outline-offset: -2px; }
.name { display: flex; align-items: center; gap: 3px; text-align: left; font-size: 12.5px; overflow-wrap: anywhere; font-weight: 540; padding-block: 6px; }
.name .v-icon { color: var(--text-muted); flex: none; }
.name small { display: block; font-size: 11px; color: #bc382d; }
.track { align-self: stretch; background-image: linear-gradient(90deg, #e0e7f1 1px, transparent 1px); background-size: 25% 100%; border-right: 1px solid #e0e7f1; display: flex; align-items: center; position: relative; overflow: hidden; }
.track::before { content: ''; width: 100%; background: #cbdaf029; height: 10px; border-radius: 3px; }
.track i { position: absolute; height: 10px; border-radius: 3px; min-width: 2px; }
.number { white-space: nowrap; font-weight: 580; }
.self { font-weight: 450; color: var(--text-secondary); }
.stage :deep(.status-pill) { justify-self: center; }
.extra { padding: 9px 13px; flex-wrap: wrap; gap: 5px 16px; color: var(--text-secondary); font-size: 12px; background: #f7faff; }
.extra b { color: var(--text); margin-left: 3px; }
pre { width: 100%; padding: 9px 13px; background: #f2f5fc; white-space: pre-wrap; overflow-wrap: anywhere; color: #284e88; font-size: 12.5px; }
.summary { padding: 10px 0; color: var(--text-secondary); }
.sql-head { gap: 10px; padding: 8px 13px; }
.sql-head code { flex: 1; overflow-wrap: anywhere; color: var(--text-secondary); }
article + article { margin-top: 10px; }
.no-data { text-align: center; padding: 36px 0; color: var(--text-secondary); }
@media (max-width: 690px) {
  .grid { grid-template-columns: minmax(0,1fr) 69px 69px 50px; padding: 5px 7px; gap: 4px; font-size: 11px; }
  .grid .scale, .grid .track { grid-column: 1 / -1; grid-row: 2; }
  .scale { font-size: 10px; }
  .track { height: 12px; }
  .track i, .track::before { height: 7px; }
  .name { padding-block: 2px; font-size: 11.5px; padding-left: 0 !important; gap: 0; }
  .legend { gap: 9px; font-size: 11.5px; }
  .stage :deep(.status-pill) { font-size: 11px; padding-inline: 5px; }
  header { gap: 13px; }
  header button { font-size: 13px; }
}
@media (max-width: 430px) {
  .grid { grid-template-columns: minmax(0,1fr) auto 50px; }
  .labels > span:nth-child(4) { display: none; }
  .labels > span:nth-child(3)::after { content: ' / 自身'; }
  .name { grid-row: 1 / 3; }
  .number { grid-column: 2; grid-row: 1; line-height: 1.25; }
  .self { grid-row: 2; }
  .stage :deep(.status-pill) { grid-column: 3; grid-row: 1 / 3; }
  .grid .track { grid-row: 3; }
  .legend .hint { display: none; }
  header { gap: 9px; }
  header button { font-size: 12.5px; }
  header .help { font-size: 11px; }
}
</style>
