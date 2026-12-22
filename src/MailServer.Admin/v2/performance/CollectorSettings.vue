<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { onBeforeRouteLeave, onBeforeRouteUpdate } from 'vue-router'
import { api, jsonBody } from '../../src/lib/api'
import { useConfirmation } from '../../src/lib/useConfirmation'
import { useAuthStore } from '../../src/stores/auth'
import type { PerformanceSettings, PerformanceSummary } from '../../src/lib/performance'
import StatusPill from '../../src/components/StatusPill.vue'
import LoadError from '../components/LoadError.vue'
import { bytes, count, time } from '../lib/format'
import { useResource } from '../lib/useResource'
import { endpoint, fieldError, portion, recent, settingGroups, summaryQuery } from './model'

const open = defineModel<boolean>({ required: true })
const settings = defineModel<PerformanceSettings>('settings', { required: true })
const props = defineProps<{ diagnosing: boolean; showProcesses: boolean }>()
const auth = useAuthStore()
const ask = useConfirmation()
const canManage = computed(() => auth.can('performance.manage'))
const draft = ref({ ...settings.value })
const busy = ref(false)
const error = ref('')
const notice = ref('')
const processes = ref(false)
const fields = settingGroups.flatMap(group => group.fields)
const dirty = computed(() => draft.value.enabled !== settings.value.enabled || fields.some(f => draft.value[f.key] !== settings.value[f.key]))
const invalid = computed(() => fields.some(f => !!fieldError(f, draft.value[f.key])))
const { data, busy: reading, error: issue, load } = useResource(async () =>
  (await api<PerformanceSummary>(summaryQuery(recent(1), 'operation'))).processes)
watch(open, value => {
  if (!value) return
  draft.value = { ...settings.value }
  processes.value = props.showProcesses
  error.value = ''
  notice.value = ''
})
watch([processes, open], () => { if (open.value && processes.value) void load() })
async function dismiss() {
  if (!open.value) return true
  if (busy.value || (dirty.value && !await ask('采集参数还有未保存的修改，离开后将恢复到上次保存的设置。'))) return false
  open.value = false
  return true
}
onBeforeRouteLeave(dismiss)
onBeforeRouteUpdate(dismiss)

async function submit(action: 'settings' | 'diagnostic') {
  const save = action === 'settings'
  if (busy.value || !canManage.value || (save ? (!dirty.value || invalid.value) : (dirty.value || (!settings.value.enabled && !props.diagnosing)))) return
  busy.value = true
  error.value = ''
  notice.value = ''
  try {
    const updated = await api<PerformanceSettings>(endpoint + '/' + action, {
      method: save ? 'PUT' : 'POST', body: jsonBody(save ? draft.value : { enabled: !props.diagnosing }),
    })
    settings.value = updated
    draft.value = { ...updated }
    notice.value = save ? '已保存采集设置' : updated.diagnosticUntil ? '已开启 15 分钟全量诊断' : '已停止诊断'
  } catch (e) { error.value = e instanceof Error ? e.message : '操作未完成，请稍后重试' }
  finally { busy.value = false }
}
</script>

<template>
  <v-dialog :model-value="open" persistent :max-width="582" aria-label="采集设置" @request-close="dismiss">
    <v-card title="采集设置">
      <div class="bar">
        <div class="periods" role="group" aria-label="采集设置选项">
          <button :aria-pressed="!processes" @click="processes = false">采集参数</button>
          <button :aria-pressed="processes" @click="processes = true">采集进程</button>
        </div>
        <span v-if="!canManage" class="muted"><v-icon size="15">mdi-lock-outline</v-icon> 只读</span>
        <span v-else-if="dirty" class="edited">尚未保存</span>
        <span v-else-if="notice" class="saved" role="status"><v-icon size="16">mdi-check-circle-outline</v-icon> {{ notice }}</span>
      </div>
      <v-card-text>
        <div v-if="processes" class="stack">
          <div class="heading"><p>最近一小时上报的进程及累计计数</p>
            <v-btn size="small" variant="outlined" prepend-icon="mdi-refresh" :loading="reading" @click="load">刷新</v-btn></div>
          <LoadError v-if="issue" :message="issue" @retry="load" />
          <p v-else-if="!reading && !data?.length">最近一小时没有进程上报。</p>
          <article v-for="row in data" :key="row.processId">
            <div class="heading">
              <h3>{{ row.processId }}</h3>
              <StatusPill :label="row.storageUnavailable ? '存储不可用' : '存储可用'" :tone="row.storageUnavailable ? 'danger' : 'success'" />
            </div>
            <p>最近上报 {{ time(row.lastSeenAt) }}</p>
            <div class="heading buffer">缓冲区 <span>{{ bytes(row.bufferBytes) }} / {{ bytes(row.budgetBytes) }}</span></div>
            <v-progress-linear :model-value="portion(row.bufferBytes, row.budgetBytes)" rounded height="6" color="primary" />
            <dl>
              <div><dt>丢弃操作</dt><dd>{{ count(row.droppedOperations) }}</dd></div>
              <div><dt>丢弃聚合</dt><dd>{{ count(row.droppedAggregates) }}</dd></div>
              <div><dt>截断操作</dt><dd>{{ count(row.truncatedOperations) }}</dd></div>
            </dl>
          </article>
        </div>
        <div v-else class="stack">
          <div class="heading">
            <div><h3>启用性能采集</h3><p>记录分钟统计，保留慢操作、错误和超时的详情。</p></div>
            <v-switch v-model="draft.enabled" :disabled="!canManage || busy" aria-label="启用性能采集" hide-details />
          </div>
          <div class="diagnostic heading">
            <div>
              <h3>{{ diagnosing ? '全量诊断中' : '全量诊断' }}</h3>
              <p v-if="diagnosing">自动停止于 {{ time(settings.diagnosticUntil) }}</p>
              <p v-else>15 分钟内尝试保留所有操作，仍受存储预算限制。</p>
              <p v-if="dirty">请先保存或撤销参数修改。</p>
            </div>
            <v-btn v-if="canManage" size="small" variant="outlined" :color="diagnosing ? 'error' : 'primary'"
              :disabled="busy || dirty || (!settings.enabled && !diagnosing)" @click="submit('diagnostic')">{{ diagnosing ? '停止诊断' : '诊断 15 分钟' }}</v-btn>
          </div>
          <section v-for="group in settingGroups" :key="group.label">
            <h3>{{ group.label }}</h3>
            <div class="fields">
              <v-text-field v-for="field in group.fields" :key="field.key" type="number" :label="field.label"
                :model-value="Number.isFinite(draft[field.key]) ? draft[field.key] : ''" :suffix="field.unit"
                :min="field.min" :max="field.max" :step="field.key === 'sampleRate' ? 'any' : 1"
                :readonly="!canManage || busy" :error-messages="fieldError(field, draft[field.key])"
                :hint="field.key === 'sampleRate' ? '输入 0 至 1，当前 ' + count(draft.sampleRate * 100) + '%' : field.key === 'detailBudgetBytes' ? bytes(draft.detailBudgetBytes) : ''"
                persistent-hint @update:model-value="value => draft[field.key] = value?.trim() ? Number(value) : NaN" />
            </div>
          </section>
        </div>
      </v-card-text>
      <v-alert v-if="error" type="error" variant="tonal" class="save-error">{{ error }}</v-alert>
      <v-card-actions>
        <v-btn v-if="dirty && !processes" variant="text" :disabled="busy" @click="draft = { ...settings }; error = ''">撤销修改</v-btn>
        <v-btn variant="outlined" :disabled="busy" @click="dismiss">关闭</v-btn>
        <v-btn v-if="canManage && !processes" color="primary" variant="flat" :disabled="!dirty || invalid" :loading="busy" @click="submit('settings')">保存设置</v-btn>
      </v-card-actions>
    </v-card>
  </v-dialog>
</template>

<style scoped>
.bar, .heading { display: flex; align-items: center; justify-content: space-between; gap: 8px; font-size: 12.5px; }
.bar { padding: 11px var(--page-pad); border-bottom: 1px solid var(--border); flex: none; flex-wrap: wrap; }
.edited { color: var(--color-warning); }
.saved { color: var(--color-success); }
.save-error { flex: none; margin: 0 var(--page-pad) 10px; }
.heading .v-switch { flex: none; }
p { font-size: 12.5px; color: var(--text-secondary); margin-top: 2px; }
.diagnostic { background: #f3f7ff; border: 1px solid #d7e6ff; border-radius: 7px; padding: 10px 13px; }
.fields, dl { display: grid; grid-template-columns: repeat(2, minmax(0,1fr)); gap: 13px; margin-top: 11px; }
section + section { border-top: 1px solid var(--border); padding-top: 12px; }
article { border: 1px solid var(--border); padding: 13px; border-radius: 7px; }
.buffer { margin: 10px 0 5px; }
dl { grid-template-columns: repeat(3, minmax(0, 1fr)); font-size: 12px; color: var(--text-secondary); }
dd { margin: 0; font-size: 17px; color: var(--text); font-weight: 620; }
@media (max-width: 420px) { .fields { grid-template-columns: minmax(0,1fr); } .diagnostic { flex-wrap: wrap; } }
</style>
