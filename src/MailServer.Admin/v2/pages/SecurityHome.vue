<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue'
import { api } from '../../src/lib/api'
import { useAuthStore } from '../../src/stores/auth'
import SecurityEventTable from '../../src/views/security/SecurityEventTable.vue'
import type { SecurityEvent } from '../../src/views/security/securityEvents'
import ModuleHeader from '../components/ModuleHeader.vue'
import MetricStrip, { type Metric } from '../components/MetricStrip.vue'
import SeriesChart from '../components/SeriesChart.vue'
import LoadError from '../components/LoadError.vue'
import { count } from '../lib/format'
import { useResource } from '../lib/useResource'

interface Protection {
  enabled: boolean
  smtpLogin: { maximumFailures: number; blockMinutes: number }
  imapLogin: { maximumFailures: number; blockMinutes: number }
  maximumTrackedSources: number
}
interface Point { time: string; loginFailures: number; mailQuarantined: number }
const auth = useAuthStore()
const canReview = auth.canAnyDomain('domain.quarantine.read')
const canProtect = auth.can('firewall.read')
const canAudit = auth.can('audit.read')
const days = ref(1)
const trend = useResource(() => api<Point[]>('/security/events/trend?days=' + days.value))
const recent = useResource(() => api<{ items: SecurityEvent[] }>('/security/events?pageSize=6'))
const protection = useResource(() => api<Protection>('/security/connection-protection'))
const firewall = useResource(() => api<{ totalCount: number }>('/firewall/rules/search?page=1&pageSize=5&isEnabled=true'))
const pending = useResource(() => api<number>('/quarantine/pending-count'))
const sources = [
  ...(canReview ? [pending] : []), ...(canProtect ? [firewall, protection] : []), ...(canAudit ? [trend, recent] : []),
]
const busy = computed(() => sources.some(source => source.busy.value))
const errors = computed(() => [...new Set(sources.map(source => source.error.value).filter(Boolean))])
const policy = protection.data
const points = trend.data
const events = recent.data
const metrics = computed<Metric[]>(() => {
  const items: Metric[] = []
  if (canReview) items.push({ title: '待审核邮件', value: count(pending.data.value), tone: 'orange', icon: 'mdi-email-lock-outline', to: '/security/quarantine' })
  if (canProtect) items.push(
    { title: '生效 IP 规则', value: count(firewall.data.value?.totalCount), tone: 'blue', icon: 'mdi-shield-outline', to: '/security/firewall' },
    { title: '连接与登录保护', value: !policy.value ? '—' : policy.value.enabled ? '已启用' : '已停用', tone: policy.value?.enabled ? 'teal' : 'slate', icon: 'mdi-shield-check-outline', to: '/security/connection-protection' },
  )
  if (canAudit) items.push({ title: (days.value === 1 ? '24 小时' : '7 天') + '登录失败', value: count(points.value?.reduce((n, p) => n + p.loginFailures, 0)), tone: 'red', icon: 'mdi-account-alert-outline', to: '/security/events' })
  return items
})
function refresh() { for (const source of sources) void source.load() }
watch(days, () => { trend.reset(); void trend.load() })
onMounted(refresh)
</script>

<template>
  <div class="stack">
    <ModuleHeader title="安全中心" description="查看邮件隔离、异常登录和连接防护状态。" scene="security">
      <template #actions>
        <v-btn variant="outlined" prepend-icon="mdi-refresh" :loading="busy" @click="refresh">刷新</v-btn>
        <v-btn v-if="canReview" color="primary" prepend-icon="mdi-email-lock-outline" to="/security/quarantine">隔离审核</v-btn>
      </template>
    </ModuleHeader>
    <LoadError v-for="message in errors" :key="message" :message="message" @retry="refresh" />
    <MetricStrip :items="metrics" />
    <div v-if="canAudit || canProtect" class="security-grid" :class="{ single: !canAudit || !canProtect }">
      <section v-if="canAudit" class="sheet">
        <div class="sheet-heading">
          <h2>安全事件趋势</h2>
          <div class="periods">
            <button v-for="n in [1, 7]" :key="n" :aria-pressed="days === n" @click="days = n">{{ n === 1 ? '24 小时' : '7 天' }}</button>
          </div>
        </div>
        <SeriesChart v-if="points" title="安全事件趋势" :days="days" :times="points.map(point => point.time)" :lines="[
          { name: '登录失败', data: points.map(p => p.loginFailures), color: '#e36650' },
          { name: '邮件隔离', data: points.map(p => p.mailQuarantined) },
        ]" />
      </section>
      <section v-if="canProtect" class="sheet">
        <div class="sheet-heading">
          <h2>登录保护策略</h2>
          <router-link class="link" to="/security/connection-protection">查看策略 <v-icon size="15">mdi-chevron-right</v-icon></router-link>
        </div>
        <template v-if="policy">
          <article v-for="(rule, label) in { SMTP: policy.smtpLogin, IMAP: policy.imapLogin }" :key="label">
            <v-icon size="22" color="primary">{{ label === 'SMTP' ? 'mdi-email-fast-outline' : 'mdi-inbox-arrow-down-outline' }}</v-icon>
            <div><h3>{{ label }} 登录</h3><p>{{ rule.blockMinutes ? '失败 ' + rule.maximumFailures + ' 次后封禁 ' + rule.blockMinutes + ' 分钟' : '未开启失败封禁' }}</p></div>
          </article>
          <article><v-icon size="22" color="primary">mdi-ip-network-outline</v-icon><div><h3>来源追踪上限</h3><p>{{ count(policy.maximumTrackedSources) }} 个来源地址</p></div></article>
        </template>
      </section>
    </div>
    <section v-if="canAudit" class="sheet">
      <div class="sheet-heading"><h2>最近安全事件</h2><router-link class="link" to="/security/events">查看全部 <v-icon size="15">mdi-chevron-right</v-icon></router-link></div>
      <div class="table-frame"><SecurityEventTable compact :rows="events?.items ?? []" :loading="recent.busy.value" :failed="!!recent.error.value" /></div>
    </section>
  </div>
</template>

<style scoped>
.security-grid { display: grid; gap: var(--gap); grid-template-columns: minmax(0, 1.85fr) minmax(300px, 1fr); --plot-height: 220px; }
.security-grid.single { grid-template-columns: minmax(0, 1fr); }
article { display: flex; align-items: center; gap: 14px; padding: 15px 4px; border-top: 1px solid var(--border); }
article p { margin-top: 3px; font-size: 12px; color: var(--text-secondary); }
.link { font-size: 13px; }
@media (max-width: 830px) { .security-grid { grid-template-columns: minmax(0, 1fr); } }
</style>
