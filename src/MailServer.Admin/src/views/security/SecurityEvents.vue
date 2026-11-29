<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { api } from '../../lib/api'
import PageHeader from '../../components/PageHeader.vue'
import SecurityEventTable from './SecurityEventTable.vue'
import { eventTime, securityStatus, type SecurityEvent } from './securityEvents'

const pageSize = 20
const rows = ref<SecurityEvent[]>([])
const page = ref(1)
const total = ref(0)
const pages = computed(() => Math.max(1, Math.ceil(total.value / pageSize)))
const loading = ref(false)
const failed = ref(false)
const days = ref(1)
const kind = ref('')
const status = ref('')
const source = ref<string | null>('')
const query = ref('')
const selected = ref<SecurityEvent | null>(null)
const detail = ref<{ resource: string; detail?: string; actor: string; remoteAddress?: string } | null>(null)
const detailLoading = ref(false)
const detailFailed = ref(false)
const detailOpen = ref(false)
let version = 0
let detailVersion = 0
const kinds = [
  { title: '全部事件', value: '' }, { title: '登录失败', value: 'login' },
  { title: '邮件隔离', value: 'quarantine' }, { title: '防火墙规则变更', value: 'firewall' },
  { title: '邮件拒绝', value: 'rejection' },
]
const statuses = [{ title: '全部处理结果', value: '' }, ...Object.entries(securityStatus).map(([value, item]) => ({ title: item.label, value }))]
async function load() {
  const current = ++version
  const parameters = new URLSearchParams({ page: String(page.value), pageSize: String(pageSize) })
  if (days.value) parameters.set('from', new Date(Date.now() - days.value * 86_400_000).toISOString())
  if (kind.value) parameters.set('kind', kind.value)
  if (status.value) parameters.set('status', status.value)
  if (query.value) parameters.set('search', query.value)
  loading.value = true; failed.value = false; rows.value = []
  try {
    const result = await api<{ items: SecurityEvent[]; totalCount: number }>(`/security/events?${parameters}`)
    if (current !== version) return
    rows.value = result.items; total.value = result.totalCount
    if (page.value > pages.value) page.value = pages.value
  } catch { if (current === version) { failed.value = true; total.value = 0 } }
  finally { if (current === version) loading.value = false }
}
function filter() {
  const next = source.value?.trim() ?? ''
  if (query.value === next && page.value === 1) void load()
  else { query.value = next; page.value = 1 }
}
async function view(row: SecurityEvent) {
  const current = ++detailVersion
  selected.value = row; detail.value = null; detailLoading.value = true; detailFailed.value = false; detailOpen.value = true
  try {
    const result = await api<NonNullable<typeof detail.value>>(`/audit/${row.id}`)
    if (current === detailVersion) detail.value = result
  } catch { if (current === detailVersion) detailFailed.value = true }
  finally { if (current === detailVersion) detailLoading.value = false }
}
watch([days, kind, status, query], () => { if (page.value !== 1) page.value = 1; else void load() })
watch(page, load, { immediate: true })
onBeforeUnmount(() => { ++version; ++detailVersion })
</script>

<template>
  <section class="panel security-panel">
    <PageHeader title="安全事件">
      <v-btn variant="outlined" prepend-icon="mdi-refresh" :loading="loading" @click="load">刷新</v-btn>
    </PageHeader>
    <form class="domain-list-filters" @submit.prevent="filter">
      <v-select v-model="days" label="时间范围" :items="[{ title: '最近 24 小时', value: 1 }, { title: '最近 7 天', value: 7 }, { title: '最近 30 天', value: 30 }, { title: '全部时间', value: 0 }]" hide-details />
      <v-select v-model="kind" label="事件类型" :items="kinds" hide-details />
      <v-select v-model="status" label="处理结果" :items="statuses" hide-details />
      <v-text-field v-model="source" label="搜索来源或资源" prepend-inner-icon="mdi-magnify" clearable hide-details @click:clear="source = ''; filter()" />
      <v-btn color="primary" type="submit">搜索</v-btn>
    </form>
    <SecurityEventTable :rows="rows" :loading="loading" :failed="failed" @detail="view" />
    <div class="table-footer"><span>共 {{ total }} 条事件</span><v-pagination v-model="page" :length="pages" :total-visible="5" :disabled="loading" /></div>
  </section>
  <v-dialog v-model="detailOpen" max-width="640">
    <v-card v-if="selected" :title="selected.content">
      <v-card-text>
        <p>时间 {{ eventTime(selected.createdAt) }}</p>
        <p>来源 {{ selected.source || '—' }}</p>
        <v-progress-linear v-if="detailLoading" indeterminate class="mt-4" />
        <v-btn v-else-if="detailFailed" variant="text" @click="view(selected)">重试</v-btn>
        <template v-else-if="detail">
          <p>操作者 {{ detail.actor }}</p><p>资源 {{ detail.resource }}</p><p v-if="detail.detail">{{ detail.detail }}</p>
        </template>
      </v-card-text>
      <v-card-actions><v-btn @click="detailOpen = false">关闭</v-btn></v-card-actions>
    </v-card>
  </v-dialog>
</template>

<style scoped>
.v-card-text p { overflow-wrap: anywhere; margin: 6px 0; }
</style>
