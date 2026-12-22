<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref, watch } from 'vue'
import { api } from '../../src/lib/api'
import LoadError from '../components/LoadError.vue'
import ModuleHeader from '../components/ModuleHeader.vue'
import SeriesChart from '../components/SeriesChart.vue'
import { time } from '../lib/format'
import { useResource } from '../lib/useResource'

type Measure = 'cpu' | 'memory' | 'read' | 'write' | 'send' | 'receive'
type Sample = Record<Measure, number | null> & { at: string }
const charts: { title: string; icon: string; unit: string; lines: [Measure, string, string][] }[] = [
  { title: 'CPU 使用率', icon: 'mdi-chip', unit: '%', lines: [['cpu', 'CPU', '#366fe7']] },
  { title: '内存使用率', icon: 'mdi-memory', unit: '%', lines: [['memory', '内存', '#0da98c']] },
  { title: '磁盘 I/O', icon: 'mdi-harddisk', unit: 'KiB/s', lines: [['read', '读取', '#396ee3'], ['write', '写入', '#ed9c2a']] },
  { title: '网络吞吐', icon: 'mdi-lan', unit: 'KiB/s', lines: [['send', '上行', '#7552d8'], ['receive', '下行', '#13a988']] },
]
const hours = ref(24)
const live = ref(true)
const { data, busy, error, load, reset } = useResource(() => api<Sample[]>('/monitor?hours=' + hours.value))
const times = computed(() => data.value?.map(point => point.at) ?? [])
const format = (n: number | null | undefined, unit: string) => n == null ? '—'
  : n.toLocaleString('zh-CN', { maximumFractionDigits: 1 }) + (unit === '%' ? unit : ' ' + unit)
const panels = computed(() => charts.map(chart => ({
  ...chart,
  lines: chart.lines.map(([key, name, color]) => {
    const points = data.value?.map(point => point[key]) ?? []
    const peak = points.reduce<number | null>((max, value) => value != null && (max == null || value > max) ? value : max, null)
    return { name, color, data: points, latest: format(points.at(-1), chart.unit), peak: format(peak, chart.unit) }
  }),
})))
let timer: ReturnType<typeof globalThis.setInterval>
watch(hours, () => { reset(); void load() })
onMounted(() => {
  void load()
  timer = globalThis.setInterval(() => { if (live.value && !busy.value) void load() }, 60_000)
})
onUnmounted(() => globalThis.clearInterval(timer))
</script>

<template>
  <div class="stack">
    <ModuleHeader scene="monitor" title="资源监控" description="拖动图表下方的滑块，放大查看指定时段。">
      <span v-if="times.length">最近采样 <time>{{ time(times.at(-1)) }}</time></span>
      <button class="link" :aria-pressed="live" @click="live = !live">
        <v-icon size="16">{{ live ? 'mdi-pause-circle-outline' : 'mdi-play-circle-outline' }}</v-icon>
        {{ live ? '每分钟刷新' : '已暂停刷新' }}
      </button>
      <template #actions>
        <div class="periods" role="group" aria-label="监控时间范围">
          <button v-for="n in [1, 6, 24]" :key="n" :aria-pressed="hours === n" @click="hours = n">{{ n }} 小时</button>
        </div>
        <v-btn :loading="busy" variant="outlined" prepend-icon="mdi-refresh" @click="load">刷新</v-btn>
      </template>
    </ModuleHeader>
    <LoadError v-if="error" :message="error" @retry="load" />
    <v-progress-linear v-else-if="busy && !data" indeterminate aria-label="正在读取监控采样" />
    <div v-else class="charts">
      <section v-for="panel in panels" :key="panel.title" class="sheet">
        <div class="sheet-heading">
          <h2><v-icon size="19">{{ panel.icon }}</v-icon> {{ panel.title }}</h2>
          <span class="muted">近 {{ hours }} 小时</span>
        </div>
        <div class="samples">
          <div v-for="line in panel.lines" :key="line.name">
            <span><i :style="{background: line.color}" />{{ line.name }}</span>
            <b>{{ line.latest }}</b>
            <span>峰值 {{ line.peak }}</span>
          </div>
        </div>
        <SeriesChart :title="panel.title" :times="times" :unit="panel.unit" :lines="panel.lines" />
      </section>
    </div>
  </div>
</template>

<style scoped>
.charts { display: grid; grid-template-columns: repeat(2,minmax(0,1fr)); gap: var(--gap); --plot-height: clamp(195px, calc(50vh - 228px), 345px); }
.sheet-heading { margin-bottom: 7px; font-size: 12px; }
.samples, .samples div, .samples span { display: flex; gap: 5px 8px; align-items: center; }
.samples { margin-bottom: 3px; flex-wrap: wrap; gap: 6px 17px; color: var(--text-secondary); font-size: 12px; font-variant-numeric: tabular-nums; }
.samples b { font-size: 15px; color: var(--text); }
.samples i { width: 7px; height: 7px; border-radius: 50%; }
.periods button { min-height: 32px; }
@media (max-width: 990px) { .charts { grid-template-columns: minmax(0,1fr); --plot-height: 220px; } }
</style>
