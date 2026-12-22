<script setup lang="ts">
import { defineAsyncComponent, ref } from 'vue'
import OperationsView from '../../src/views/OperationsView.vue'
import { deliveryStatusPresentation } from '../../src/views/delivery/deliveryPresentation'
import StatusPill from '../../src/components/StatusPill.vue'
import { useAuthStore } from '../../src/stores/auth'
import { copyMessageId, useInspector } from '../lib/inspector'
import ModuleHeader from '../components/ModuleHeader.vue'
import ModuleTabs from '../components/ModuleTabs.vue'
import TablePager from '../components/TablePager.vue'
import { bytes, count, time } from '../lib/format'

const PerformanceWorkspace = defineAsyncComponent(() => import('../performance/PerformanceWorkspace.vue'))
const auth = useAuthStore()
const inspector = useInspector()
const advanced = ref(false)
const icons: Record<string, string> = {
  mail: 'mdi-email-search-outline', status: 'mdi-server-outline', maintenance: 'mdi-clipboard-check-outline', performance: 'mdi-chart-timeline-variant',
}
const descriptions: Record<string, string> = {
  mail: '默认查询近 7 天的邮件。按邮件 ID、Message-ID 或任务 ID 精确查找可跨越时间范围。',
  status: '各实例的资源占用、服务角色和配置应用状态。',
  maintenance: '核对存储完整性、回收清理和配额校验的最近执行结果。',
}
const taskNames: Record<string, string> = { Idle: '空闲', Paused: '暂停', Running: '执行中', Succeeded: '成功', Failed: '失败', Cancelled: '已取消' }
const advancedCount = (form: Record<string, string>) => Object.entries(form)
  .filter(([key, value]) => !['sender', 'recipient', 'deliveryStatus'].includes(key) && value?.trim()).length
function usageRows(usage: { activeDeliveries: number; activeSmtp: number; activeImap: number; activeSmtpMessages?: number;
  deliveryLimit: number; smtpLimit: number; smtpMessageLimit?: number; imapLimit: number }) {
  return [
    { label: '活动投递', value: usage.activeDeliveries, limit: usage.deliveryLimit },
    { label: 'SMTP 连接', value: usage.activeSmtp, limit: usage.smtpLimit },
    ...(usage.smtpMessageLimit ? [{ label: '处理中的邮件', value: usage.activeSmtpMessages, limit: usage.smtpMessageLimit }] : []),
    { label: 'IMAP 连接', value: usage.activeImap, limit: usage.imapLimit },
  ]
}
</script>

<template>
  <OperationsView>
    <template #workspace="{ tabs, tab, select, error, mail, health, maintenance }">
      <ModuleTabs :tabs="tabs.map(item => ({ key: item.value, title: item.label, icon: icons[item.value] ?? 'mdi-tools' }))"
        :active="tab" label="运维中心" @select="select" />
      <div v-if="tab !== 'performance'" class="stack">
        <ModuleHeader :title="tabs.find(item => item.value === tab)?.label || '运维中心'" :description="descriptions[tab]"
          :scene="tab === 'status' ? 'system' : tab === 'maintenance' ? 'archive' : 'operations'">
          <template #actions>
            <template v-if="tab === 'mail'">
              <v-btn variant="outlined" prepend-icon="mdi-refresh" :loading="mail.busy" @click="mail.search(mail.page)">刷新</v-btn>
              <v-btn v-if="auth.can('queue.read')" color="primary" prepend-icon="mdi-send-outline" to="/delivery">投递中心</v-btn>
            </template>
            <template v-else-if="tab === 'maintenance'">
              <v-btn variant="outlined" prepend-icon="mdi-refresh" @click="maintenance.loadMaintenance">刷新</v-btn>
              <v-btn v-if="auth.can('audit.read')" variant="outlined" to="/system/audit">审计日志</v-btn>
              <v-btn color="primary" prepend-icon="mdi-calendar-clock" to="/system/tasks">计划任务</v-btn>
            </template>
            <template v-else-if="tab === 'status'">
              <v-btn variant="outlined" prepend-icon="mdi-refresh" @click="health.loadStatus">刷新</v-btn>
              <v-btn v-if="auth.can('dashboard.read')" color="primary" prepend-icon="mdi-chart-line" to="/monitor">资源监控</v-btn>
            </template>
          </template>
        </ModuleHeader>
        <v-alert v-if="error" type="error" variant="tonal">{{ error }}</v-alert>
        <section v-if="tab === 'mail'" class="sheet">
          <div class="sheet-heading"><h2>邮件追踪 <small class="muted">共 {{ count(mail.total) }} 条记录</small></h2></div>
          <form class="query" @submit.prevent="mail.applyFilters">
            <v-text-field v-model="mail.form.sender" label="信封发件人" prepend-inner-icon="mdi-magnify" hide-details />
            <v-text-field v-model="mail.form.recipient" label="收件人" hide-details />
            <v-select v-model="mail.form.deliveryStatus" :items="[{ title:'全部状态', value: '' }, ...Object.entries(mail.deliveryStates).map(([value,title]) => ({ value, title }))]" label="投递状态" hide-details />
            <div class="row-actions">
              <v-btn variant="outlined" :prepend-icon="advanced ? 'mdi-chevron-up' : 'mdi-filter-variant'" :aria-expanded="advanced" @click="advanced = !advanced">高级筛选{{ advancedCount(mail.form) ? ' (' + advancedCount(mail.form) + ')' : '' }}</v-btn>
              <v-btn variant="text" :disabled="mail.busy" @click="mail.resetFilters">重置</v-btn>
              <v-btn type="submit" color="primary" :loading="mail.busy">查询</v-btn>
            </div>
            <div v-show="advanced" class="extra">
              <v-text-field v-model="mail.form.id" label="邮件 ID" inputmode="numeric" hide-details />
              <v-text-field v-model="mail.form.messageId" label="Message-ID" hide-details />
              <v-text-field v-model="mail.form.jobId" label="任务 ID" inputmode="numeric" hide-details />
              <v-text-field v-model="mail.form.authenticatedAccount" label="实际认证账号" hide-details />
              <v-text-field v-model="mail.form.error" label="最近错误" hide-details />
              <v-select v-model="mail.form.recycled" label="回收站" :items="[{ title:'全部副本', value: '' }, { title:'包含已删除副本', value:'true' }, { title:'包含正常副本', value:'false' }]" hide-details />
              <v-text-field v-model="mail.form.from" type="datetime-local" label="起始时间" hide-details />
              <v-text-field v-model="mail.form.to" type="datetime-local" label="结束时间" hide-details />
            </div>
          </form>
          <div class="table-frame">
            <v-table class="trace">
              <thead><tr><th>邮件 ID / Message-ID</th><th>发件人与收件人</th><th>状态</th><th>尝试</th><th>投递结果</th><th>时间</th><th>操作</th></tr></thead>
              <tbody>
                <tr v-if="mail.busy"><td colspan="7"><v-progress-linear indeterminate color="primary" /></td></tr>
                <tr v-else-if="!mail.rows.length"><td colspan="7" class="text-center py-8">{{ error ? '无法读取邮件记录' : '未找到符合条件的邮件' }}</td></tr>
                <tr v-for="row in mail.rows" v-else :key="row.jobId || row.messageId">
                  <td>
                    <button class="copy" title="复制邮件 ID" @click="copyMessageId(row.messageId)">{{ row.messageId }} <v-icon size="14">mdi-content-copy</v-icon></button>
                    <small class="message-id" :title="row.internetMessageId">{{ row.internetMessageId || '—' }}</small>
                  </td>
                  <td class="flow"><b>{{ row.sender || '空发件人' }}</b><small v-if="row.recipient"><v-icon size="13">mdi-arrow-right</v-icon> {{ row.recipient }}</small></td>
                  <td><StatusPill v-if="row.status" v-bind="deliveryStatusPresentation(row.status)" /><span v-else class="muted">无外发记录</span></td>
                  <td>{{ row.jobId ? row.attempts : '—' }}</td>
                  <td class="reply" :class="{ 'text-error': row.status === 'Failed' }"><span :title="row.lastError">{{ row.lastError || (row.status === 'Delivered' ? '投递完成' : '—') }}</span></td>
                  <td class="when">{{ time(row.nextAttemptAt && (row.status === 'Pending' || row.status === 'Deferred') ? row.nextAttemptAt : row.updatedAt) }}
                    <small>{{ row.status === 'Pending' ? '计划投递' : row.status === 'Deferred' ? '计划重试' : row.jobId ? '最近更新' : '接收时间' }}</small>
                  </td>
                  <td><v-btn size="small" variant="outlined" @click="inspector.open(row.messageId)">详情</v-btn></td>
                </tr>
              </tbody>
            </v-table>
          </div>
          <TablePager fixed :total="mail.total" :page="mail.page" :size="mail.pageSize" :disabled="mail.busy" @page="mail.search" />
        </section>
        <template v-if="tab === 'status'">
          <div v-if="!error && !health.status.length" class="sheet empty-state">尚未收到服务上报</div>
          <section v-for="process in health.status" :key="process.processId" class="sheet instance">
            <div class="sheet-heading">
              <h2><v-icon color="primary" size="20">mdi-server-outline</v-icon> {{ process.instanceName }} <small class="muted">{{ process.roles.join(' / ').toUpperCase() }}</small></h2>
              <StatusPill :tone="process.state === 'applied' ? 'success' : process.state === 'failed' ? 'danger' : 'warning'"
                :label="health.stateNames[process.state] || process.state" />
            </div>
            <div v-if="process.usage" class="readings">
              <div v-for="item in usageRows(process.usage)" :key="item.label">
                <span>{{ item.label }}</span>
                <b>{{ count(item.value) }} <small>/ {{ count(item.limit) }}</small></b>
                <v-progress-linear :model-value="item.value && item.limit ? item.value * 100 / item.limit : 0" height="5" rounded color="primary" />
              </div>
            </div>
            <footer>
              <span>最后上报 {{ time(process.lastSeenAt) }}</span><span>缓存估算 {{ bytes(process.estimatedCacheBytes) }}</span>
              <span v-for="(state, role) in process.usage?.serviceStates" :key="role">{{ role.toUpperCase() }} · {{ state }}</span>
              <span v-if="process.message">{{ process.message }}</span>
            </footer>
          </section>
        </template>
        <section v-if="tab === 'maintenance'" class="sheet">
          <div class="sheet-heading"><h2>检查项目</h2></div>
          <div class="table-frame">
            <v-table>
              <thead><tr><th>任务名称</th><th>任务状态</th><th>上次运行</th><th>最近结果</th><th>处理项数</th></tr></thead>
              <tbody>
                <tr v-for="task in maintenance.relevantTasks" :key="task.id">
                  <td>{{ task.name }}</td><td>{{ taskNames[task.status] || task.status }}</td><td>{{ time(task.lastRunAt) }}</td>
                  <template v-for="last in [maintenance.executions.find(row => row.scheduledTaskId === task.id)]" :key="last?.startedAt">
                    <td>
                      <StatusPill v-if="last" :tone="last.status === 'Succeeded' ? 'success' : last.status === 'Failed' ? 'danger' : 'neutral'" :label="taskNames[last.status] || last.status" />
                      <span v-else>—</span>
                      <small v-if="last?.error">{{ last.error }}</small>
                    </td>
                    <td>{{ count(last?.processedCount) }}</td>
                  </template>
                </tr>
                <tr v-if="!maintenance.relevantTasks.length"><td colspan="5" class="text-center py-8">暂无维护检查记录</td></tr>
              </tbody>
            </v-table>
          </div>
        </section>
      </div>
    </template>
    <template #performance><PerformanceWorkspace /></template>
  </OperationsView>
</template>

<style scoped>
h2 small { font-weight: 400; margin-left: 8px; }
.query, .extra { display: grid; gap: 12px; grid-template-columns: 1fr 1fr minmax(145px, .7fr) auto; margin: 14px 0; }
.extra { grid-column: 1 / -1; margin: 0; grid-template-columns: repeat(4, minmax(0,1fr)); }
.trace :deep(table) { min-width: 950px; }
.trace td { line-height: 1.45; overflow-wrap: anywhere; }
.copy { font-weight: 550; white-space: nowrap; }
.copy .v-icon { color: var(--text-muted); }
.copy:hover { color: var(--color-primary); }
.message-id { max-width: clamp(165px, 15vw, 300px); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.reply { width: 22%; }
.reply span { display: -webkit-box; -webkit-line-clamp: 2; -webkit-box-orient: vertical; overflow: hidden; }
.flow { min-width: 180px; }
.when { white-space: nowrap; }
.readings { display: grid; gap: 16px 27px; grid-template-columns: repeat(auto-fit, minmax(162px,1fr)); font-size: 13px; color: var(--text-secondary); }
.readings b { display: block; margin: 4px 0 8px; font-size: 23px; color: var(--text); }
.readings small { color: var(--text-muted); font-size: 14px; font-weight: 500; }
.instance { overflow-wrap: anywhere; }
.instance footer { margin-top: 17px; padding-top: 10px; border-top: 1px solid var(--border); display: flex; gap: 6px 20px; flex-wrap: wrap; font-size: 12px; color: var(--text-secondary); }
@media (max-width: 1140px) { .extra { grid-template-columns: repeat(2,minmax(0,1fr)); } }
@media (max-width: 885px) {
  .query { grid-template-columns: repeat(2,minmax(0,1fr)); }
  .row-actions { grid-row: 4; grid-column: 1/-1; }
  .query > .v-select { grid-column: 1/-1; }
}
@media (max-width: 560px) { .extra { grid-template-columns: minmax(0,1fr); } }
</style>
