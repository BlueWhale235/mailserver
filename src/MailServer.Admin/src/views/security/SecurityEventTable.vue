<script setup lang="ts">
import StatusPill from '../../components/StatusPill.vue'
import { eventTime, eventType, securityStatus, type SecurityEvent } from './securityEvents'

defineProps<{ rows: SecurityEvent[]; loading: boolean; failed: boolean; compact?: boolean }>()
const emit = defineEmits<{ detail: [row: SecurityEvent] }>()
</script>

<template>
  <v-progress-linear v-if="loading" indeterminate color="primary" />
  <v-table>
    <thead><tr><th>时间</th><th>事件类型</th><th>来源</th><th v-if="!compact">说明</th><th>处理结果</th><th v-if="!compact" class="text-right">操作</th></tr></thead>
    <tbody>
      <tr v-for="row in rows" :key="row.id">
        <td>{{ eventTime(row.createdAt) }}</td><td>{{ eventType(row.action) }}</td><td>{{ row.source || '—' }}</td>
        <td v-if="!compact">{{ row.content }}</td><td><StatusPill v-bind="securityStatus[row.status]" /></td>
        <td v-if="!compact" class="text-right"><v-btn variant="text" color="primary" @click="emit('detail', row)">查看详情</v-btn></td>
      </tr>
      <tr v-if="!loading && !rows.length"><td :colspan="compact ? 4 : 6" class="text-center">{{ failed ? '安全事件加载失败，请刷新重试' : '没有符合条件的安全事件' }}</td></tr>
    </tbody>
  </v-table>
</template>
