<script>
export const colors = {
  red: ['红', '#d9393e'], orange: ['橙', '#ed7517'], yellow: ['黄', '#e5b000'],
  green: ['绿', '#159464'], blue: ['蓝', '#1272df'], purple: ['紫', '#8850cf'], gray: ['灰', '#687583'],
}
export function flagName(color) {
  return colors[color] ? colors[color][0] + '色旗标' : '已标记（颜色未分配）'
}
</script>

<script setup>
defineProps({ color: String })
</script>

<template>
  <svg class="mail-flag" viewBox="0 0 24 24" width="18" height="18" :style="{color: colors[color]?.[1] || '#64748b'}"
    role="img" :aria-label="flagName(color)">
    <title>{{ flagName(color) }}</title>
    <path d="M5 21V4" stroke="currentColor" stroke-width="2" stroke-linecap="round"/>
    <path d="M5 4c5-4 10 4 16 0v10c-6 4-11-4-16 0z" stroke="currentColor" stroke-linejoin="round" :fill="colors[color] ? 'currentColor' : 'none'"/>
  </svg>
</template>

<style scoped>
.mail-flag { flex: none; vertical-align: middle; }
</style>
