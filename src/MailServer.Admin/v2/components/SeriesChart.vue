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
  lines: { name: string; data: (number | null)[]; color?: string }[]
  days?: number
  unit?: string
}>()
const palette = ['#346fe8', '#1ab695', '#eca12d', '#e95150']
const populated = computed(() => props.lines.some(line => line.data.some(value => value != null)))
const option = computed(() => {
  const colors = props.lines.map((line, i) => line.color ?? palette[i % palette.length])
  const date = new Intl.DateTimeFormat('zh-CN', { month: '2-digit', day: '2-digit' })
  const clock = new Intl.DateTimeFormat('zh-CN', { hour: '2-digit', minute: '2-digit', hour12: false })
  return {
    animation: false,
    aria: { enabled: true, label: { description: props.title } },
    color: colors,
    grid: { top: 15, left: 9, bottom: 62, right: 19, containLabel: true },
    textStyle: { fontFamily: 'Segoe UI, Microsoft YaHei, sans-serif', color: '#4a566b' },
    tooltip: { trigger: 'axis', confine: true, renderMode: 'richText', textStyle: { fontSize: 12 } },
    legend: { type: 'scroll', bottom: 0, icon: 'roundRect', itemWidth: 13, itemHeight: 4, itemGap: 17, textStyle: { color: '#40506a', fontSize: 12 } },
    dataZoom: [{ type: 'slider', height: 12, bottom: 31, borderColor: '#e0e7ef', fillerColor: 'rgba(60,124,235,.09)',
      brushSelect: false, showDetail: false, showDataShadow: false, moveHandleSize: 0, handleSize: 14 }],
    xAxis: {
      type: 'category', boundaryGap: false,
      data: props.times.map(t => date.format(new Date(t)) + ' ' + clock.format(new Date(t))),
      axisTick: { show: false }, axisLine: { lineStyle: { color: '#dce2ed' } },
      axisLabel: { fontSize: 11, color: '#6b7890', hideOverlap: true, margin: 9, formatter: (s: string) => s.split(' ')[props.days === 7 ? 0 : 1] },
    },
    yAxis: { type: 'value', min: 0, minInterval: 1, splitNumber: 4, axisLabel: { color: '#6b7890', fontSize: 11, formatter: '{value}' + (props.unit === '%' ? '%' : '') },
      splitLine: { lineStyle: { color: '#e0e6ef', type: 'dashed' } } },
    series: props.lines.map((line, i) => ({
      name: line.name, data: line.data, type: 'line', smooth: .21, smoothMonotone: 'x', showSymbol: props.times.length <= 12,
      symbol: 'circle', symbolSize: 6, lineStyle: { width: 2.2 }, sampling: 'lttb', connectNulls: false,
      areaStyle: { color: { type: 'linear', x: 0, y: 0, x2: 0, y2: 1, colorStops: [
        { offset: 0, color: colors[i] + '39' }, { offset: 1, color: colors[i] + '03' },
      ] } },
    })),
  }
})
</script>

<template>
  <VChart v-if="populated" class="plot" :option="option" autoresize />
  <div v-else class="plot empty-state">此时段暂无采样数据</div>
</template>

<style scoped>
.plot { width: 100%; min-width: 0; height: var(--plot-height, 224px); }
</style>
