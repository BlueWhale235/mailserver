<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { api } from '../../src/lib/api'
import type { OperationDetail } from '../../src/lib/performance'
import { showNotification } from '../../src/lib/notifications'
import StatusPill from '../../src/components/StatusPill.vue'
import { useInspector } from '../lib/inspector'
import { useResource } from '../lib/useResource'
import { count, time } from '../lib/format'
import LoadError from '../components/LoadError.vue'
import { duration, endpoint, moduleInfo, phases, precise, state } from './model'
import RelatedOperations from './RelatedOperations.vue'
import StageTimeline from './StageTimeline.vue'

const id = defineModel<string>({ required: true })
const emit = defineEmits<{ trace: [traceId: string] }>()
const inspector = useInspector()
const path = ref<string[]>([])
const identifiers = ref(false)
const { data, error, busy, load, reset } = useResource(() => api<OperationDetail>(endpoint + '/operations/' + encodeURIComponent(path.value.at(-1)!)))
const op = computed(() => data.value?.operation)
const module = computed(() => moduleInfo(op.value?.module ?? ''))
const metrics = computed(() => {
  const row = op.value
  if (!row) return []
  return [
    { label: '总耗时', value: row.durationMilliseconds, color: '#526581' },
    { label: '处理耗时', value: row.processingMilliseconds, color: '#316be4' },
    { label: '传输等待', value: phases(row).wait, color: '#e79a24' },
    { label: 'SQL · ' + count(row.sqlCount) + ' 次', value: row.sqlMilliseconds, color: '#885cdb' },
  ]
})
const fields = computed(() => [
  { label: '操作 ID', value: op.value?.id },
  { label: '进程 ID', value: op.value?.processId },
  { label: '来源追踪 ID', value: op.value?.sourceTraceId },
  { label: '邮件 ID', value: op.value?.messageId },
  { label: '投递任务 ID', value: op.value?.deliveryJobId },
].filter(f => f.value))

watch(id, value => {
  path.value = value ? [value] : []
  read()
}, { immediate: true })
function read() {
  identifiers.value = false
  reset()
  if (path.value.length) void load()
}
function open(value: string) {
  const previous = path.value.indexOf(value)
  if (previous === -1) path.value.push(value)
  else path.value.splice(previous + 1)
  read()
}
function back() {
  path.value.pop()
  read()
}
async function copy(value: string, label: string) {
  try {
    await globalThis.navigator.clipboard.writeText(value)
    showNotification('success', '已复制' + label)
  } catch { showNotification('warning', '当前浏览器无法写入剪贴板，请手动复制。') }
}
function filterTrace(value: string) {
  id.value = ''
  emit('trace', value)
}
</script>

<template>
  <v-dialog :model-value="!!id" :max-width="842" aria-label="操作详情" @update:model-value="id = ''">
    <v-card>
      <header class="detail-head">
        <button v-if="path.length > 1" class="icon-btn" aria-label="返回上一条操作" title="返回上一条操作" @click="back"><v-icon>mdi-arrow-left</v-icon></button>
        <div class="mark" :style="{ '--module': module.color }"><v-icon size="24">{{ module.icon }}</v-icon></div>
        <div class="identity">
          <div class="title">
            <h2>{{ op?.name || '操作详情' }}</h2>
            <StatusPill v-if="op" v-bind="state(op.status)" />
            <span v-if="op?.slow" class="slow">慢操作</span>
          </div>
          <p v-if="op"><b>{{ module.name }}</b><time>{{ time(op.startedAt) }}</time><span v-if="op.attempt != null">第 {{ op.attempt }} 次尝试</span></p>
        </div>
        <button v-if="op?.messageId && inspector.available" class="link mail" @click="inspector.open(op.messageId)">
          <v-icon size="16">mdi-email-search-outline</v-icon> 追踪邮件
        </button>
        <button type="button" class="icon-btn" aria-label="关闭操作详情" @click="id = ''"><v-icon>mdi-close</v-icon></button>
      </header>
      <v-card-text :key="op?.id">
        <LoadError v-if="error" :message="error" @retry="load" />
        <v-progress-linear v-else-if="busy" indeterminate aria-label="读取操作详情" />
        <div v-else-if="op && data" class="detail-body">
          <div>
            <div class="trace">
              <span>追踪 ID</span>
              <code>{{ op.traceId }}</code>
              <button class="icon-btn" aria-label="复制追踪 ID" title="复制追踪 ID" @click="copy(op.traceId, '追踪 ID')"><v-icon size="15">mdi-content-copy</v-icon></button>
              <button class="link" @click="filterTrace(op.sourceTraceId || op.traceId)">同一追踪</button>
              <button class="more" :aria-expanded="identifiers" @click="identifiers = !identifiers">更多标识<v-icon size="15">{{ identifiers ? 'mdi-chevron-up' : 'mdi-chevron-down' }}</v-icon></button>
            </div>
            <dl v-if="identifiers" class="identifiers">
              <div v-for="field in fields" :key="field.label">
                <dt>{{ field.label }}</dt><dd><code>{{ field.value }}</code></dd>
                <button class="icon-btn" :aria-label="'复制' + field.label" @click="copy(field.value!, field.label)"><v-icon size="15">mdi-content-copy</v-icon></button>
              </div>
            </dl>
          </div>
          <section class="measurements" aria-label="操作耗时">
            <dl>
              <div v-for="metric in metrics" :key="metric.label" :title="precise(metric.value)">
                <dt><i :style="{ background: metric.color }" />{{ metric.label }}</dt>
                <dd>{{ duration(metric.value) }}</dd>
              </div>
            </dl>
            <div class="secondary">
              <span v-if="op.queueWaitMilliseconds != null"><v-icon size="15">mdi-tray-full</v-icon>排队等待 <b :title="precise(op.queueWaitMilliseconds)">{{ duration(op.queueWaitMilliseconds) }}</b></span>
              <span v-if="op.retryBackoffMilliseconds != null"><v-icon size="15">mdi-timer-refresh-outline</v-icon>重试退避 <b>{{ duration(op.retryBackoffMilliseconds) }}</b></span>
              <span><v-icon size="15">mdi-timer-sand</v-icon>未细分 <b>{{ duration(data.unattributedMilliseconds) }}</b></span>
            </div>
          </section>
          <v-alert v-if="op.truncated || op.clockAnomaly" type="warning" variant="tonal">
            {{ op.truncated ? '阶段详情已截断，统计可能不完整。' : '' }}{{ op.clockAnomaly ? '检测到时钟差异，负等待时间已归零。' : '' }}
          </v-alert>
          <RelatedOperations :detail="data" @open="open" />
          <StageTimeline :detail="data" />
        </div>
      </v-card-text>
    </v-card>
  </v-dialog>
</template>

<style scoped>
.detail-head { display: flex; gap: 12px; align-items: center; min-height: 80px; padding: 14px 14px 14px var(--page-pad); border-bottom: 1px solid var(--border); flex: none; }
.mark { height: 43px; width: 43px; flex: none; border-radius: 11px; display: grid; place-items: center; background: color-mix(in srgb, var(--module) 11%, white); color: var(--module); }
.identity { min-width: 0; flex: 1; }
.title, .identity p, .trace, .secondary, .secondary span, .measurements dt { display: flex; align-items: center; }
.title { gap: 4px 8px; flex-wrap: wrap; }
h2 { font-size: 19px; font-weight: 640; letter-spacing: -.2px; overflow-wrap: anywhere; }
.slow { color: #955705; background: #fff2d8; border-radius: 5px; padding: 1px 6px; font-size: 11.5px; white-space: nowrap; }
.identity p { gap: 2px 10px; margin-top: 4px; font-size: 12px; color: var(--text-muted); flex-wrap: wrap; }
.identity p b { color: var(--text-secondary); }
.identity p > * + * { display: inline-flex; align-items: center; gap: 10px; }
.identity p > * + *::before { content: ''; height: 10px; width: 1px; background: var(--border-strong); }
.mail { font-size: 13px; white-space: nowrap; }
.detail-body { display: grid; gap: 14px; grid-template-columns: minmax(0,1fr); align-content: start; }
.trace { color: var(--text-muted); gap: 4px 8px; font-size: 12px; flex-wrap: wrap; }
code { font-size: 12.5px; color: #344760; font-family: Consolas, ui-monospace, monospace; overflow-wrap: anywhere; user-select: text; }
.trace .icon-btn, .identifiers .icon-btn { width: 22px; height: 22px; }
.more { margin-left: auto; color: var(--text-secondary); }
.more:hover { color: var(--color-primary); }
.identifiers { display: grid; gap: 6px; margin-top: 8px; padding: 9px 11px; background: #f5f8fc; border-radius: 7px; }
.identifiers div { display: grid; grid-template-columns: 80px minmax(0, 1fr) auto; align-items: center; gap: 5px; font-size: 12px; }
.identifiers dt { color: var(--text-muted); }
dd { margin: 0; }
.measurements { border: 1px solid var(--border); border-radius: 8px; overflow: hidden; }
.measurements dl { display: grid; grid-template-columns: repeat(4, minmax(0, 1fr)); padding: 12px 0; }
.measurements dl div { padding: 0 16px; }
.measurements dl div + div { border-left: 1px solid var(--border); }
.measurements dt { gap: 6px; color: var(--text-secondary); font-size: 12px; }
.measurements i { width: 8px; height: 8px; border-radius: 2px; }
.measurements dd { color: var(--text); font-size: 20px; line-height: 1.4; margin-top: 2px; font-weight: 630; letter-spacing: -.3px; }
.secondary { border-top: 1px solid #e6ebf2; gap: 3px 22px; padding: 7px 15px; background: #f7f9fc; flex-wrap: wrap; }
.secondary span { color: var(--text-secondary); font-size: 12px; gap: 5px; }
.secondary b { color: var(--text); font-variant-numeric: tabular-nums; }
@media (max-width: 650px) {
  .detail-head { gap: 8px; padding: 10px 9px 10px var(--page-pad); align-items: flex-start; position: relative; }
  .mark { width: 32px; height: 32px; border-radius: 8px; }
  .title { gap: 3px 5px; }
  h2 { font-size: 16px; }
  .identity p { gap: 2px 6px; font-size: 11.5px; }
  .identity p > * + * { gap: 6px; }
  .mail { align-self: flex-end; position: absolute; right: 12px; bottom: 9px; font-size: 11.5px; }
  .identity:has(+ .mail) p { padding-right: 46px; }
  .detail-body { gap: 12px; }
  .measurements dl { grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 8px 0; padding: 9px 0; }
  .measurements dl div { padding: 0 12px; }
  .measurements dl div:nth-child(3) { border: none; }
  .measurements dd { font-size: 17px; margin-top: 0; }
  .secondary { gap: 5px 12px; padding: 6px 11px; }
  .trace { gap: 5px; }
  .trace code { max-width: calc(100% - 80px); }
}
@media (max-width: 440px) {
  .mark { display: none; }
  .trace code { font-size: 11.5px; }
  .title h2 { max-width: 100%; }
}
</style>
