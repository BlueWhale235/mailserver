<script setup lang="ts">
defineProps<{ tabs: { key: string; title: string; icon: string; count?: number }[]; active: string; label: string }>()
defineEmits<{ select: [value: string] }>()
</script>

<template>
  <nav v-if="tabs.length > 1" class="module-tabs" :aria-label="label">
    <button v-for="tab in tabs" :key="tab.key" :aria-current="active === tab.key ? 'page' : undefined" @click="$emit('select', tab.key)">
      <v-icon size="17">{{ tab.icon }}</v-icon>{{ tab.title }}<span v-if="tab.count != null">{{ tab.count }}</span>
    </button>
  </nav>
</template>

<style scoped>
.module-tabs {
  display: flex; gap: 4px; align-items: stretch; overflow-x: auto;
  margin: calc(var(--gutter) * -1) calc(var(--gutter) * -1) var(--gap);
  padding: 0 var(--gutter); border-bottom: 1px solid var(--border);
  background: white; scrollbar-width: thin;
}
button { position: relative; padding: 0 14px; height: 42px; color: #37455d; font-size: 13.5px; font-weight: 510; display: flex; align-items: center; gap: 7px; white-space: nowrap; }
button span { background: #eef2f7; color: var(--text-secondary); font-size: 11px; border-radius: 10px; padding: 1px 7px; }
button[aria-current] { color: var(--color-primary-strong); font-weight: 610; }
button[aria-current]::after { content: ''; position: absolute; left: 2px; right: 2px; bottom: 0; height: 2px; background: #3468e3; }
button[aria-current] span { color: var(--color-primary); background: #e6efff; }
button:hover { background: #f6f9ff; color: var(--color-primary); }
button:focus-visible { outline-offset: -2px; }
@media (max-width: 760px) { button { padding-inline: 9px; height: 38px; } }
</style>
