<script setup lang="ts">
import { computed, ref } from 'vue'
import type { OperationDetail, OperationRef } from '../../src/lib/performance'
import StatusPill from '../../src/components/StatusPill.vue'
import { time } from '../lib/format'
import { moduleInfo, state } from './model'

const props = defineProps<{ detail: OperationDetail }>()
defineEmits<{ open: [id: string] }>()
const expanded = ref(false)
const current = computed(() => props.detail.operation)
const ordered = computed(() => [...props.detail.related, current.value].sort((a, b) => Date.parse(a.startedAt) - Date.parse(b.startedAt)))
const visible = computed(() => {
  if (expanded.value || ordered.value.length <= 3) return ordered.value
  const index = ordered.value.findIndex(row => row.id === current.value.id)
  const start = Math.max(0, Math.min(index - 1, ordered.value.length - 3))
  return ordered.value.slice(start, start + 3)
})
const differentDates = computed(() => ordered.value.some(row => time(row.startedAt, 'date') !== time(current.value.startedAt, 'date')))
function relation(row: OperationRef) {
  if (row.id === current.value.id) return '当前'
  if (current.value.sourceTraceId === row.traceId) return '来源'
  return '关联'
}
</script>

<template>
  <section v-if="detail.related.length || current.sourceTraceId || detail.relatedTruncated" aria-label="关联操作" class="related">
    <header>
      <h3>关联操作 <span v-if="detail.related.length">{{ detail.related.length }}</span></h3>
      <button v-if="ordered.length > 3" class="link" :aria-expanded="expanded" @click="expanded = !expanded">
        {{ expanded ? '收起' : '展开全部' }}<v-icon size="15">{{ expanded ? 'mdi-chevron-up' : 'mdi-chevron-down' }}</v-icon>
      </button>
      <span v-else-if="detail.related.length" class="muted">按开始时间排列</span>
    </header>
    <ol v-if="detail.related.length">
      <li v-for="row in visible" :key="row.id" :class="{ current: row.id === current.id }" :style="{ '--module': moduleInfo(row.module).color }">
        <time :datetime="row.startedAt" :title="time(row.startedAt)">
          <small v-if="differentDates">{{ time(row.startedAt, 'date') }}</small>{{ time(row.startedAt, 'clock') }}
        </time>
        <span class="node" aria-hidden="true"><v-icon size="15">{{ moduleInfo(row.module).icon }}</v-icon></span>
        <component :is="row.id === current.id ? 'div' : 'button'" class="step" :aria-current="row.id === current.id ? 'step' : undefined"
          :title="row.traceId" @click="row.id !== current.id && $emit('open', row.id)">
          <span class="module">{{ moduleInfo(row.module).name }}</span>
          <b>{{ row.name }}<small v-if="row.attempt != null">第 {{ row.attempt }} 次</small></b>
          <span class="relation">{{ relation(row) }}</span>
          <StatusPill v-bind="state(row.status)" />
          <v-icon v-if="row.id !== current.id" size="17" class="arrow">mdi-chevron-right</v-icon>
        </component>
      </li>
    </ol>
    <p v-if="current.sourceTraceId && !detail.sourceAvailable">来源操作未采样、已清理或未记录。</p>
    <p v-if="detail.relatedTruncated">仅显示前 100 条关联操作，可按追踪 ID 或邮件 ID 继续查询。</p>
  </section>
</template>

<style scoped>
.related { font-size: 12px; }
header, h3 { display: flex; justify-content: space-between; gap: 7px; align-items: center; }
header { margin-bottom: 6px; }
h3 span { font-size: 11.5px; padding: 0 6px; color: #466083; background: #eef2f8; border-radius: 5px; }
ol { list-style: none; padding: 0; margin: 0; }
li { display: grid; grid-template-columns: 75px 26px minmax(0,1fr); gap: 9px; align-items: center; position: relative; }
li:not(:last-child)::before { content: ''; position: absolute; left: 96px; top: 50%; height: 100%; width: 1.5px; background: #cfd9e6; }
.node { position: relative; display: grid; place-items: center; height: 25px; width: 25px; border-radius: 50%; background: color-mix(in srgb, var(--module) 10%, white); color: color-mix(in srgb, var(--module) 82%, #182536); border: 1px solid color-mix(in srgb, var(--module) 28%, white); }
time { color: var(--text-secondary); line-height: 1.32; font-size: 12.5px; text-align: right; }
time small { display: block; font-size: 11px; }
.step { width: 100%; margin-block: 2px; display: grid; align-items: center; gap: 8px; padding: 7px 9px; grid-template-columns: 69px minmax(0,1fr) 39px 59px 17px; text-align: left; border-radius: 6px; border: 1px solid var(--border); }
.current .step { border-color: #c5daff; background: #f2f7ff; }
.current .node { color: white; background: var(--module); border-color: var(--module); box-shadow: 0 0 0 3px color-mix(in srgb, var(--module) 12%, white); }
.module { font-size: 12px; font-weight: 620; color: color-mix(in srgb,var(--module) 78%, #132348); }
.step b { font-size: 13px; line-height: 1.45; overflow-wrap: anywhere; font-weight: 560; }
.step b small { margin-left: 8px; font-size: 11px; color: var(--text-muted); font-weight: 400; white-space: nowrap; }
.relation { font-size: 11.5px; color: var(--text-muted); text-align: center; }
.current .relation { color: var(--color-primary-strong); background: #deebff; border-radius: 4px; font-weight: 560; }
.arrow { color: var(--color-primary); }
button.step:hover { background: #f7fbff; border-color: #a7c5f8; }
button.step:hover b { color: var(--color-primary); }
p { margin-top: 5px; color: var(--text-secondary); }
@media (max-width: 600px) {
  li { grid-template-columns: 24px minmax(0,1fr); gap: 7px; }
  li:not(:last-child)::before { left: 11px; }
  .node { order: -1; height: 23px; width: 23px; }
  time { position: absolute; left: 113px; top: 10px; display: flex; gap: 4px; font-size: 11px; }
  time small { font-size: 10px; }
  .step { grid-template-columns: minmax(0,1fr) 58px 13px; gap: 2px 5px; padding: 6px 7px; }
  .module { grid-area: 1 / 1; }
  .relation { grid-area: 1 / 2; justify-self: end; padding-inline: 5px; }
  .step b { grid-area: 2 / 1; }
  .step :deep(.status-pill) { grid-area: 2 / 2; justify-self: end; }
  .arrow { grid-area: 1 / 3 / 3; }
  .step b small { display: none; }
}
@media (max-width: 385px) {
  time { left: 108px; }
  time small { display: none; }
}
</style>
