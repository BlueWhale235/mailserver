<script setup lang="ts">
import { useConfirmation } from '../lib/useConfirmation'
import { showNotification, useNotificationMessage } from '../lib/notifications'
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { onBeforeRouteLeave } from 'vue-router'
import PageHeader from '../components/PageHeader.vue'
import StatusPill from '../components/StatusPill.vue'
import { api, jsonBody } from '../lib/api'
import { useAuthStore } from '../stores/auth'
import { downloadQuarantineRaw, quarantineStatuses, type QuarantineDetail, type QuarantinePage, type QuarantineRecord, type QuarantineStatus } from '../lib/quarantine'

const confirmAction = useConfirmation()
const auth = useAuthStore()
const domains = ref<Array<{ id: string; name: string }>>([])
const domainId = ref<string | null>(null)
const days = ref(7)
const selectedIds = ref<string[]>([])
const batchTargets = ref<QuarantineRecord[]>([])
const domainLoading = ref(false)
const search = ref<string | null>('')
const status = ref<QuarantineStatus | null>('PendingReview')
const page = ref(1)
const rows = ref<QuarantineRecord[]>([])
const total = ref(0)
const loading = ref(false)
const error = useNotificationMessage('error')
const detailOpen = ref(false)
const detail = ref<QuarantineDetail | null>(null)
const detailLoading = ref(false)
const detailError = useNotificationMessage('error')
const downloadLoading = ref(false)
const target = ref<QuarantineRecord | null>(null)
const action = ref<'release' | 'delete' | null>(null)
const note = ref('')
const confirmation = ref('')
const saving = ref(false)
let version = 0
let detailVersion = 0
let timer: ReturnType<typeof globalThis.setTimeout> | undefined
const pages = computed(() => Math.max(1, Math.ceil(total.value / 20)))
const canManage = computed(() => !!target.value && auth.can('domain.quarantine.manage', target.value.domainId))
const domainNames = computed(() => new Map(domains.value.map(domain => [domain.id, domain.name])))
const domainOptions = computed(() => [{ id: null, name: '全部域' }, ...domains.value])
const manageable = computed(() => rows.value.filter(row => row.status === 'PendingReview' && auth.can('domain.quarantine.manage', row.domainId)))
const selectedRows = computed(() => manageable.value.filter(row => selectedIds.value.includes(row.id)))
const allSelected = computed(() => manageable.value.length > 0 && selectedRows.value.length === manageable.value.length)
const showSelection = computed(() => auth.canAnyDomain('domain.quarantine.manage'))
function toggle(id: string, value: boolean | null) {
  selectedIds.value = value ? [...selectedIds.value, id] : selectedIds.value.filter(item => item !== id)
}
const actionLabel = computed(() => action.value === 'release' ? '放行' : '删除')
const date = (value?: string) => value ? new Date(value).toLocaleString('zh-CN', { hour12: false }) : '—'
const label = (value: QuarantineStatus) => quarantineStatuses.find(item => item.value === value)?.title ?? value

async function loadDomains() {
  domainLoading.value = true; error.value = ''
  try {
    domains.value = await api('/quarantine/domains')
  } catch (cause) { error.value = cause instanceof Error ? cause.message : '域列表加载失败' }
  finally { domainLoading.value = false }
}
async function load() {
  const current = ++version
  selectedIds.value = []
  loading.value = true; error.value = ''
  const query = new globalThis.URLSearchParams({ page: String(page.value), pageSize: '20' })
  if (domainId.value) query.set('domainId', domainId.value)
  if (days.value) query.set('from', new Date(Date.now() - days.value * 86_400_000).toISOString())
  if (search.value?.trim()) query.set('search', search.value.trim())
  if (status.value) query.set('status', status.value)
  try {
    const result = await api<QuarantinePage>(`/quarantine?${query}`)
    if (current !== version) return
    rows.value = result.items; total.value = result.total
    if (page.value > pages.value) page.value = pages.value
  } catch (cause) { if (current === version) { rows.value = []; total.value = 0; error.value = cause instanceof Error ? cause.message : '隔离记录加载失败' } }
  finally { if (current === version) loading.value = false }
}
function resetAndLoad() { if (page.value !== 1) page.value = 1; else void load() }
async function review(record: QuarantineRecord) {
  const current = ++detailVersion
  target.value = record; detail.value = null; detailOpen.value = true; detailLoading.value = true; detailError.value = ''
  try {
    const result = await api<QuarantineDetail>(`/domains/${record.domainId}/quarantine/${record.id}/raw`)
    if (current === detailVersion) { detail.value = result; target.value = result.record }
  } catch (cause) { if (current === detailVersion) detailError.value = cause instanceof Error ? cause.message : '邮件原文读取失败' }
  finally { if (current === detailVersion) detailLoading.value = false }
}
async function downloadRaw() {
  if (!target.value || downloadLoading.value) return
  downloadLoading.value = true; detailError.value = ''
  try {
    const fileName = await downloadQuarantineRaw(target.value.domainId, target.value.id)
    showNotification('success', `完整邮件原文已下载：${fileName}`)
  } catch (cause) { detailError.value = cause instanceof Error ? cause.message : '邮件原文下载失败' }
  finally { downloadLoading.value = false }
}
function requestAction(kind: 'release' | 'delete') {
  if (!target.value || target.value.status !== 'PendingReview' || !canManage.value || saving.value) return
  batchTargets.value = []
  action.value = kind; note.value = ''; confirmation.value = ''
}
function requestBatch(kind: 'release' | 'delete') {
  if (!selectedRows.value.length || saving.value || loading.value) return
  batchTargets.value = [...selectedRows.value]
  action.value = kind; note.value = ''; confirmation.value = ''
}
async function execute() {
  if (!action.value || saving.value || confirmation.value !== actionLabel.value) return
  const records = batchTargets.value.length ? batchTargets.value : target.value ? [target.value] : []
  if (!records.length || records.some(row => row.status !== 'PendingReview' || !auth.can('domain.quarantine.manage', row.domainId))) return
  const kind = action.value
  const label = actionLabel.value
  const failures: string[] = []
  saving.value = true
  try {
    for (const record of records) {
      try {
        await api(`/domains/${record.domainId}/quarantine/${record.id}${kind === 'release' ? '/release' : ''}`, {
          method: kind === 'release' ? 'POST' : 'DELETE', body: jsonBody({ note: note.value.trim() || null }),
        })
      } catch (cause) {
        failures.push(cause instanceof Error ? cause.message : '请求失败')
      }
    }
    const succeeded = records.length - failures.length
    if (succeeded) showNotification('success', `已${label} ${succeeded} 封邮件。`)
    if (failures.length) showNotification('error', `${failures.length} 封邮件处理失败。 ${failures[0]}`)
    if (succeeded) { action.value = null; detailOpen.value = false; await load() }
  } finally { saving.value = false }
}
async function cancelAction() {
  if (saving.value) return
  if (note.value.trim() && !await confirmAction('审核备注尚未提交，确定放弃？', { title: '放弃审核备注？', accept: '放弃备注' })) return
  action.value = null
}
watch(domainId, () => { detailOpen.value = false; rows.value = []; resetAndLoad() })
watch([status, days], resetAndLoad)
watch(page, load)
watch(search, () => { ++version; globalThis.clearTimeout(timer); timer = globalThis.setTimeout(resetAndLoad, 350) })
watch(detailOpen, value => { if (!value) ++detailVersion })
onBeforeRouteLeave(() => !saving.value && (!action.value || !note.value.trim() || confirmAction('审核备注尚未提交，确定离开？')))
onBeforeUnmount(() => { ++version; ++detailVersion; globalThis.clearTimeout(timer) })
onMounted(() => { void loadDomains(); void load() })
</script>

<template>
  <section class="panel security-panel">
    <PageHeader title="隔离邮件">
      <v-btn variant="outlined" prepend-icon="mdi-refresh" :loading="loading || domainLoading" :disabled="saving" @click="load(); loadDomains()">刷新</v-btn>
    </PageHeader>
    <div class="domain-list-filters">
      <v-text-field v-model="search" label="搜索发件人、收件人或隔离原因" prepend-inner-icon="mdi-magnify" clearable hide-details :disabled="saving" />
      <v-select v-model="domainId" :items="domainOptions" item-title="name" item-value="id" label="邮件域" :loading="domainLoading" :disabled="saving" hide-details />
      <v-select v-model="status" :items="[{ title: '全部状态', value: null }, ...quarantineStatuses]" label="审核状态" :disabled="saving" hide-details />
      <v-select v-model="days" :items="[{ title: '最近 7 天', value: 7 }, { title: '最近 30 天', value: 30 }, { title: '全部时间', value: 0 }]" label="时间范围" :disabled="saving" hide-details />
    </div>
    <div v-if="showSelection" class="d-flex align-center ga-2 mb-4 flex-wrap">
      <v-btn variant="outlined" prepend-icon="mdi-shield-check-outline" :disabled="!selectedRows.length || loading || saving" @click="requestBatch('release')">批量放行</v-btn>
      <v-btn variant="outlined" color="error" prepend-icon="mdi-delete-outline" :disabled="!selectedRows.length || loading || saving" @click="requestBatch('delete')">批量删除</v-btn>
      <span v-if="selectedRows.length" class="text-medium-emphasis">已选 {{ selectedRows.length }} 封</span>
    </div>
    <v-progress-linear v-if="loading || domainLoading" indeterminate color="primary" />
    <v-table>
      <thead><tr>
        <th v-if="showSelection"><v-checkbox-btn :model-value="allSelected" :disabled="!manageable.length || loading || saving" aria-label="选择当前页可审核邮件" @update:model-value="value => selectedIds = value ? manageable.map(row => row.id) : []" /></th>
        <th>邮件流向</th><th>收件域</th><th>隔离原因 / 来源</th><th>隔离时间</th><th>处理状态</th><th class="text-right">操作</th>
      </tr></thead>
      <tbody>
        <tr v-for="record in rows" :key="record.id">
          <td v-if="showSelection"><v-checkbox-btn :model-value="selectedIds.includes(record.id)" :disabled="loading || saving || !manageable.includes(record)" :aria-label="`选择来自 ${record.sender} 的隔离邮件`" @update:model-value="value => toggle(record.id, value)" /></td>
          <td><strong>{{ record.sender || '空信封发件人' }}</strong><small>{{ record.recipients.join('、') }}</small></td>
          <td>{{ domainNames.get(record.domainId) || '—' }}</td>
          <td>{{ record.reason }}<small v-if="record.pluginName || record.pluginId">{{ record.pluginName || record.pluginId }}</small></td>
          <td>{{ date(record.quarantinedAt) }}</td>
          <td><StatusPill :label="label(record.status)" :tone="record.status === 'PendingReview' ? 'warning' : record.status === 'Released' ? 'success' : 'neutral'" /></td>
          <td class="text-right"><v-btn color="primary" variant="text" :disabled="saving" @click="review(record)">查看</v-btn></td>
        </tr>
        <tr v-if="!rows.length && !loading && !domainLoading"><td :colspan="showSelection ? 7 : 6" class="text-center py-10">{{ error ? '读取失败，请重试' : !domains.length ? '没有可访问的隔离域' : '没有符合条件的隔离邮件' }}</td></tr>
      </tbody>
    </v-table>
    <div class="table-footer"><span>共 {{ total }} 封邮件</span><v-pagination v-model="page" :length="pages" :total-visible="5" :disabled="loading || saving" /></div>
  </section>
  <v-dialog v-model="detailOpen" max-width="1080" scrollable :persistent="saving || !!action">
    <v-card v-if="target" title="隔离邮件审阅">
      <v-card-text>
        <v-alert type="warning" variant="tonal" class="mb-4">内容可能包含恶意链接或附件。这里仅显示纯文本，不加载外部图片，不执行邮件 HTML。</v-alert>
        <dl class="review-facts"><div><dt>发件人</dt><dd>{{ target.sender }}</dd></div><div><dt>收件人</dt><dd>{{ target.recipients.join('、') }}</dd></div><div><dt>隔离原因</dt><dd>{{ target.reason }}</dd></div><div v-if="target.pluginName || target.pluginId"><dt>隔离来源</dt><dd>{{ target.pluginName || target.pluginId }}</dd></div><div><dt>来源 IP</dt><dd>{{ target.remoteAddress }}</dd></div><div><dt>审核状态</dt><dd>{{ label(target.status) }}</dd></div><div><dt>审核人 / 时间</dt><dd>{{ target.reviewedBy || '—' }} / {{ date(target.reviewedAt) }}</dd></div><div><dt>审核备注</dt><dd>{{ target.reviewNote || '—' }}</dd></div></dl>
        <v-progress-linear v-if="detailLoading" indeterminate />
        <v-btn v-if="detailError" variant="text" @click="review(target)">重新读取</v-btn>
        <h3 class="my-4">原始 MIME 内容</h3>
        <v-alert v-if="detail?.truncated" type="info" variant="tonal" class="mb-3">邮件较大，页面仅显示前 256K 字符。请下载完整 .eml 文件继续审阅。</v-alert>
        <pre v-if="detail" class="quarantine-raw">{{ detail.content }}</pre>
      </v-card-text>
      <v-card-actions><v-btn :disabled="saving || downloadLoading" @click="detailOpen = false">关闭</v-btn><v-btn prepend-icon="mdi-download" :loading="downloadLoading" :disabled="detailLoading || saving" @click="downloadRaw">下载完整 .eml</v-btn><template v-if="canManage && target.status === 'PendingReview'"><v-btn color="error" :disabled="detailLoading || saving || downloadLoading" @click="requestAction('delete')">删除</v-btn><v-btn color="primary" :disabled="!detail || detailLoading || saving || downloadLoading" @click="requestAction('release')">放行邮件</v-btn></template></v-card-actions>
    </v-card>
  </v-dialog>
  <v-dialog :model-value="!!action" max-width="560" persistent @request-close="cancelAction">
    <v-card :title="`${actionLabel}隔离邮件`"><v-card-text>
      <p v-if="batchTargets.length" class="mb-2">已选 {{ batchTargets.length }} 封邮件</p>
      <p class="mb-4">{{ action === 'release' ? '放行将邮件投递到原收件人的收件箱；请确认内容安全。' : '删除后该记录不能再放行；审核记录仍会保留。' }}</p>
      <v-textarea v-model="note" label="审核备注（可选）" rows="3" :readonly="saving" class="mb-6" />
      <v-text-field v-model="confirmation" :label="`输入「${actionLabel}」确认`" :readonly="saving" autocomplete="off" />
    </v-card-text><v-card-actions><v-btn :disabled="saving" @click="cancelAction">取消</v-btn><v-btn :color="action === 'release' ? 'primary' : 'error'" :loading="saving" :disabled="confirmation !== actionLabel" @click="execute">确认{{ actionLabel }}</v-btn></v-card-actions></v-card>
  </v-dialog>
</template>

<style scoped>
.review-facts { display: grid; grid-template-columns: 1fr 1fr; gap: 16px; margin: 0 0 24px; }
.review-facts dt { color: var(--text-muted); font-size: 12px; }
.review-facts dd { margin: 4px 0 0; overflow-wrap: anywhere; }
.quarantine-raw { max-height: 42vh; overflow: auto; padding: 18px; background: #f5f7fa; border: 1px solid var(--border); border-radius: 8px; white-space: pre-wrap; overflow-wrap: anywhere; font: 12px/1.6 monospace; }
:deep(.v-checkbox-btn .v-icon) { font-size: 19.5px; }
td { max-width: 340px; overflow-wrap: anywhere; }
@media (max-width: 800px) { .review-facts { grid-template-columns: 1fr; } }
</style>
