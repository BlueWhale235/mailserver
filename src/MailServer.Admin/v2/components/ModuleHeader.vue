<script setup lang="ts">
import FlowArt, { type Scene } from '../art/FlowArt.vue'

defineProps<{ title: string; description?: string; scene: Scene }>()
</script>

<template>
  <header class="module-header panel">
    <div class="heading-copy">
      <h1>{{ title }}</h1>
      <p v-if="description">{{ description }}</p>
      <div v-if="$slots.default" class="header-meta"><slot /></div>
    </div>
    <FlowArt :scene="scene" />
    <div v-if="$slots.actions" class="row-actions"><slot name="actions" /></div>
  </header>
</template>

<style scoped>
.module-header {
  display: flex; align-items: center; justify-content: space-between;
  gap: 12px 18px; padding: 12px 18px; min-height: 94px;
}
.heading-copy { min-width: 0; overflow-wrap: anywhere; }
.heading-copy p { font-size: 13px; margin: 5px 0 0; color: var(--text-secondary); }
.header-meta { display: flex; gap: 5px 12px; align-items: center; flex-wrap: wrap; margin-top: 7px; font-size: 12px; color: var(--text-secondary); }
.flow-art { width: min(32%, 395px); height: 81px; flex-shrink: 2; min-width: 160px; }
.row-actions { flex-shrink: 0; justify-content: end; }
@media (min-width: 1650px) { .flow-art { height: 88px; } .module-header { padding-inline: 22px; } }
@media (max-width: 1120px) { .module-header { padding: 11px 13px; gap: 8px 12px; } .flow-art { height: 66px; } }
@media (max-width: 760px) {
  .module-header { display: grid; grid-template-columns: minmax(0, 1fr) 28%; padding: 12px; }
  .flow-art { width: 100%; min-width: 0; height: auto; }
  .heading-copy p { font-size: 12px; }
  .row-actions { grid-column: 1/-1; justify-content: flex-start; }
}
</style>
