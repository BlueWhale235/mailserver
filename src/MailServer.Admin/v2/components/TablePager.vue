<script setup lang="ts">
import { computed } from 'vue'
import { count } from '../lib/format'
const props = defineProps<{ total: number; page: number; size: number; disabled?: boolean; fixed?: boolean }>()
const emit = defineEmits<{ page: [page: number]; size: [size: number] }>()
const last = computed(() => Math.max(1, Math.ceil(props.total / props.size)))
</script>

<template>
  <div class="table-footer pager">
    <span>
      <template v-if="total">显示 {{ count((page - 1) * size + 1) }} – {{ count(Math.min(total, page * size)) }} 条 / </template>共 {{ count(total) }} 条
    </span>
    <select v-if="!fixed" :value="size" aria-label="每页条数" :disabled="disabled" @change="emit('size', Number(($event.target as globalThis.HTMLSelectElement).value))">
      <option v-for="n in [10, 20, 50, 100]" :key="n" :value="n">每页 {{ n }} 条</option>
    </select>
    <v-pagination :model-value="page" :length="last" :total-visible="5" :disabled="disabled" density="compact" @update:model-value="emit('page', $event)" />
  </div>
</template>

<style scoped>
.pager { padding: 9px 0 0; border: 0; }
.pager select { padding: 3px 7px; font: inherit; color: var(--text-secondary); border: 1px solid var(--border-strong); border-radius: 5px; background: white; }
.pager :deep(.v-pagination) { margin-left: auto; }
</style>
