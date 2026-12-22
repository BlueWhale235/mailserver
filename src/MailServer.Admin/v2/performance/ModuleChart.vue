<script setup lang="ts">
import { computed, ref } from 'vue'
import { count } from '../lib/format'
import { duration, percent, precise, type Report } from './model'

const props = defineProps<{ report: Report; selected: string }>()
defineEmits<{ filter: [module: string] }>()
const hovered = ref('')
const current = computed(() => props.report.slices.find(s => s.key === (hovered.value || props.selected)))
</script>

<template>
  <section class="panel breakdown" aria-label="模块耗时分布">
    <div class="panel-head">
      <h2>模块耗时分布</h2>
      <button v-if="selected" class="link" @click="$emit('filter', '')">清除模块筛选</button>
      <span v-else class="muted">按处理耗时</span>
    </div>
    <div v-if="report.slices.length" class="distribution">
      <div class="ring">
        <svg viewBox="0 0 120 120" aria-hidden="true" @mouseleave="hovered = ''">
          <g transform="rotate(-90 60 60)" stroke-width="13" fill="none">
            <circle cx="60" cy="60" r="51" stroke="#edf1f7" />
            <circle v-for="slice in report.slices" :key="slice.key" cx="60" cy="60" r="51" pathLength="100"
              :stroke="slice.color" :stroke-dasharray="slice.share + ' ' + (100 - slice.share)"
              :stroke-dashoffset="-slice.offset" :opacity="!current || current.key === slice.key ? 1 : .32"
              @mouseenter="hovered = slice.key" @click="$emit('filter', slice.key)" />
          </g>
        </svg>
        <div class="ring-value">
          <span>{{ current?.name ?? '累计处理' }}</span>
          <strong>{{ duration(current?.total ?? report.total) }}</strong>
        </div>
      </div>
      <div class="legend" @mouseleave="hovered = ''">
        <div class="labels"><span>模块</span><span>次数</span><span>占比</span></div>
        <button v-for="slice in report.slices" :key="slice.key" :aria-pressed="selected === slice.key"
          :aria-label="'筛选模块 ' + slice.name" :title="slice.name + ' · ' + precise(slice.total) + ' · 慢操作 ' + count(slice.slow) + ' 次'"
          @mouseenter="hovered = slice.key" @focus="hovered = slice.key" @blur="hovered = ''" @click="$emit('filter', slice.key)">
          <span><i :style="{ background: slice.color }" />{{ slice.name }}</span>
          <span>{{ count(slice.calls) }}</span>
          <b>{{ percent(slice.total, report.total) }}</b>
        </button>
      </div>
    </div>
    <p v-else class="empty">所选时段没有操作聚合数据</p>
    <footer v-if="report.slices.length">
      <v-icon size="15">mdi-filter-variant</v-icon>
      <span v-if="current">{{ current.name }} · 慢操作 {{ count(current.slow) }} 次 · 错误或超时 {{ count(current.errors) }} 次</span>
      <span v-else>选择模块可筛选下方操作明细</span>
    </footer>
  </section>
</template>

<style scoped>
.breakdown { display: flex; flex-direction: column; font-size: 12px; font-variant-numeric: tabular-nums; }
.panel-head { padding-block: 12px 5px; }
.distribution { display: grid; align-items: center; grid-template-columns: minmax(0, 39%) minmax(0, 1fr); gap: 3%; flex: 1; padding: 4px 14px; }
.ring { position: relative; justify-self: center; width: 100%; max-width: 155px; }
svg { display: block; width: 100%; }
circle:not(:first-child) { cursor: pointer; transition: opacity .16s; }
.ring-value { position: absolute; inset: 0; display: flex; align-items: center; justify-content: center; flex-direction: column; pointer-events: none; color: var(--text-secondary); gap: 1px; }
.ring-value strong { font-size: clamp(14px, 1.12vw, 19px); letter-spacing: -.25px; color: var(--text); }
.legend > * { display: grid; grid-template-columns: minmax(73px, 1fr) auto minmax(46px, 25%); text-align: right; align-items: center; gap: 6px; padding: 7px; width: 100%; }
.legend .labels { padding-block: 2px; color: var(--text-muted); font-size: 11.5px; }
.legend button { border-radius: 5px; font-size: 12.5px; }
.legend button:hover, .legend button[aria-pressed=true] { background: var(--color-primary-soft); color: var(--color-primary-strong); }
.legend span:first-child { display: flex; align-items: center; gap: 7px; text-align: left; overflow-wrap: anywhere; }
.legend b { font-weight: 620; }
i { height: 9px; width: 9px; border-radius: 3px; flex: none; }
footer, .empty { color: var(--text-muted); }
footer { display: flex; align-items: center; gap: 6px; padding: 6px 15px 11px; }
.empty { margin: auto; padding: 35px 12px; }
@media (max-width: 1260px) { .distribution { padding-inline: 9px; grid-template-columns: minmax(0, 35%) minmax(0, 1fr); } }
@media (max-width: 760px) and (min-width: 540px) {
  .distribution { grid-template-columns: minmax(0, 32%) minmax(0, 1fr); padding: 5px 25px; }
  .ring { max-width: 130px; }
}
@media (max-width: 380px) {
  .distribution { gap: 4px; grid-template-columns: minmax(0, 32%) minmax(0, 1fr); padding-inline: 4px; }
  .legend > * { padding-inline: 3px; gap: 3px; }
  .ring-value, .legend button { font-size: 11.5px; }
  .ring-value strong { font-size: 12px; }
}
</style>
