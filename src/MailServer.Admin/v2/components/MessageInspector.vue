<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { useMessageTrace } from '../../src/lib/useMessageTrace'
import StatusPill from '../../src/components/StatusPill.vue'
import { deliveryStatusPresentation } from '../../src/views/delivery/deliveryPresentation'
import { bytes, time } from '../lib/format'
import { copyMessageId, useInspector } from '../lib/inspector'
import FlowArt from '../art/FlowArt.vue'
import TablePager from './TablePager.vue'
import LoadError from './LoadError.vue'

const inspector = useInspector()
const {
  detail, detailLoading, tracking, trackingLoading, trackingError, content, contentLoading, headers, headersLoading,
  attempts, attemptPage, attemptTotal, selectedJob, attemptsLoading, attemptsError, detailError, quarantineStates,
  downloadBusy, resetAttempts, openDetail, toggleDetail, loadTracking, previewHeaders, preview, showAttempts, downloadRaw,
} = useMessageTrace(computed(() => inspector.canReadContent))
const message = computed(() => detail.value?.message)
const tab = ref('tracking')
const tabs = computed(() => [
  { name: 'tracking', label: '收件人追踪', icon: 'mdi-timeline-text-outline' },
  ...(inspector.canReadContent ? [
    { name: 'headers', label: '邮件头', icon: 'mdi-code-tags' },
    { name: 'content', label: '邮件内容', icon: 'mdi-text-box-outline' },
  ] : []),
])

function select(next: string) {
  tab.value = next
  detailError.value = ''
  if (next === 'headers' && !headers.value) void previewHeaders()
  if (next === 'content' && !content.value) void preview()
}
function response(attempt: { smtpStatusCode?: string; response?: string }) {
  const { smtpStatusCode: code, response: text } = attempt
  return code && !text?.startsWith(code) ? [code, text].filter(Boolean).join(' ') : text
}
function retry() {
  if (!detail.value) void openDetail(inspector.id)
  else select(tab.value)
}
watch(() => inspector.id, id => {
  if (!id) return toggleDetail(false)
  tab.value = 'tracking'
  void openDetail(id)
}, { immediate: true })
</script>

<template>
  <v-dialog :model-value="!!inspector.id" max-width="670" content-class="mail-inspector" aria-labelledby="trace-heading"
    @update:model-value="open => { if (!open) inspector.close() }">
    <v-card>
      <header>
        <div>
          <h2 id="trace-heading">邮件追踪</h2>
          <button class="copy" title="复制邮件 ID" @click="copyMessageId(inspector.id)">
            ID {{ inspector.id }} <v-icon size="14">mdi-content-copy</v-icon>
          </button>
        </div>
        <FlowArt scene="delivery" />
        <button class="icon-btn" aria-label="关闭邮件追踪" @click="inspector.close"><v-icon>mdi-close</v-icon></button>
      </header>
      <v-card-text class="trace-body">
        <v-progress-linear v-if="detailLoading" indeterminate aria-label="正在读取邮件记录" />
        <LoadError v-if="detailError" :message="detailError" @retry="retry" />
        <template v-if="message">
          <section class="envelope">
            <h3><v-icon color="primary" size="17">mdi-email-outline</v-icon> {{ message.envelopeFrom || '空发件人' }}</h3>
            <dl>
              <dt>Message-ID</dt><dd>{{ message.internetMessageId || '未记录' }}</dd>
              <dt>接收时间</dt><dd>{{ time(message.receivedAt) }} · {{ bytes(message.size) }}</dd>
              <dt>实际认证账号</dt><dd>{{ message.authenticatedAccountName || '未记录' }}</dd>
              <dt>邮件来源</dt><dd>{{ [message.sourceType, message.sourceIp].filter(Boolean).join(' · ') || '未记录' }}</dd>
            </dl>
            <div class="counts">
              <span>邮箱副本 <b>{{ message.mailboxCopies }}</b></span><span>外发任务 <b>{{ message.deliveryJobs }}</b></span>
              <span>隔离 <b>{{ message.quarantinedCopies }}</b></span><span>已回收 <b>{{ message.recycledCopies }}</b></span>
            </div>
          </section>
          <nav aria-label="邮件详情">
            <button v-for="item in tabs" :key="item.name" :aria-pressed="tab === item.name" @click="select(item.name)">
              <v-icon size="16">{{ item.icon }}</v-icon>{{ item.label }}
            </button>
            <button v-if="tab === 'tracking'" class="icon-btn" aria-label="刷新追踪记录" :disabled="trackingLoading" @click="loadTracking(tracking?.page)">
              <v-icon>mdi-refresh</v-icon>
            </button>
          </nav>
          <template v-if="tab === 'tracking'">
            <v-progress-linear v-if="trackingLoading" indeterminate />
            <LoadError v-if="trackingError" :message="trackingError" @retry="loadTracking(tracking?.page)" />
            <div v-else-if="tracking && !tracking.totalCount" class="empty-state">暂无收件人处理记录</div>
            <article v-for="recipient in tracking?.items" :key="recipient.address">
              <div class="recipient">
                <h3>{{ recipient.address }}</h3>
                <span v-if="recipient.originalRecipient" class="status-pill tint-blue">原始收件人</span>
                <span v-for="state in recipient.quarantine" :key="state" class="status-pill is-warning">{{ quarantineStates[state] || state }}</span>
              </div>
              <p v-for="copy in recipient.mailboxCopies" :key="copy.id">
                <v-icon size="17" :color="copy.deletedAt ? 'warning' : 'success'">{{ copy.deletedAt ? 'mdi-delete-outline' : 'mdi-inbox-arrow-down-outline' }}</v-icon>
                {{ copy.deletedAt ? '本地副本已移入回收站' : copy.mailboxName === 'INBOX' ? '本地已入箱' : '本地邮箱副本' }} · {{ copy.mailboxName }} · UID {{ copy.uid }}
              </p>
              <div v-for="job in recipient.deliveries" :key="job.id" class="delivery">
                <div class="row-actions">
                  <StatusPill v-bind="deliveryStatusPresentation(job.status)" />
                  <span>尝试 {{ job.attempts }} 次</span>
                  <span v-if="job.originRuleId" class="muted">规则转发</span>
                  <button v-if="job.attempts || job.latestAttempt" class="link" :aria-expanded="selectedJob === job.id"
                    @click="selectedJob === job.id ? resetAttempts() : showAttempts(job.id)">
                    {{ selectedJob === job.id ? '收起尝试' : '查看尝试' }}
                    <v-icon size="15">{{ selectedJob === job.id ? 'mdi-chevron-up' : 'mdi-chevron-down' }}</v-icon>
                  </button>
                </div>
                <dl>
                  <dt>任务 ID</dt><dd>{{ job.id }}</dd>
                  <template v-if="job.nextAttemptAt"><dt>{{ job.status === 'Deferred' || job.attempts ? '下次重试' : '可投递时间' }}</dt><dd>{{ time(job.nextAttemptAt) }}</dd></template>
                  <template v-if="job.latestAttempt?.remoteHost"><dt>远端主机</dt><dd>{{ job.latestAttempt.remoteHost }}</dd></template>
                  <template v-if="job.latestAttempt?.response || job.latestAttempt?.smtpStatusCode || job.lastError">
                    <dt>最近响应</dt><dd>{{ job.latestAttempt && response(job.latestAttempt) || job.lastError }}</dd>
                  </template>
                  <template v-if="job.bouncePending != null"><dt>退信通知</dt><dd>{{ job.bouncePending ? '待处理' : '处理失败' }}</dd></template>
                </dl>
                <template v-if="selectedJob === job.id">
                  <v-progress-linear v-if="attemptsLoading" indeterminate />
                  <LoadError v-else-if="attemptsError" :message="attemptsError" @retry="showAttempts(job.id)" />
                  <p v-else-if="!attempts.length">本节点没有保存投递尝试。</p>
                  <ol v-else>
                    <li v-for="attempt in attempts" :key="attempt.attemptNumber">
                      <v-icon :color="attempt.succeeded ? 'success' : attempt.permanentFailure ? 'error' : 'warning'" size="17">{{ attempt.succeeded ? 'mdi-check-circle' : 'mdi-alert-circle' }}</v-icon>
                      <b>第 {{ attempt.attemptNumber }} 次 · {{ attempt.succeeded ? '成功' : attempt.permanentFailure ? '永久失败' : '未成功' }}</b>
                      <time>{{ time(attempt.createdAt) }}</time>
                      <p v-if="attempt.remoteHost" class="muted">{{ attempt.remoteHost }}</p>
                      <p v-if="response(attempt)">{{ response(attempt) }}</p>
                    </li>
                  </ol>
                  <TablePager v-if="attemptTotal > 50" fixed :disabled="attemptsLoading" :page="attemptPage" :size="50" :total="attemptTotal" @page="showAttempts(job.id, $event)" />
                </template>
              </div>
              <p v-if="!recipient.mailboxCopies.length && !recipient.deliveries.length && !recipient.quarantine.length" class="muted">暂无保存的处理结果</p>
            </article>
            <TablePager v-if="tracking && tracking.totalCount > tracking.pageSize" fixed :page="tracking.page" :size="tracking.pageSize" :total="tracking.totalCount" :disabled="trackingLoading" @page="loadTracking" />
          </template>
          <template v-else-if="inspector.canReadContent">
            <v-progress-linear v-if="tab === 'headers' ? headersLoading : contentLoading" indeterminate />
            <pre v-else-if="tab === 'headers' && headers">{{ headers.headers || '未记录邮件头' }}</pre>
            <article v-else-if="tab === 'content' && content">
              <h3>{{ content.subject || '无主题' }}</h3>
              <p class="muted">发件人 {{ content.fromHeader || '未记录' }}</p>
              <p class="muted">附件 {{ content.attachments.join('、') || '无' }}</p>
              <pre>{{ content.text || '没有可预览的文本' }}</pre>
              <p v-if="content.truncated">预览已截断至 256 KiB，可下载原文核查。</p>
              <details><summary>完整邮件头</summary><pre>{{ content.headers }}</pre></details>
            </article>
          </template>
        </template>
      </v-card-text>
      <v-card-actions>
        <v-btn v-if="message && inspector.canReadContent" :loading="downloadBusy" variant="outlined" prepend-icon="mdi-download-outline" @click="downloadRaw">下载原文</v-btn>
        <v-btn variant="flat" color="primary" @click="inspector.close">关闭</v-btn>
      </v-card-actions>
    </v-card>
  </v-dialog>
</template>

<style scoped>
header { display: flex; align-items: center; justify-content: space-between; padding: 14px 19px; border-bottom: 1px solid var(--border); gap: 12px; }
h2 { font-size: 18px; margin-bottom: 4px; }
.copy { font-size: 12px; color: var(--text-secondary); }
.copy:hover { color: var(--color-primary); }
.flow-art { width: 41%; }
.trace-body { color: var(--text); overflow-wrap: anywhere; }
.envelope { padding: 7px 0; }
dl { display: grid; grid-template-columns: 95px minmax(0,1fr); gap: 5px 10px; font-size: 13px; margin: 10px 0; }
dt { color: var(--text-muted); }
dd { margin: 0; }
.counts { display: flex; flex-wrap: wrap; gap: 6px 20px; padding: 9px 12px; background: #f2f6fd; font-size: 12px; border-radius: 6px; color: var(--text-secondary); }
.counts b { color: var(--text); margin-left: 4px; font-size: 14px; }
nav { position: sticky; top: -18px; background: white; display: flex; align-items: center; gap: 6px; border-bottom: 1px solid var(--border); z-index: 1; }
nav button:not(.icon-btn) { display: flex; align-items: center; gap: 6px; font-size: 13px; border-bottom: 2px solid transparent; padding: 10px; }
nav button[aria-pressed=true] { color: var(--color-primary); border-bottom-color: var(--color-primary); font-weight: 620; }
nav .icon-btn, .delivery .link { margin-left: auto; }
article { padding: 14px 0; font-size: 13px; }
article + article { border-top: 1px solid var(--border); }
.recipient { display: flex; gap: 8px; flex-wrap: wrap; align-items: center; }
.delivery { background: #fbfcfe; border: 1px solid var(--border); padding: 12px; border-radius: 6px; margin-top: 10px; }
.delivery dl { margin-bottom: 0; grid-template-columns: 79px minmax(0,1fr); }
ol { position: relative; padding: 0 0 0 8px; list-style: none; border-top: 1px solid var(--border); margin-top: 12px; }
li { position: relative; padding: 11px 0 0 19px; }
li:not(:last-child)::after { content: ''; position: absolute; inset: 24px auto -14px 0; width: 1px; background: var(--border-strong); }
li .v-icon { position: absolute; top: 13px; left: -8px; z-index: 1; background: white; }
time { color: var(--text-secondary); margin-left: 10px; font-size: 12px; }
p { margin: 5px 0; white-space: pre-wrap; }
pre { margin: 12px 0; padding: 12px; white-space: pre-wrap; overflow-wrap: anywhere; font-size: 13px; background: #f6f8fc; }
summary { cursor: pointer; color: var(--color-primary); }
@media (max-width: 480px) {
  nav { gap: 1px; }
  nav button:not(.icon-btn) { padding-inline: 6px; }
  nav .v-icon { display: none; }
  nav .icon-btn .v-icon { display: inline-flex; }
  .flow-art { width: 31%; }
  dl { grid-template-columns: 82px minmax(0,1fr); }
}
</style>
