<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import PageHeader from '../components/PageHeader.vue'
import StatusPill from '../components/StatusPill.vue'
import WorkspaceTabs from '../components/WorkspaceTabs.vue'
import { useAuthStore } from '../stores/auth'
import { api } from '../lib/api'
import { useMessageTrace } from '../lib/useMessageTrace'
import PerformanceView from './PerformanceView.vue'
import { deliveryStatusPresentation, formatDate } from './delivery/deliveryPresentation'
import type { DeliveryStatus, PagedResult } from './delivery/types'

interface SearchRow {
  messageId: string; internetMessageId?: string; jobId?: string; sender: string; recipient?: string
  status?: DeliveryStatus; attempts: number; lastError?: string; nextAttemptAt?: string; updatedAt: string
}
interface Process { processId: string; instanceName: string; roles: string[]; state: string; message?: string; lastSeenAt: string; estimatedCacheBytes: number; usage?: { activeDeliveries: number; activeSmtp: number; activeImap: number; activeSmtpMessages?: number; deliveryLimit: number; smtpLimit: number; smtpMessageLimit?: number; imapLimit: number; serviceStates?: Record<string, string> } }
interface Task { id: string; type: string; name: string; status: string; lastRunAt?: string }
interface Execution { scheduledTaskId: string; status: string; startedAt: string; processedCount: number; error?: string }

const auth = useAuthStore()
const route = useRoute()
const router = useRouter()
const canMail = computed(() => auth.can('operations.mail.read'))
const canContent = computed(() => canMail.value && auth.can('operations.mail.content.read'))
const {
  selectedMessage, detail, detailLoading, content, headers, headersLoading, tracking, trackingLoading, trackingError,
  attempts, attemptTotal, attemptPage, selectedJob, attemptsLoading, attemptsError, detailError, quarantineStates,
  resetAttempts, loadTracking, openDetail, showAttempts, preview, previewHeaders, downloadRaw, toggleDetail,
} = useMessageTrace(canContent)
const canStatus = computed(() => auth.can('settings.read'))
const canMaintenance = computed(() => auth.can('task.read'))
const tabs = computed(() => [
  ...(canMail.value ? [{ value: 'mail', label: '邮件查询' }] : []),
  ...(canStatus.value ? [{ value: 'status', label: '服务状态' }] : []),
  ...(canMaintenance.value ? [{ value: 'maintenance', label: '维护检查' }] : []),
  ...(auth.can('performance.read') ? [{ value: 'performance', label: '性能分析' }] : []),
])
const tab = computed(() => {
  const requested = route.name === 'performance' ? 'performance' : route.query.tab
  return tabs.value.find(item => item.value === requested)?.value ?? tabs.value[0]?.value ?? ''
})
const emptyFilters = () => ({ id: '', messageId: '', jobId: '', sender: '', recipient: '', authenticatedAccount: '', error: '', from: '', to: '', deliveryStatus: '', recycled: '' })
const form = ref(emptyFilters())
let appliedFilters = emptyFilters()
let searchRequest = 0
const rows = ref<SearchRow[]>([])
const total = ref(0)
const page = ref(1)
const busy = ref(false)
const error = ref('')
const status = ref<Process[]>([])
const tasks = ref<Task[]>([])
const executions = ref<Execution[]>([])
const pageSize = 20
const pageCount = computed(() => Math.max(1, Math.ceil(total.value / pageSize)))
const relevantTasks = computed(() => tasks.value.filter(task => ['storage.integrity-check', 'cleanup.recycle', 'quota.reconcile'].includes(task.type)))
const stateNames: Record<string, string> = { applied: '已应用', applying: '应用中', failed: '暂时无法应用', unreported: '上报过期' }
const deliveryStates: Record<string, string> = {
  Pending: '等待投递', Processing: '投递中', Delivered: '远端已接收', Deferred: '等待重试', Failed: '投递失败',
}

function params(values: Record<string, string | number>) {
  const query = new URLSearchParams()
  for (const [key, value] of Object.entries(values)) if (value != null && String(value).trim()) query.set(key, String(value).trim())
  return query.toString()
}
function applyFilters() {
  appliedFilters = { ...form.value }
  return search()
}
function resetFilters() {
  form.value = emptyFilters()
  return applyFilters()
}
async function search(nextPage = 1) {
  if (!canMail.value) return
  const request = ++searchRequest
  busy.value = true; error.value = ''
  try {
    const filters = { ...appliedFilters, from: appliedFilters.from ? new Date(appliedFilters.from).toISOString() : '',
      to: appliedFilters.to ? new Date(appliedFilters.to).toISOString() : '' }
    const result = await api<PagedResult<SearchRow>>(`/operations/deliveries?${params({ ...filters, page: nextPage, pageSize })}`)
    if (request === searchRequest) {
      rows.value = result.items; total.value = result.totalCount; page.value = result.page
    }
  } catch (e) { if (request === searchRequest) error.value = e instanceof Error ? e.message : '查询失败' }
  finally { if (request === searchRequest) busy.value = false }
}
async function loadStatus() {
  if (!canStatus.value) return
  try { status.value = (await api<{ processes: Process[] }>('/settings/resources/status')).processes }
  catch (e) { error.value = e instanceof Error ? e.message : '服务状态不可用' }
}
async function loadMaintenance() {
  if (!canMaintenance.value) return
  try {
    tasks.value = await api<Task[]>('/tasks')
    executions.value = await api<Execution[]>('/tasks/executions?take=50')
  } catch (e) { error.value = e instanceof Error ? e.message : '维护信息不可用' }
}
function selectTab(value: string) {
  if (value === tab.value) return
  void router.push(value === 'performance' ? { name: 'performance' }
    : { name: 'operations', query: { tab: value } })
}
watch(tab, value => {
  error.value = ''
  ++searchRequest
  busy.value = false
  if (value === 'mail') void search(page.value)
  if (value === 'status') void loadStatus()
  if (value === 'maintenance') void loadMaintenance()
}, { immediate: true })
</script>

<template>
  <slot name="workspace" :tabs="tabs" :tab="tab" :select="selectTab" :error="error"
    :mail="{ form, deliveryStates, applyFilters, resetFilters, rows, total, page, pageSize, search, busy }"
    :health="{ status, stateNames, loadStatus }" :maintenance="{ relevantTasks, executions, loadMaintenance }">
  <PageHeader title="运维中心" />
  <WorkspaceTabs :model-value="tab" :items="tabs" label="运维中心工作区" @update:model-value="selectTab" />
  <v-alert v-if="error" type="error" variant="tonal" class="mb-4">{{ error }}</v-alert>

  <section v-if="tab === 'mail'" class="panel table-panel operations-mail">
    <div class="panel-head">
      <div><h2>邮件查询</h2><p>默认查看最近 7 天。按 ID、Message-ID 或任务 ID 精确查询时，可查找全部现存记录。</p></div>
      <v-btn icon="mdi-refresh" variant="text" aria-label="刷新邮件列表" :loading="busy" @click="search(page)" />
    </div>
    <form class="mail-filters" @submit.prevent="applyFilters">
        <div class="filters">
          <v-text-field v-model="form.id" label="ID" inputmode="numeric" density="compact" hide-details />
          <v-text-field v-model="form.messageId" label="Message-ID" placeholder="Message-ID: <…>" density="compact" hide-details />
          <v-text-field v-model="form.jobId" label="任务 ID" inputmode="numeric" density="compact" hide-details />
          <v-text-field v-model="form.sender" label="信封发件人" density="compact" hide-details />
          <v-text-field v-model="form.recipient" label="收件人" density="compact" hide-details />
          <v-text-field v-model="form.authenticatedAccount" label="实际认证账号" density="compact" hide-details />
          <v-text-field v-model="form.error" label="最近错误" density="compact" hide-details />
          <v-select v-model="form.deliveryStatus" label="投递状态" :items="[{ title: '全部', value: '' }, ...Object.entries(deliveryStates).map(([value, title]) => ({ title, value }))]" density="compact" hide-details />
          <v-text-field v-model="form.from" type="datetime-local" label="起始时间" density="compact" hide-details />
          <v-text-field v-model="form.to" type="datetime-local" label="结束时间" density="compact" hide-details />
          <v-select v-model="form.recycled" label="回收站" :items="[{ title: '全部', value: '' }, { title: '包含已删除副本', value: 'true' }, { title: '包含正常副本', value: 'false' }]" density="compact" hide-details />
        </div>
        <div class="filter-actions">
          <span>共 {{ total }} 条记录</span>
          <v-btn variant="text" size="small" :disabled="busy" @click="resetFilters">重置筛选</v-btn>
          <v-btn type="submit" color="primary" size="small" :loading="busy">应用筛选</v-btn>
        </div>
    </form>
    <v-table class="operations-table">
      <thead><tr><th>邮件流向</th><th>状态</th><th>尝试</th><th>最近错误</th><th>下次动作 / 更新时间</th><th>操作</th></tr></thead>
      <tbody>
        <tr v-if="busy"><td colspan="6"><v-progress-linear indeterminate color="primary" /></td></tr>
        <tr v-else-if="!rows.length"><td colspan="6" class="text-center py-10">没有找到符合筛选条件的邮件记录。</td></tr>
        <tr v-for="row in rows" v-else :key="row.jobId || row.messageId">
          <td class="route-cell">
            <b>{{ row.sender || '空发件人' }}</b>
            <span v-if="row.recipient"><v-icon size="13">mdi-arrow-right</v-icon> {{ row.recipient }}</span>
            <small>ID · {{ row.messageId }}</small>
            <small>Message-ID · {{ row.internetMessageId || '—' }}</small>
          </td>
          <td><StatusPill v-if="row.status" v-bind="deliveryStatusPresentation(row.status)" /><span v-else>无外发记录</span></td>
          <td><b>{{ row.jobId ? row.attempts : '—' }}</b><small v-if="row.jobId">{{ row.attempts ? '次已记录' : '尚未开始' }}</small></td>
          <td class="response-cell"><span :class="{ 'text-error': row.status === 'Failed' }">{{ row.lastError || (row.status === 'Delivered' ? '投递完成' : '—') }}</span></td>
          <td>{{ formatDate(row.nextAttemptAt && (row.status === 'Pending' || row.status === 'Deferred') ? row.nextAttemptAt : row.updatedAt) }}
            <small>{{ row.status === 'Pending' ? '计划投递' : row.status === 'Deferred' ? '计划重试' : row.jobId ? '最近更新' : '接收时间' }}</small>
          </td>
          <td><v-btn size="small" variant="text" prepend-icon="mdi-timeline-text-outline" @click="openDetail(row.messageId)">详情</v-btn></td>
        </tr>
      </tbody>
    </v-table>
    <div class="table-footer"><span>第 {{ page }} / {{ pageCount }} 页，每页 {{ pageSize }} 条</span>
      <v-pagination :model-value="page" :length="pageCount" :disabled="busy" density="compact" @update:model-value="search" />
    </div>
  </section>

  <section v-if="tab === 'status'" class="panel">
    <div class="panel-head"><h2>服务状态</h2><v-btn icon="mdi-refresh" variant="text" aria-label="刷新状态" @click="loadStatus" /></div>
    <p v-if="!status.length" class="overview-entry">尚未收到服务上报。</p>
    <article v-for="process in status" :key="process.processId" class="overview-entry">
      <h3>{{ process.instanceName }} · {{ process.roles.join(' / ').toUpperCase() }} · {{ stateNames[process.state] || process.state }}</h3>
      <div>最后上报：{{ formatDate(process.lastSeenAt) }} · 缓存估算：{{ process.estimatedCacheBytes }} 字节
        <div v-if="process.usage">活动投递 {{ process.usage.activeDeliveries }} / {{ process.usage.deliveryLimit }} · SMTP 连接 {{ process.usage.activeSmtp }} / {{ process.usage.smtpLimit }}<template v-if="process.usage.smtpMessageLimit"> · 活跃邮件处理 {{ process.usage.activeSmtpMessages }} / {{ process.usage.smtpMessageLimit }}</template> · IMAP 连接 {{ process.usage.activeImap }} / {{ process.usage.imapLimit }}</div>
        <div v-for="[role, state] in Object.entries(process.usage?.serviceStates || {})" :key="role">{{ role.toUpperCase() }}：{{ state }}</div>
        <div v-if="process.message">{{ process.message }}</div>
      </div>
    </article>
  </section>

  <section v-if="tab === 'maintenance'" class="panel">
    <div class="panel-head"><h2>维护检查</h2><v-btn icon="mdi-refresh" variant="text" aria-label="刷新检查结果" @click="loadMaintenance" /></div>
    <p v-if="!relevantTasks.length" class="overview-entry">尚无维护检查结果。</p>
    <article v-for="task in relevantTasks" :key="task.id" class="overview-entry">
      <h3>{{ task.name }} · {{ task.status }}</h3>
      <div>上次运行：{{ task.lastRunAt ? formatDate(task.lastRunAt) : '尚未运行' }}
        <div v-if="executions.find(item => item.scheduledTaskId === task.id)" class="mt-2">最近结果：{{ executions.find(item => item.scheduledTaskId === task.id)?.status }} · 处理 {{ executions.find(item => item.scheduledTaskId === task.id)?.processedCount }} 项</div>
      </div>
    </article>
    <div class="overview-entry">
      <v-btn to="/system/tasks" variant="text">查看计划任务</v-btn>
      <v-btn v-if="auth.can('audit.read')" to="/system/audit" variant="text">查看审计日志</v-btn>
    </div>
  </section>

  </slot>
  <slot v-if="tab === 'performance'" name="performance"><PerformanceView /></slot>

  <v-dialog :model-value="Boolean(selectedMessage)" max-width="1000" scrollable @update:model-value="toggleDetail">
    <v-card v-if="selectedMessage" title="邮件详情">
      <v-card-text>
        <v-alert v-if="detailError" type="warning" variant="tonal" class="mb-3">{{ detailError }}</v-alert>
        <p v-if="detailLoading" role="status">正在加载邮件详情…</p>
        <template v-if="detail">
          <dl class="detail-list">
            <div><dt>Message-ID</dt><dd>{{ detail.message.internetMessageId || '未记录' }}</dd></div>
            <div><dt>邮件记录 ID</dt><dd>{{ detail.message.id }}</dd></div>
            <div><dt>信封发件人</dt><dd>{{ detail.message.envelopeFrom || '空发件人' }}</dd></div>
            <div><dt>实际认证账号</dt><dd>{{ detail.message.authenticatedAccountName || '未记录' }}</dd></div>
            <div><dt>来源 IP</dt><dd>{{ detail.message.sourceIp || '未记录' }}</dd></div>
          </dl>
          <section class="mt-4" aria-labelledby="recipient-tracking-heading">
            <div class="tracking-heading">
              <h3 id="recipient-tracking-heading">按收件人追踪投递</h3>
              <v-btn size="small" variant="text" :loading="trackingLoading" @click="loadTracking(tracking?.page ?? 1)">刷新</v-btn>
            </div>
            <v-alert v-if="trackingError" type="warning" variant="tonal" class="mb-3">{{ trackingError }}</v-alert>
            <p v-if="trackingLoading && !tracking" role="status">正在加载投递记录…</p>
            <p v-if="tracking && !tracking.totalCount">没有保存的收件人处理记录。</p>
            <article v-for="recipient in tracking?.items ?? []" :key="recipient.address" class="tracking-recipient">
              <h4>{{ recipient.address }}</h4>
              <div class="tracking-tags">
                <span v-if="recipient.originalRecipient">原始收件人</span>
                <span v-for="state in recipient.quarantine" :key="state">{{ quarantineStates[state] || state }}</span>
              </div>
              <p v-for="copy in recipient.mailboxCopies" :key="copy.id">
                {{ copy.deletedAt ? '本地副本已移入回收站' : copy.mailboxName === 'INBOX' ? '本地已入箱' : '本地邮箱副本' }}
                · {{ copy.mailboxName }} · UID {{ copy.uid }}
              </p>
              <div v-for="delivery in recipient.deliveries" :key="delivery.id" class="tracking-job">
                <p><strong>{{ deliveryStates[delivery.status] || delivery.status }}</strong> · 尝试 {{ delivery.attempts }} 次<template v-if="delivery.originRuleId"> · 规则转发</template></p>
                <p>任务 ID {{ delivery.id }}</p>
                <p v-if="delivery.nextAttemptAt">{{ delivery.status === 'Deferred' || delivery.attempts ? '下次重试' : '可投递时间' }} · {{ new Date(delivery.nextAttemptAt).toLocaleString() }}</p>
                <p v-if="delivery.bouncePending === true">退信通知待处理</p>
                <p v-if="delivery.bouncePending === false">退信通知处理失败</p>
                <p v-if="delivery.latestAttempt?.remoteHost">远端 · {{ delivery.latestAttempt.remoteHost }}</p>
                <p v-if="delivery.latestAttempt?.smtpStatusCode || delivery.latestAttempt?.response" class="tracking-response">
                  最近尝试响应 · {{ delivery.latestAttempt?.smtpStatusCode }} {{ delivery.latestAttempt?.response }}
                </p>
                <p v-else-if="delivery.lastError" class="tracking-response">记录的错误 · {{ delivery.lastError }}</p>
                <v-btn v-if="delivery.attempts || delivery.latestAttempt" size="small" variant="text" :aria-expanded="selectedJob === delivery.id"
                  @click="selectedJob === delivery.id ? resetAttempts() : showAttempts(delivery.id)">{{ selectedJob === delivery.id ? '收起尝试' : '查看尝试' }}</v-btn>
                <div v-if="selectedJob === delivery.id" class="tracking-attempts">
                  <p v-if="attemptsLoading" role="status">正在加载投递尝试…</p>
                  <p v-else-if="attemptsError" role="alert">{{ attemptsError }}</p>
                  <p v-else-if="!attempts.length">本节点没有保存投递尝试。</p>
                  <p v-for="attempt in attempts" :key="attempt.attemptNumber" class="tracking-response">
                    第 {{ attempt.attemptNumber }} 次 · {{ attempt.succeeded ? '成功' : '失败' }} · {{ new Date(attempt.createdAt).toLocaleString() }}
                    <template v-if="attempt.remoteHost"> · {{ attempt.remoteHost }}</template>
                    <template v-if="attempt.smtpStatusCode || attempt.response"> · {{ attempt.smtpStatusCode }} {{ attempt.response }}</template>
                  </p>
                  <v-btn v-if="!attemptsLoading && attemptPage > 1" size="small" @click="showAttempts(delivery.id, attemptPage - 1)">上一页尝试</v-btn>
                  <v-btn v-if="!attemptsLoading && attemptTotal > attemptPage * 50" size="small" @click="showAttempts(delivery.id, attemptPage + 1)">下一页尝试</v-btn>
                </div>
              </div>
              <p v-if="!recipient.mailboxCopies.length && !recipient.deliveries.length && !recipient.quarantine.length">暂无保存的处理结果</p>
            </article>
            <div v-if="tracking && tracking.totalCount > tracking.pageSize" class="tracking-heading mt-2">
              <span>共 {{ tracking.totalCount }} 个地址 · 第 {{ tracking.page }} 页</span>
              <div>
                <v-btn size="small" :disabled="trackingLoading || tracking.page <= 1" @click="loadTracking(tracking.page - 1)">上一页收件人</v-btn>
                <v-btn size="small" :disabled="trackingLoading || tracking.totalCount <= tracking.page * tracking.pageSize" @click="loadTracking(tracking.page + 1)">下一页收件人</v-btn>
              </div>
            </div>
          </section>
          <template v-if="headers">
            <h3 class="mt-4">邮件头</h3>
            <pre class="content-preview">{{ headers.headers }}</pre>
          </template>
          <template v-if="content">
            <h3 class="mt-4">邮件头 From：{{ content.fromHeader || '未记录' }}</h3>
            <p>主题：{{ content.subject || '无主题' }}</p>
            <p>附件：{{ content.attachments.join(', ') || '无' }}</p>
            <pre class="content-preview">{{ content.text }}</pre>
            <p v-if="content.truncated">预览已截断至 256 KiB，可下载原文核查。</p>
            <details><summary>完整邮件头</summary><pre class="content-preview">{{ content.headers }}</pre></details>
          </template>
        </template>
      </v-card-text>
      <v-card-actions class="flex-wrap"><v-btn v-if="detail && canContent" :loading="headersLoading" @click="previewHeaders">仅看邮件头</v-btn><v-btn v-if="detail && canContent" @click="preview">预览内容</v-btn><v-btn v-if="detail && canContent" @click="downloadRaw">下载原文</v-btn><v-spacer /><v-btn @click="toggleDetail(false)">关闭</v-btn></v-card-actions>
    </v-card>
  </v-dialog>
</template>

<style scoped>
.operations-mail { min-width: 0; }
.mail-filters { padding: 16px 18px; border-block: 1px solid var(--border); }
.filters { display: grid; grid-template-columns: repeat(auto-fit, minmax(min(100%, 185px), 1fr)); gap: 12px; }
.filter-actions { display: flex; flex-wrap: wrap; justify-content: flex-end; align-items: center; gap: 8px; margin-top: 12px; }
.filter-actions span, .operations-table small { color: var(--text-muted); font-size: 12px; }
.operations-table :deep(table) { min-width: 850px; }
.operations-table :deep(td) { padding-block: 8px; }
.operations-table small, .route-cell > * { display: block; }
.route-cell { width: 36%; min-width: 240px; overflow-wrap: anywhere; }
.route-cell span { margin-block: 4px; color: var(--text-secondary); }
.response-cell { max-width: 260px; overflow-wrap: anywhere; }
.response-cell span { display: -webkit-box; overflow: hidden; -webkit-box-orient: vertical; -webkit-line-clamp: 2; }
.overview-entry { padding: 16px 18px; border-top: 1px solid var(--border); overflow-wrap: anywhere; }
.overview-entry h3 { font-size: 14px; margin-bottom: 6px; }
.detail-list { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 12px; }
.detail-list dt { color: var(--text-muted); }
.detail-list dd { margin: 0; overflow-wrap: anywhere; }
.tracking-heading, .tracking-tags { display: flex; align-items: center; flex-wrap: wrap; gap: 8px; }
.tracking-heading { justify-content: space-between; }
.tracking-recipient { padding: 12px 0; border-top: 1px solid var(--border); overflow-wrap: anywhere; }
.tracking-tags { color: var(--text-muted); font-size: .875rem; }
.tracking-job { margin-top: 8px; padding-inline-start: 12px; border-inline-start: 2px solid var(--border); }
.tracking-attempts { padding-inline-start: 12px; }
.tracking-response { white-space: pre-wrap; }
.content-preview { white-space: pre-wrap; overflow-wrap: anywhere; max-height: 420px; overflow: auto; }
@media (max-width: 700px) { .detail-list { grid-template-columns: 1fr; } }
</style>
