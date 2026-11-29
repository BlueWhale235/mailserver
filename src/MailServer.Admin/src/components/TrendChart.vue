<script setup lang="ts">
import { computed } from 'vue'
import VChart from 'vue-echarts'
import { use } from 'echarts/core'
import { CanvasRenderer } from 'echarts/renderers'
import { LineChart } from 'echarts/charts'
import { GridComponent, TooltipComponent, LegendComponent, DataZoomComponent, AriaComponent } from 'echarts/components'

use([CanvasRenderer, LineChart, GridComponent, TooltipComponent, LegendComponent, DataZoomComponent, AriaComponent])
const props = defineProps<{
  title: string
  times: string[]
  series: { name: string; data: (number | null)[] }[]
  unit: string
  area?: boolean
  compact?: boolean
}>()
const colors = computed(() => props.compact ? ['#4474df', '#d39b32'] : ['#4474df', '#37a794', '#d39b32', '#cc6269'])
const option = computed(() => ({
  animation: false,
  aria: { enabled: true, label: { description: props.title } },
  color: colors.value,
  textStyle: { fontFamily: 'inherit', color: '#536176' },
  grid: { left: 56, right: 20, top: props.compact ? 30 : 38, bottom: props.compact ? 52 : 76 },
  tooltip: { trigger: 'axis', confine: true },
  legend: { bottom: 0, icon: 'circle', itemWidth: 8, itemHeight: 8 },
  dataZoom: props.compact ? [] : [{ type: 'slider', bottom: 33, height: 19, showDetail: false, brushSelect: false }],
  xAxis: { type: 'category', boundaryGap: false, data: props.times.map(t => new Date(t).toLocaleString('zh-CN', {
    month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit', hour12: false
  })), axisLabel: { hideOverlap: true } },
  yAxis: { type: 'value', min: 0, name: props.unit, minInterval: props.unit === '%' || props.unit === 'KiB/s' || props.unit === '封 / 次' || props.compact ? 1 : undefined,
    splitLine: { lineStyle: { type: 'dashed', color: '#dce3ee' } } },
  series: props.series.map((s, i) => ({ ...s, type: 'line', showSymbol: props.times.length < 12,
    symbolSize: 4, lineStyle: { width: 1.6 }, areaStyle: { opacity: props.area ? 0.65 : 0.09,
      color: { type: 'linear', x: 0, y: 0, x2: 0, y2: 1, colorStops: [
        { offset: 0, color: '#e2edff' }, { offset: 1, color: colors.value[i % colors.value.length] }] } } }))
}))
</script>
<template>
  <VChart v-if="series.some(s => s.data.some(v => v !== null))" class="trend-plot" :class="{ compact }" :option="option" autoresize />
  <p v-else class="plot-empty" :class="{ compact }">暂无可用采样</p>
</template>
<style scoped>
.trend-plot, .plot-empty { width: 100%; height: clamp(245px, 27vw, 335px); }
.plot-empty { display: grid; place-items: center; color: var(--text-secondary); }
.compact { height: 236px; }
</style>
