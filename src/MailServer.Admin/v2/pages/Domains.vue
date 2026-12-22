<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import StatusPill from '../../src/components/StatusPill.vue'
import { api, jsonBody } from '../../src/lib/api'
import { showNotification } from '../../src/lib/notifications'
import { useAuthStore } from '../../src/stores/auth'
import ModuleHeader from '../components/ModuleHeader.vue'
import LoadError from '../components/LoadError.vue'
import TablePager from '../components/TablePager.vue'
import { fetchDomains, dnsState, dnsStates, expiryOptions, type Domain } from '../lib/domains'
import { bytes, count, time } from '../lib/format'
import { useResource } from '../lib/useResource'

defineProps<{ readiness?: unknown }>()
const auth = useAuthStore()
const route = useRoute()
const router = useRouter()
const canManage = computed(() => auth.can('domain.manage'))
const canViewAccounts = (id: string) => auth.can('domain.account.read', id) || auth.can('domain.alias.read', id)
const query = computed(() => route.query)
const search = ref('')
const page = computed(() => {
  const n = Number(query.value.page)
  return Number.isInteger(n) && n > 0 && n <= 1000000 ? n : 1
})
const size = computed(() => [10, 20, 50, 100].includes(Number(query.value.size)) ? Number(query.value.size) : 20)
const dns = computed(() => Object.hasOwn(dnsStates, String(query.value.readiness)) ? String(query.value.readiness) : '')
const enabled = computed(() => ['true', 'false'].includes(String(query.value.enabled)) ? String(query.value.enabled)
  : dns.value && !query.value.enabled ? 'true' : '')
const certificate = computed(() => expiryOptions.find(option => option.value === query.value.certificate)?.value ?? '')
const selected = ref<string[]>([])
const action = ref<'dns' | 'delete' | null>(null)
const deletion = ref<Domain[]>([])
const confirmText = ref('')
const blocked = computed(() => deletion.value.some(domain => domain.isActive))
const { data, busy, error, load, reset } = useResource(() =>
  fetchDomains(String(query.value.search ?? ''), page.value, size.value, enabled.value, dns.value, certificate.value))
const rows = computed(() => data.value?.items ?? [])
const all = computed(() => rows.value.length > 0 && rows.value.length === selected.value.length)
const disabled = computed(() => !!action.value || busy.value)
const states = [
  { title: '全部状态', value: '' }, { title: '已启用', value: 'true' }, { title: '已停用', value: 'false' },
]
const readinessOptions = [
  { title: '全部 MX', value: '' },
  ...Object.entries(dnsStates).map(([value, state]) => ({ title: state.label, value })),
]
function change(patch: Record<string, string | undefined>) {
  void router.replace({ query: { ...query.value, page: undefined, search: search.value.trim() || undefined, ...patch } })
}
function setPage(n: number) { change({ page: n > 1 ? String(n) : undefined }) }
function clear() {
  search.value = ''
  change({ readiness: undefined, enabled: undefined, certificate: undefined })
}
watch(() => route.fullPath, async () => {
  search.value = String(query.value.search ?? '')
  selected.value = []
  reset()
  await load()
  if (data.value && page.value > 1 && !rows.value.length) setPage(Math.max(1, Math.ceil(data.value.totalCount / size.value)))
}, { immediate: true })
watch(search, (value, _, cleanup) => {
  if (value.trim() === (query.value.search ?? '')) return
  selected.value = []
  const delay = globalThis.setTimeout(() => change({}), 300)
  cleanup(() => globalThis.clearTimeout(delay))
})

async function runChecks() {
  if (!selected.value.length || disabled.value || !canManage.value) return
  const domainIds = [...selected.value]
  action.value = 'dns'
  try {
    await api('/domains/batch/dns-check', { method: 'POST', body: jsonBody({ domainIds }) })
    showNotification('success', '已完成 ' + domainIds.length + ' 个域的 Direct MX 检查。')
    selected.value = []
    await load()
  } catch (cause) { showNotification('error', cause instanceof Error ? cause.message : '检查失败。') }
  finally { action.value = null }
}
function openDelete() {
  deletion.value = rows.value.filter(item => selected.value.includes(item.id))
  confirmText.value = ''
}
async function remove() {
  if (!deletion.value.length || !canManage.value || blocked.value || confirmText.value !== '删除所选域' || disabled.value) return
  action.value = 'delete'
  try {
    await api('/domains/batch/delete', { method: 'POST', body: jsonBody({ domainIds: deletion.value.map(item => item.id) }) })
    showNotification('success', '已删除 ' + deletion.value.length + ' 个邮件域，关联资源已进入清理流程。')
    deletion.value = []
    selected.value = []
    await load()
    if (page.value > 1 && data.value && !rows.value.length) setPage(page.value - 1)
  } catch (cause) { showNotification('error', cause instanceof Error ? cause.message : '删除失败。') }
  finally { action.value = null }
}
function certificateText(row: Domain) {
  if (!row.certificateNotAfter) return '未配置'
  const until = new Date(row.certificateNotAfter)
  const days = Math.ceil((until.getTime() - Date.now()) / 86400000)
  if (until.getTime() < Date.now()) return '已过期'
  return days <= 30 ? days + ' 天后到期' : time(row.certificateNotAfter, 'date')
}
function quota(row: Domain) {
  return row.quotaBytes ? Math.min(100, 100 * row.usedBytes / row.quotaBytes) : 0
}
</script>

<template>
  <div class="stack">
    <ModuleHeader title="邮件域管理" description="查看邮件主机、Direct MX 检查结果、证书和存储配额。" scene="domains">
      <template #actions>
        <v-btn variant="outlined" prepend-icon="mdi-refresh" :loading="busy" :disabled="!!action" @click="selected = []; load()">刷新</v-btn>
        <v-btn v-if="canManage" color="primary" prepend-icon="mdi-plus" to="/domains/new">添加邮件域</v-btn>
      </template>
    </ModuleHeader>
    <section class="sheet">
      <div class="sheet-heading">
        <h2>邮件域列表 <small v-if="data" class="muted">共 {{ count(data.totalCount) }} 个</small></h2>
        <div v-if="canManage" class="row-actions">
          <small v-if="selected.length" class="muted">已选 {{ selected.length }} 个</small>
          <v-btn size="small" variant="outlined" prepend-icon="mdi-dns-outline" :loading="action === 'dns'" :disabled="disabled || !selected.length" @click="runChecks">检查所选域</v-btn>
          <v-btn size="small" variant="outlined" color="error" prepend-icon="mdi-trash-can-outline" :disabled="disabled || !selected.length" @click="openDelete">删除所选</v-btn>
        </div>
      </div>
      <form class="grid-tools" role="search" aria-label="筛选邮件域" @submit.prevent="change({})">
        <v-text-field :model-value="search" hide-details clearable prepend-inner-icon="mdi-magnify" :disabled="!!action" aria-label="搜索域名或邮件主机" placeholder="搜索域名或主机" @update:model-value="search = $event ?? ''" />
        <v-select :model-value="enabled" aria-label="启用状态" :items="states" hide-details :disabled="!!action" @update:model-value="change({ enabled: $event || (dns ? 'all' : undefined) })" />
        <v-select :model-value="dns" aria-label="Direct MX 状态" :items="readinessOptions" hide-details :disabled="!!action" @update:model-value="change({ readiness: $event || undefined, enabled: enabled || ($event ? 'all' : undefined) })" />
        <v-select :model-value="certificate" aria-label="证书状态" class="cert-filter" :items="expiryOptions" hide-details :disabled="!!action" @update:model-value="change({ certificate: $event || undefined })" />
        <v-btn type="button" variant="text" color="primary" :disabled="!!action" @click="clear">重置</v-btn>
      </form>
      <LoadError v-if="error" :message="error" @retry="load" />
      <template v-else>
        <v-progress-linear v-if="busy" indeterminate color="primary" />
        <v-table class="table-frame domain-table" :class="{ selectable: canManage }">
          <thead><tr>
            <th v-if="canManage" class="check"><v-checkbox-btn :model-value="all" :indeterminate="!!selected.length && !all" aria-label="选择当前页" :disabled="disabled" @update:model-value="selected = $event ? rows.map(item => item.id) : []" /></th>
            <th class="domain">域名 / 邮件主机</th><th class="state">状态</th><th>Direct MX</th><th>邮箱数</th><th>证书有效期</th><th>存储用量 / 配额</th><th class="manage text-right">操作</th>
          </tr></thead>
          <tbody>
            <tr v-for="row in rows" :key="row.id" :class="{ 'row-selected': selected.includes(row.id) }">
              <td v-if="canManage" class="check"><v-checkbox-btn v-model="selected" :value="row.id" :aria-label="'选择 ' + row.name" :disabled="disabled" /></td>
              <td class="domain"><router-link :to="'/domains/' + row.id" class="link">{{ row.name }}</router-link><small>{{ row.mailHostName || '未配置邮件主机' }}</small></td>
              <td class="state"><StatusPill :label="row.isActive ? '已启用' : '已停用'" :tone="row.isActive ? 'success' : 'neutral'" /></td>
              <td class="dns"><span class="field-label">MX</span><router-link :to="'/domains/' + row.id + '/dns'" :title="row.dnsCheckedAt ? time(row.dnsCheckedAt) : '查看 DNS'"><StatusPill v-bind="dnsState(row.dnsStatus)" /></router-link></td>
              <td class="accounts"><span class="field-label">邮箱</span><router-link v-if="canViewAccounts(row.id)" :to="'/domains/' + row.id + '/accounts'" class="link">{{ count(row.accountCount) }}</router-link><span v-else>{{ count(row.accountCount) }}</span></td>
              <td class="cert"><span class="field-label">证书</span><router-link :to="'/domains/' + row.id + '/cert'" :title="time(row.certificateNotAfter)" :class="{ 'text-error': certificateText(row) === '已过期', 'text-warning': certificateText(row).includes('天后') }">{{ certificateText(row) }}</router-link></td>
              <td class="storage">
                <router-link :to="'/domains/' + row.id + '/quota'" :title="'查看 ' + row.name + ' 的配额'">
                  <div class="meter"><i :style="{ width: quota(row) + '%' }" :class="{ high: quota(row) > 85 }" /></div>
                  <small>{{ bytes(row.usedBytes) }} / {{ bytes(row.quotaBytes) }}</small>
                </router-link>
              </td>
              <td class="manage text-right">
                <v-btn size="small" variant="outlined" :to="'/domains/' + row.id" :aria-label="'管理 ' + row.name">管理</v-btn>
              </td>
            </tr>
          </tbody>
        </v-table>
        <div v-if="!busy && !rows.length" class="empty-state">
          <v-icon size="28">mdi-earth-off</v-icon>
          <h3>没有符合条件的邮件域</h3>
          <button v-if="search || dns || enabled || certificate" class="link" @click="clear">清除筛选条件</button>
          <router-link v-else-if="canManage" to="/domains/new" class="link">添加第一个邮件域</router-link>
        </div>
        <TablePager :total="data?.totalCount ?? 0" :page="page" :size="size" :disabled="disabled" @page="setPage" @size="change({ size: String($event) })" />
      </template>
    </section>

    <v-dialog :model-value="!!deletion.length" max-width="530" :persistent="!!action" @update:model-value="value => { if (!value) deletion = [] }">
      <v-card title="批量删除邮件域">
        <v-card-text>
          <p>将删除 {{ deletion.length }} 个域。关联的邮箱、别名、规则和证书将进入清理流程，客户端将立即无法收发邮件。</p>
          <ul><li v-for="row in deletion" :key="row.id">{{ row.name }}{{ row.isActive ? '（已启用）' : '' }}</li></ul>
          <v-alert v-if="blocked" type="warning" variant="tonal">所选域中还有正在运行的域。请先在域详情中将其停用。</v-alert>
          <v-text-field v-else v-model="confirmText" autocomplete="off" :readonly="!!action" label="输入「删除所选域」确认" />
        </v-card-text>
        <v-card-actions>
          <v-btn :disabled="!!action" @click="deletion = []">取消</v-btn>
          <v-btn color="error" variant="flat" :loading="action === 'delete'" :disabled="blocked || confirmText !== '删除所选域'" @click="remove">确认删除</v-btn>
        </v-card-actions>
      </v-card>
    </v-dialog>
  </div>
</template>

<style scoped>
h2 small { font-weight: 450; margin-left: 6px; }
.grid-tools { padding: 0 0 12px; }
.grid-tools .cert-filter { max-width: 210px; flex-basis: 175px; }
.sheet .check { width: 35px; padding-inline: 6px !important; }
td { white-space: nowrap; }
td.domain { max-width: 270px; overflow: hidden; text-overflow: ellipsis; }
td.domain small { overflow: hidden; text-overflow: ellipsis; }
.storage { min-width: 148px; }
.storage a { display: block; }
.storage a:hover small { color: var(--color-primary); }
.meter { height: 5px; max-width: 165px; background: #e7eef7; border-radius: 5px; overflow: hidden; margin: 3px 0 5px; }
.meter i { height: 100%; display: block; background: #4984eb; border-radius: inherit; }
.meter i.high { background: #e9982a; }
.field-label { display: none; }
ul { max-height: 180px; overflow: auto; margin-block: 14px; padding-left: 19px; overflow-wrap: anywhere; }
@media (max-width: 760px) {
  .grid-tools { display: grid; grid-template-columns: minmax(0, 1fr) 42px minmax(0, .6fr) 52px; gap: 8px; }
  .grid-tools :deep(.v-input) { max-width: none; }
  .grid-tools :deep(.v-input:nth-child(-n+2)), .grid-tools .cert-filter { grid-column: span 2; }
  .grid-tools :deep(.v-field) { --v-field-padding-start: 9px; --v-field-padding-end: 6px; }
  .domain-table :deep(table), .domain-table :deep(thead), .domain-table :deep(tbody) { display: block; }
  .domain-table tr {
    display: grid;
    grid-template-columns: var(--check, 0px) minmax(0, 1fr) 70px 63px 50px;
    align-items: center;
    padding: 8px 10px;
    row-gap: 7px;
  }
  .domain-table.selectable { --check: 31px; }
  .domain-table thead tr { padding-block: 4px; background: #f5f7fa; }
  .domain-table tr:not(:last-child), .domain-table thead tr { border-bottom: 1px solid var(--border); }
  .domain-table :is(td, th) { padding: 0 !important; height: auto !important; border: none !important; white-space: nowrap; }
  .domain-table th:not(.check, .domain, .state, .manage) { position: absolute; clip-path: inset(50%); width: 1px; overflow: hidden; }
  .domain-table .check { grid-area: 1 / 1; margin-left: -3px; padding-inline: 0 !important; }
  .domain-table .domain { grid-area: 1 / 2 / 2 / 4; max-width: none; padding-right: 5px !important; }
  .domain-table .state { grid-area: 1 / 4; text-align: center; }
  .domain-table .manage { grid-area: 1 / 5; }
  .domain-table .dns { grid-area: 2 / 1 / 3 / 3; }
  .domain-table .accounts { grid-area: 2 / 3; }
  .domain-table .cert { grid-area: 2 / 4 / 3 / 6; text-align: right; }
  .domain-table .field-label { display: inline; color: var(--text-muted); font-size: 12px; margin-right: 5px; }
  .storage { grid-area: 3 / 1 / 4 / -1; }
  .storage a { display: flex; align-items: center; gap: 10px; }
  .storage .meter { flex: 1; max-width: none; margin: 0; }
  .storage small { margin: 0; }
}
@media (max-width: 365px) {
  .grid-tools :deep(.v-field), .grid-tools :deep(.v-select__selection-text) { font-size: 12px; }
  .grid-tools :deep(.v-field__prepend-inner) { padding-inline-end: 4px; }
  .domain-table tr { grid-template-columns: var(--check, 0px) minmax(0, 1fr) 57px 57px 48px; padding-inline: 6px; }
  .domain-table :deep(.status-pill) { font-size: 11px; padding-inline: 6px; }
  .domain-table .field-label { margin-right: 3px; font-size: 11px; }
}
</style>
