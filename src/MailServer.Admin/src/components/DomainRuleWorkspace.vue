<script setup lang="ts">
import { showNotification } from '../lib/notifications'
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import PageHeader from './PageHeader.vue'
import { onBeforeRouteLeave, onBeforeRouteUpdate, useRoute, useRouter } from 'vue-router'
import StatusPill from './StatusPill.vue'
import { api, jsonBody } from '../lib/api'
import {
  actionNeedsValues,
  bytesFromSizeInput,
  conditionError,
  fromLocalDateTimeInput,
  localTimezoneLabel,
  nextActionKind,
  normalizeActionsForSave,
  normalizeConditionsForSave,
  operatorWildcardHint,
  ruleActionError,
  ruleActionItems,
  ruleActionLabel,
  ruleActionPairError,
  ruleActionPlaceholder,
  ruleActionRowError,
  ruleConditionSummary,
  ruleOperators,
  ruleTogglePayload,
  sizeUnitOptions,
  splitMessageSize,
  toLocalDateTimeInput,
} from '../lib/mailRuleEditor'

interface RuleCondition {
  field: string
  operator: string
  values: string[]
  /** 邮件大小的编辑器草稿（仅界面使用，不提交）。 */
  sizeAmount?: string
  sizeUnit?: string
}

interface RuleAction {
  kind: string
  values: string[]
}

interface PreviewOutcome {
  name: string
  matchMode: 'All' | 'Any'
  isEnabled: boolean
  matched: boolean
  conditions: Array<RuleCondition & { matched: boolean }>
  actions: RuleAction[]
}

interface RulePreview {
  current: PreviewOutcome | null
  draft: PreviewOutcome
}

interface PreviewSample {
  id: string
  internetMessageId: string | null
  envelopeFrom: string
  receivedAt: string
}

interface MailRule {
  id: string
  name: string
  direction: 'Incoming' | 'Outgoing'
  matchMode: 'All' | 'Any'
  targetMailboxName: string
  isEnabled: boolean
  priority: number
  conditions: RuleCondition[]
  actions: RuleAction[]
}

interface FolderCoverage {
  name: string
  availableAccounts: number
  totalAccounts: number
}

const props = defineProps<{
  domainId: string
  domainName: string
  canManage: boolean
  canPreview?: boolean
}>()

type SectionKey = 'incoming' | 'outgoing'

const sections: Array<{ key: SectionKey; title: string; description: string; icon: string; direction: MailRule['direction'] }> = [
  { key: 'incoming', title: '收信规则', description: '邮件投递给本地账号前执行', icon: 'mdi-inbox-arrow-down-outline', direction: 'Incoming' },
  { key: 'outgoing', title: '发信规则', description: '已认证账号外发时执行', icon: 'mdi-send-outline', direction: 'Outgoing' },
]

const route = useRoute()
const router = useRouter()
const isCreatePage = computed(() => route.name === 'domain-rule-create')
const sectionKeys: SectionKey[] = ['incoming', 'outgoing']
function normalizeSection(value: unknown): SectionKey {
  return sectionKeys.includes(value as SectionKey) ? value as SectionKey : 'incoming'
}

/** 规则分区在 URL 中的位置：保留其它查询参数，清理旧版 tab/section query。 */
function rulesLocation(section: SectionKey) {
  const query = { ...route.query }
  delete query.tab
  delete query.section
  return { name: 'domain-detail' as const, params: { id: props.domainId, tab: 'rules', section }, query }
}

const activeSection = ref<SectionKey>(normalizeSection(route.params.section))
watch(() => route.params.section, value => {
  const next = normalizeSection(value)
  if (next !== activeSection.value) activeSection.value = next
})
watch(activeSection, value => {
  if (isCreatePage.value) return
  const clean = !('tab' in route.query) && !('section' in route.query)
  if (route.params.tab === 'rules' && String(route.params.section ?? '') === value && clean) return
  void router.replace(rulesLocation(value))
}, { immediate: true })

const direction = computed<MailRule['direction']>(() => sections.find(section => section.key === activeSection.value)!.direction)
const isIncoming = computed(() => direction.value === 'Incoming')
const currentSection = computed(() => sections.find(section => section.key === activeSection.value)!)

const rules = ref<MailRule[]>([])
const pageSize = 20
const page = ref(1)
const pageCount = computed(() => Math.max(1, Math.ceil(rules.value.length / pageSize)))
const pageOffset = computed(() => (page.value - 1) * pageSize)
const pageRules = computed(() => rules.value.slice(pageOffset.value, pageOffset.value + pageSize))
const folders = ref<FolderCoverage[]>([])
const loading = ref(false)
const saving = ref(false)

const editorOpen = ref(false)
const editingId = ref<string | null>(null)
const draft = ref({ name: '', matchMode: 'All' as MailRule['matchMode'], isEnabled: true })
const conditions = ref<RuleCondition[]>([])
const actions = ref<RuleAction[]>([])

let loadToken = 0
let unmounted = false
// 当前列表实际对应的「域 + 方向」。切换后旧列表不允许再被操作。
const loadedKey = ref('')
const currentKey = computed(() => `${props.domainId}:${direction.value}`)
/** 列表已加载完成且确实对应当前域与方向，才允许对记录增删改排序。 */
const listReady = computed(() => !loading.value && loadedKey.value === currentKey.value)

/** 当前编辑器内容的稳定序列化，用于判断是否有未保存修改。 */
function editorSnapshot() {
  return JSON.stringify({
    name: draft.value.name,
    matchMode: draft.value.matchMode,
    isEnabled: draft.value.isEnabled,
    conditions: normalizeConditionsForSave(conditions.value.map(condition => ({ field: condition.field, operator: condition.operator, values: [...condition.values] }))),
    actions: normalizeActionsForSave(actions.value.map(action => ({ kind: action.kind, values: [...action.values] }))),
  })
}

let savedSnapshot = ''
const editorDirty = computed(() => editorOpen.value && editorSnapshot() !== savedSnapshot)

function protectPageExit(event: BeforeUnloadEvent) {
  if (!editorDirty.value && !saving.value) return
  event.preventDefault()
  event.returnValue = ''
}

watch(() => editorDirty.value || saving.value, needsProtection => {
  if (needsProtection) window.addEventListener('beforeunload', protectPageExit)
  else window.removeEventListener('beforeunload', protectPageExit)
})

function confirmDiscardDraft(message: string) {
  if (!editorDirty.value) return true
  return globalThis.confirm(message)
}

/** 记录必须来自当前已加载的列表，避免用旧方向/旧域的对象发起写请求。 */
function isRuleInCurrentList(rule: MailRule) {
  return loadedKey.value === currentKey.value && rules.value.some(item => item.id === rule.id)
}

async function load() {
  const token = ++loadToken
  const domainId = props.domainId
  const directionValue = direction.value
  const key = `${domainId}:${directionValue}`
  const creating = isCreatePage.value
  loading.value = true
  // 立即清空旧结果，避免切换分区/域后仍能对旧记录发起操作。
  rules.value = []
  folders.value = []
  loadedKey.value = ''
  try {
    const [nextRules, nextFolders] = await Promise.all([
      creating ? [] : api<MailRule[]>(`/domains/${domainId}/rules?direction=${directionValue}`),
      api<FolderCoverage[]>(`/domains/${domainId}/rule-folders`),
    ])
    if (unmounted || token !== loadToken) return
    rules.value = nextRules
    page.value = Math.min(page.value, pageCount.value)
    folders.value = nextFolders
    loadedKey.value = key
  } catch (cause) {
    if (unmounted || token !== loadToken) return
    rules.value = []
    folders.value = []
    showNotification('error', cause instanceof Error ? cause.message : '邮件规则加载失败')
  } finally {
    if (!unmounted && token === loadToken) loading.value = false
  }
}

onBeforeRouteUpdate((to, from) => {
  const samePage = to.name === from.name && to.params.id === from.params.id && to.params.tab === from.params.tab && to.params.section === from.params.section
  if (samePage) return true
  if (saving.value) return false
  return confirmDiscardDraft(`「${currentSection.value.title}」还有未保存的修改，离开后将丢失。确定离开吗？`)
})

onBeforeRouteLeave(() => {
  if (saving.value) return false
  return confirmDiscardDraft('离开当前页面将丢失未保存的规则修改。确定离开吗？')
})

onBeforeUnmount(() => {
  unmounted = true
  loadToken += 1
  window.removeEventListener('beforeunload', protectPageExit)
})

const folderItems = computed(() => folders.value.map(folder => folder.name))
const fieldItems = [
  { title: '发件人', value: 'Sender' },
  { title: '发件域', value: 'SenderDomain' },
  { title: '收件人', value: 'Recipient' },
  { title: '抄送', value: 'Cc' },
  { title: '收件人或抄送', value: 'RecipientOrCc' },
  { title: '主题', value: 'Subject' },
  { title: '正文', value: 'Body' },
  { title: '附件名', value: 'AttachmentName' },
  { title: '是否有附件', value: 'HasAttachment' },
  { title: '邮件时间', value: 'MessageTime' },
  { title: '邮件大小（字节）', value: 'MessageSize' },
]
const matchModeItems = [
  { title: '满足全部条件', value: 'All' },
  { title: '满足任一条件', value: 'Any' },
]
const actionItems = computed(() => ruleActionItems(direction.value))

const attachmentItems = [
  { title: '有附件', value: 'true' },
  { title: '无附件', value: 'false' },
]

function conditionValueLabel() {
  return '匹配值，支持 * 与 ? 通配符，回车添加'
}

function wildcardHint(condition: RuleCondition) {
  return operatorWildcardHint(condition.operator)
}

/** 邮件大小：数字与单位分开输入，提交前精确换算为字节。 */
function syncSize(condition: RuleCondition) {
  const bytes = bytesFromSizeInput(condition.sizeAmount ?? '', condition.sizeUnit ?? 'MiB')
  condition.values = bytes ? [bytes] : []
}

function setTimePart(condition: RuleCondition, index: number, localValue: unknown) {
  const between = condition.operator === 'Between'
  const next = between ? [condition.values[0] ?? '', condition.values[1] ?? ''] : [condition.values[0] ?? '']
  next[index] = fromLocalDateTimeInput(String(localValue ?? ''))
  condition.values = between ? [next[0] ?? '', next[1] ?? ''] : [next[0] ?? '']
}

function changeConditionOperator(condition: RuleCondition, operator: string) {
  condition.operator = operator
  if (condition.field === 'MessageTime') {
    condition.values = operator === 'Between' ? [condition.values[0] ?? '', condition.values[1] ?? ''] : [condition.values[0] ?? '']
  }
}

function attachmentValue(condition: RuleCondition) {
  return condition.values[0] ?? null
}

function setAttachment(condition: RuleCondition, value: unknown) {
  condition.values = value == null ? [] : [String(value)]
}

/** 新条件的默认字段：优先选当前未使用的字段，避免重复。 */
function nextConditionField() {
  const used = new Set(conditions.value.map(condition => condition.field))
  return fieldItems.find(item => !used.has(item.value))?.value ?? 'Subject'
}

const editorValid = computed(() => {
  if (!draft.value.name.trim() || draft.value.name.trim().length > 128) return false
  if (!conditions.value.length || conditions.value.length > 20) return false
  if (conditions.value.some(condition => conditionError(condition))) return false
  if (conditions.value.some(condition => condition.field === 'MessageSize' && !condition.values.length)) return false
  return !ruleActionError(direction.value, actions.value)
})

function openEditor(rule?: MailRule) {
  editingId.value = rule?.id ?? null
  draft.value = {
    name: rule?.name ?? '',
    matchMode: rule?.matchMode === 'Any' ? 'Any' : 'All',
    isEnabled: rule?.isEnabled ?? true,
  }
  conditions.value = (rule?.conditions ?? []).map(condition => {
    const next: RuleCondition = { field: condition.field, operator: condition.operator, values: [...condition.values] }
    if (next.field === 'MessageSize') {
      const draft = splitMessageSize(next.values[0] ?? '')
      next.sizeAmount = draft.amount
      next.sizeUnit = draft.unit
    }
    return next
  })
  if (!conditions.value.length) conditions.value = [newCondition()]
  actions.value = (rule?.actions ?? []).map(action => ({ kind: action.kind, values: [...action.values] }))
  // 旧规则可能没有执行动作：补一个默认动作并明确提示，避免静默改变规则行为。
  if (!actions.value.length && rule) {
    actions.value = [defaultAction(isIncoming.value)]
    showNotification('warning', '该规则没有执行动作（来自旧版本数据），已默认补充一个动作，请确认后再保存。')
  }
  if (!actions.value.length) actions.value = [defaultAction(isIncoming.value)]
  savedSnapshot = ''
  editorOpen.value = true
  savedSnapshot = editorSnapshot()
}

function defaultAction(incoming: boolean): RuleAction {
  return incoming ? { kind: 'MoveToFolder', values: [] } : { kind: 'ForwardTo', values: [] }
}

/** 放弃草稿并关闭编辑器；调用方负责事先确认。 */
function closeEditor() {
  editorOpen.value = false
  editingId.value = null
  savedSnapshot = ''
}

function requestCloseEditor() {
  if (saving.value) return
  if (isCreatePage.value) {
    void router.replace(rulesLocation(activeSection.value))
    return
  }
  if (!confirmDiscardDraft('当前规则还有未保存的修改，返回列表后将丢失。确定返回吗？')) return
  closeEditor()
}

function newCondition(): RuleCondition {
  const field = nextConditionField()
  return { field, operator: ruleOperators(field)[0]!.value, values: [] }
}

function addCondition() {
  if (conditions.value.length >= 20) return
  conditions.value.push(newCondition())
}

function removeCondition(index: number) {
  if (conditions.value.length <= 1) return
  conditions.value.splice(index, 1)
}

function addAction() {
  if (actions.value.length >= 21) return
  const kind = nextActionKind(direction.value, actions.value)
  if (!kind) return
  actions.value.push({ kind, values: [] })
}

/** 是否还能添加一个不与现有动作冲突的动作。 */
const canAddAction = computed(() => actions.value.length < 21
  && nextActionKind(direction.value, actions.value) !== null)

function removeAction(index: number) {
  actions.value.splice(index, 1)
}

function changeConditionField(condition: RuleCondition, field: string) {
  condition.field = field
  condition.operator = ruleOperators(field)[0]!.value
  condition.values = []
  if (field === 'MessageSize') {
    condition.sizeAmount = ''
    condition.sizeUnit = 'MiB'
  } else {
    delete condition.sizeAmount
    delete condition.sizeUnit
  }
}

function changeActionKind(action: RuleAction, kind: string) {
  action.kind = kind
  action.values = []
}

const moveFolder = computed(() => actions.value.find(action => action.kind === 'MoveToFolder')?.values[0] ?? '')

function editorPayload() {
  return {
    name: draft.value.name.trim(),
    direction: direction.value,
    matchMode: draft.value.matchMode,
    targetMailboxName: moveFolder.value || (isIncoming.value ? 'INBOX' : 'Sent'),
    isEnabled: draft.value.isEnabled,
    conditions: conditions.value.map(condition => ({ field: condition.field, operator: condition.operator, values: [...condition.values] })),
    actions: actions.value.map(action => ({ kind: action.kind, values: [...action.values] })),
  }
}

const sampleId = ref('')
const recentSamples = ref<PreviewSample[] | null>(null)
const samplesLoading = ref(false)
const samplesError = ref('')
const sampleOptions = computed(() => recentSamples.value?.map(sample => ({
  title: `${sample.internetMessageId || sample.id} · ${sample.envelopeFrom || '空信封发件人'}`,
  subtitle: new Date(sample.receivedAt).toLocaleString(),
  value: sample.id,
})) ?? [])
const preview = ref<RulePreview | null>(null)
const previewError = ref('')
const previewing = ref(false)
const previewKey = computed(() => JSON.stringify([props.domainId, editingId.value, editorOpen.value, sampleId.value, editorPayload()]))
watch(previewKey, () => {
  preview.value = null
  previewError.value = ''
})
let sampleRequest = 0
watch(editorOpen, () => {
  sampleId.value = ''
  sampleRequest++
  recentSamples.value = null
  samplesError.value = ''
  samplesLoading.value = false
})

async function loadRecentSamples() {
  if (samplesLoading.value) return
  const request = ++sampleRequest
  samplesLoading.value = true
  samplesError.value = ''
  try {
    const response = await api<{ items: PreviewSample[] }>('/operations/messages?page=1&pageSize=20')
    if (!unmounted && request === sampleRequest) recentSamples.value = response.items
  } catch (cause) {
    if (!unmounted && request === sampleRequest)
      samplesError.value = cause instanceof Error ? cause.message : '邮件列表加载失败'
  } finally {
    if (request === sampleRequest) samplesLoading.value = false
  }
}

async function runPreview() {
  const messageId = sampleId.value.trim()
  if (!editorValid.value || previewing.value || !/^[1-9]\d{0,18}$/.test(messageId)) return
  const key = previewKey.value
  preview.value = null
  previewError.value = ''
  previewing.value = true
  try {
    const response = await api<RulePreview>(`/domains/${props.domainId}/rules/preview`, {
      method: 'POST',
      body: jsonBody({ messageId, ruleId: editingId.value || null, draft: editorPayload() }),
    })
    if (!unmounted && key === previewKey.value) preview.value = response
  } catch (cause) {
    if (!unmounted && key === previewKey.value)
      previewError.value = cause instanceof Error ? cause.message : '规则试运行失败'
  } finally {
    previewing.value = false
  }
}

async function save() {
  if (!editorValid.value || saving.value) return
  // 请求开始时固定目标域、规则 ID、方向与文案，避免保存期间切换页面后串写。
  const domainId = props.domainId
  const ruleId = editingId.value
  const sectionTitle = currentSection.value.title
  const payload = editorPayload()
  saving.value = true
  try {
    if (ruleId) await api(`/domains/${domainId}/rules/${ruleId}`, { method: 'PUT', body: jsonBody(payload) })
    else await api(`/domains/${domainId}/rules`, { method: 'POST', body: jsonBody(payload) })
    if (unmounted) return
    showNotification('success', ruleId ? `${sectionTitle}已保存。` : `${sectionTitle}已创建。`)
    closeEditor()
    if (isCreatePage.value) {
      saving.value = false
      await router.replace(rulesLocation(activeSection.value))
      return
    }
    await load()
  } catch (cause) {
    if (unmounted) return
    showNotification('error', cause instanceof Error ? cause.message : '规则保存失败')
  } finally {
    saving.value = false
  }
}

async function toggleRule(rule: MailRule) {
  if (saving.value || loading.value || !isRuleInCurrentList(rule)) return
  const domainId = props.domainId
  const ruleId = rule.id
  saving.value = true
  try {
    await api(`/domains/${domainId}/rules/${ruleId}`, { method: 'PUT', body: jsonBody(ruleTogglePayload(rule)) })
    const current = rules.value.find(item => item.id === ruleId)
    if (current) current.isEnabled = !current.isEnabled
    showNotification('success', `规则「${rule.name}」已${current?.isEnabled ? '启用' : '停用'}。`)
  } catch (cause) {
    showNotification('error', cause instanceof Error ? cause.message : '规则状态更新失败')
  } finally {
    saving.value = false
  }
}

async function removeRule(rule: MailRule) {
  if (saving.value || loading.value || !isRuleInCurrentList(rule)) return
  if (!globalThis.confirm(`确认删除规则「${rule.name}」？该操作不可撤销。`)) return
  const domainId = props.domainId
  saving.value = true
  try {
    await api(`/domains/${domainId}/rules/${rule.id}`, { method: 'DELETE' })
    showNotification('success', `规则「${rule.name}」已删除。`)
    if (editingId.value === rule.id) closeEditor()
    await load()
  } catch (cause) {
    showNotification('error', cause instanceof Error ? cause.message : '规则删除失败')
  } finally {
    saving.value = false
  }
}

async function moveRule(rule: MailRule, offset: number) {
  if (saving.value || loading.value || !isRuleInCurrentList(rule)) return
  const domainId = props.domainId
  const ordered = [...rules.value]
  const index = ordered.findIndex(candidate => candidate.id === rule.id)
  const target = index + offset
  if (index < 0 || target < 0 || target >= ordered.length) return
  const [moved] = ordered.splice(index, 1)
  ordered.splice(target, 0, moved!)
  saving.value = true
  try {
    await api(`/domains/${domainId}/rules/order`, { method: 'PUT', body: jsonBody({ direction: ordered[0]!.direction, ruleIds: ordered.map(candidate => candidate.id) }) })
    if (unmounted) return
    await load()
    showNotification('success', '规则执行顺序已更新。')
  } catch (cause) {
    if (unmounted) return
    showNotification('error', cause instanceof Error ? cause.message : '规则排序失败')
  } finally {
    saving.value = false
  }
}

function actionSummary(rule: MailRule) {
  if (!rule.actions.length) return rule.direction === 'Incoming' ? `投递到 ${rule.targetMailboxName}` : '保存 Sent 副本'
  return rule.actions.map(action => {
    const label = ruleActionLabel(action.kind, rule.direction)
    return action.values.length ? `${label}：${action.values.join('、')}` : label
  }).join('、')
}

function normalizeTagValues(value: unknown): string[] {
  if (!Array.isArray(value)) return []
  return value.map(item => String(item ?? '').trim()).filter(Boolean)
}

function actionValuePlaceholder(kind: string) {
  return ruleActionPlaceholder(kind)
}

function actionRowError(index: number) {
  return ruleActionRowError(direction.value, actions.value, index)
}

function actionPairError() {
  return ruleActionPairError(direction.value, actions.value)
}

function conditionRowError(condition: RuleCondition) {
  return conditionError(condition)
}
watch([activeSection, () => props.domainId, isCreatePage], () => {
  page.value = 1
  if (isCreatePage.value) openEditor()
  else closeEditor()
  void load()
}, { immediate: true })
</script>

<template>
  <div class="rule-page">
    <v-btn
      v-if="isCreatePage"
      class="rule-back mb-2"
      variant="text"
      prepend-icon="mdi-arrow-left"
      :disabled="saving"
      @click="requestCloseEditor"
    >返回规则列表</v-btn>
    <PageHeader
      :title="isCreatePage ? `新建${currentSection.title}` : currentSection.title"
    >
      <StatusPill v-if="editorOpen && editorDirty" label="未保存" tone="warning" />
      <StatusPill v-else-if="editorOpen" label="编辑中" tone="neutral" />
      <v-btn v-else icon="mdi-refresh" variant="text" aria-label="刷新规则" :loading="loading" :disabled="saving" @click="load" />
      <v-btn
        v-if="canManage && !editorOpen && !isCreatePage"
        color="primary"
        prepend-icon="mdi-plus"
        :disabled="saving || loading"
        :to="{ ...rulesLocation(activeSection), name: 'domain-rule-create' }"
      >新建{{ isIncoming ? '收信' : '发信' }}规则</v-btn>
    </PageHeader>
    <v-card flat class="panel">
      <template v-if="!editorOpen && !isCreatePage">
        <v-table>
          <thead><tr>
            <th scope="col">优先级</th>
            <th scope="col">规则</th>
            <th scope="col">状态</th>
            <th v-if="canManage" scope="col" class="text-right">操作</th>
          </tr></thead>
          <tbody>
            <tr v-for="(rule, index) in pageRules" :key="rule.id">
              <td>{{ pageOffset + index + 1 }}</td>
              <td class="rule-main">
                <b>{{ rule.name }}</b>
                <small>{{ rule.matchMode === 'Any' ? '满足任一条件' : '满足全部条件' }}，{{ actionSummary(rule) }}</small>
                <span class="rule-conditions">
                  <code v-for="(condition, position) in rule.conditions" :key="position">{{ ruleConditionSummary(condition) }}</code>
                </span>
              </td>
              <td><StatusPill :label="rule.isEnabled ? '已启用' : '已停用'" :tone="rule.isEnabled ? 'success' : 'neutral'" /></td>
              <td v-if="canManage" class="text-right"><div class="rule-actions">
                <v-tooltip text="上移（更早执行）"><template #activator="{ props: tip }"><v-btn v-bind="tip" icon="mdi-arrow-up" size="small" variant="text" aria-label="上移规则" :disabled="pageOffset + index === 0 || saving || !listReady" @click="moveRule(rule, -1)" /></template></v-tooltip>
                <v-tooltip text="下移（更晚执行）"><template #activator="{ props: tip }"><v-btn v-bind="tip" icon="mdi-arrow-down" size="small" variant="text" aria-label="下移规则" :disabled="pageOffset + index === rules.length - 1 || saving || !listReady" @click="moveRule(rule, 1)" /></template></v-tooltip>
                <v-tooltip :text="rule.isEnabled ? '停用规则' : '启用规则'"><template #activator="{ props: tip }"><v-btn v-bind="tip" :icon="rule.isEnabled ? 'mdi-toggle-switch' : 'mdi-toggle-switch-off-outline'" size="small" variant="text" :aria-label="rule.isEnabled ? '停用规则' : '启用规则'" :disabled="saving || !listReady" @click="toggleRule(rule)" /></template></v-tooltip>
                <v-tooltip text="编辑规则"><template #activator="{ props: tip }"><v-btn v-bind="tip" icon="mdi-pencil-outline" size="small" variant="text" aria-label="编辑规则" :disabled="saving || !listReady" @click="openEditor(rule)" /></template></v-tooltip>
                <v-tooltip text="删除规则"><template #activator="{ props: tip }"><v-btn v-bind="tip" icon="mdi-delete-outline" size="small" variant="text" color="error" aria-label="删除规则" :disabled="saving || !listReady" @click="removeRule(rule)" /></template></v-tooltip>
              </div></td>
            </tr>
            <tr v-if="loading"><td :colspan="canManage ? 4 : 3"><v-progress-linear indeterminate color="primary" /></td></tr>
            <tr v-else-if="!rules.length"><td :colspan="canManage ? 4 : 3" class="rule-empty">尚未配置{{ currentSection.title }}</td></tr>
          </tbody>
        </v-table>
        <div v-if="!loading" class="table-footer">
          <span>共 {{ rules.length }} 条规则，每页 {{ pageSize }} 条</span>
          <v-pagination v-model="page" :length="pageCount" :total-visible="5" :disabled="saving" />
        </div>
      </template>

      <v-form v-else-if="editorOpen" class="rule-editor" :disabled="saving" :aria-busy="saving" @submit.prevent="save">
        <div v-if="!isCreatePage" class="editor-head">
          <v-btn variant="text" prepend-icon="mdi-arrow-left" :disabled="saving" @click="requestCloseEditor">返回规则列表</v-btn>
          <div><b>编辑{{ currentSection.title }}</b><small>{{ isIncoming ? '邮件投递给本地账号前按顺序执行' : '已认证账号外发时按顺序执行' }}</small></div>
        </div>

        <div class="editor-grid">
          <v-text-field v-model="draft.name" label="规则名称" placeholder="例如：隔离高风险附件" maxlength="128" counter="128" />
          <v-select v-model="draft.matchMode" :items="matchModeItems" label="匹配方式" />
        </div>
        <div class="editor-switch">
          <v-switch v-model="draft.isEnabled" :label="editingId ? '启用该规则' : '创建后立即启用'" hide-details color="primary" />
          <small>停用时规则保留配置但不参与匹配。</small>
        </div>

        <div class="editor-section">
          <div class="editor-section-head">
            <div><b>匹配条件</b><small>文本值支持 * 与 ? 通配符，输入后按回车生成标签</small></div>
            <v-btn size="small" variant="text" prepend-icon="mdi-plus" :disabled="conditions.length >= 20 || saving" @click="addCondition">添加条件</v-btn>
          </div>
          <div v-for="(condition, index) in conditions" :key="`condition-${index}`" class="condition-block">
            <div class="editor-row editor-row--condition">
              <v-select :model-value="condition.field" :items="fieldItems" label="字段" hide-details @update:model-value="value => changeConditionField(condition, value as string)" />
              <v-select :model-value="condition.operator" :items="ruleOperators(condition.field)" label="运算符" hide-details @update:model-value="value => changeConditionOperator(condition, value as string)" />
              <div class="condition-value">
                <v-select
                  v-if="condition.field === 'HasAttachment'"
                  :model-value="attachmentValue(condition)"
                  :items="attachmentItems"
                  label="附件情况"
                  hide-details
                  @update:model-value="value => setAttachment(condition, value)"
                />
                <div v-else-if="condition.field === 'MessageSize'" class="size-input">
                  <v-text-field
                    v-model="condition.sizeAmount"
                    type="number"
                    min="0"
                    label="邮件大小"
                    hide-details
                    @update:model-value="syncSize(condition)"
                  />
                  <v-select
                    v-model="condition.sizeUnit"
                    :items="sizeUnitOptions"
                    label="单位"
                    hide-details
                    @update:model-value="syncSize(condition)"
                  />
                </div>
                <div v-else-if="condition.field === 'MessageTime'" class="time-input">
                  <v-text-field
                    :model-value="toLocalDateTimeInput(condition.values[0] ?? '')"
                    type="datetime-local"
                    :label="condition.operator === 'Between' ? '开始时间' : '时间'"
                    hide-details
                    @update:model-value="value => setTimePart(condition, 0, value)"
                  />
                  <v-text-field
                    v-if="condition.operator === 'Between'"
                    :model-value="toLocalDateTimeInput(condition.values[1] ?? '')"
                    type="datetime-local"
                    label="结束时间"
                    hide-details
                    @update:model-value="value => setTimePart(condition, 1, value)"
                  />
                  <small class="size-note">按浏览器本地时区 {{ localTimezoneLabel() }}，保存时写入明确偏移。</small>
                </div>
                <v-combobox
                  v-else
                  v-model="condition.values"
                  multiple
                  chips
                  closable-chips
                  clearable
                  hide-details
                  :label="conditionValueLabel()"
                  @update:model-value="value => condition.values = normalizeTagValues(value)"
                />
              </div>
              <v-btn icon="mdi-close" size="small" variant="text" aria-label="移除条件" :disabled="conditions.length <= 1 || saving" @click="removeCondition(index)" />
            </div>
            <p v-if="wildcardHint(condition)" class="editor-hint">{{ wildcardHint(condition) }}</p>
            <p v-if="conditionRowError(condition)" class="editor-hint is-error">条件 {{ index + 1 }}：{{ conditionRowError(condition) }}</p>
          </div>
        </div>

        <div class="editor-section">
          <div class="editor-section-head">
            <div><b>执行动作</b><small>{{ isIncoming ? '命中后按列出的动作执行，可同时移动与转发。' : '命中后可保存 Sent 副本到指定文件夹、转发副本，或直接拒绝发信（SMTP 阶段退信）。' }}</small></div>
            <v-btn size="small" variant="text" prepend-icon="mdi-plus" :disabled="!canAddAction || saving" @click="addAction">添加动作</v-btn>
          </div>
          <div v-for="(action, index) in actions" :key="`action-${index}`" class="action-block">
          <div class="editor-row editor-row--action">
            <v-select :model-value="action.kind" :items="actionItems" label="动作" hide-details @update:model-value="value => changeActionKind(action, value as string)" />
            <v-select v-if="action.kind === 'MoveToFolder'" :model-value="action.values[0] ?? null" :items="folderItems" :label="isIncoming ? '目标文件夹' : 'Sent 副本文件夹'" hide-details @update:model-value="value => action.values = value ? [String(value)] : []" />
            <v-combobox
              v-else-if="actionNeedsValues(action.kind)"
              v-model="action.values"
              multiple
              chips
              closable-chips
              clearable
              hide-details
              :label="actionValuePlaceholder(action.kind)"
              @update:model-value="value => action.values = normalizeTagValues(value)"
            />
            <v-text-field v-else v-model="action.values[0]" label="拒绝理由（可留空）" hide-details maxlength="255" />
            <v-btn icon="mdi-close" size="small" variant="text" aria-label="移除动作" :disabled="saving" @click="removeAction(index)" />
          </div>
          <p v-if="actionRowError(index)" class="editor-hint is-error">动作 {{ index + 1 }}：{{ actionRowError(index) }}</p>
          </div>
          <p v-if="actionPairError()" class="editor-hint is-error">{{ actionPairError() }}</p>
        </div>

        <div v-if="canPreview" class="editor-group mt-4">
          <h3>规则试运行</h3>
          <p class="editor-hint">使用样本邮件保存时的信封和原文，只评估当前编辑的规则。</p>
          <v-btn v-if="recentSamples === null" class="mb-2" variant="text" :loading="samplesLoading"
            @click="loadRecentSamples">选择最近邮件</v-btn>
          <v-select v-else-if="sampleOptions.length" :model-value="sampleOptions.some(item => item.value === sampleId) ? sampleId : null"
            :items="sampleOptions" :item-props="item => ({ subtitle: item.subtitle })" label="最近邮件"
            @update:model-value="value => { if (value) sampleId = value }" />
          <p v-else class="editor-hint">暂无可选邮件</p>
          <p v-if="samplesError" role="alert" class="editor-hint is-error">{{ samplesError }}</p>
          <v-text-field v-model="sampleId" label="邮件记录 ID" inputmode="numeric" maxlength="19" hide-details />
          <v-btn class="mt-2" variant="outlined" :loading="previewing"
            :disabled="saving || !editorValid || !/^[1-9]\d{0,18}$/.test(sampleId.trim())"
            @click="runPreview">试运行</v-btn>
          <p v-if="previewError" role="alert" class="editor-hint is-error">{{ previewError }}</p>
          <div v-if="preview" class="mt-3" aria-live="polite">
            <template v-for="entry in [{ label: '已保存规则', result: preview.current }, { label: '草稿规则', result: preview.draft }]" :key="entry.label">
              <section v-if="entry.result" class="mb-3">
                <h4>{{ entry.label }} · {{ entry.result.name }}</h4>
                <p>{{ entry.result.isEnabled ? '已启用' : '已停用' }} · {{ entry.result.matchMode === 'All' ? '匹配全部' : '匹配任一' }} · {{ entry.result.matched ? '条件命中' : '条件未命中' }}</p>
                <ol class="ms-5">
                  <li v-for="(condition, index) in entry.result.conditions" :key="index">
                    {{ condition.matched ? '命中' : '未命中' }} · {{ ruleConditionSummary(condition) }}
                  </li>
                </ol>
                <template v-if="entry.result.actions.length">
                  <p>拟执行动作</p>
                  <ol class="ms-5">
                    <li v-for="(action, index) in entry.result.actions" :key="index">
                      {{ ruleActionLabel(action.kind, direction) }}<template v-if="action.values.length"> · {{ action.values.join('、') }}</template>
                    </li>
                  </ol>
                </template>
                <p v-else>无拟执行动作</p>
              </section>
            </template>
          </div>
        </div>

        <div class="editor-actions">
          <v-spacer />
          <v-btn variant="text" :disabled="saving" @click="requestCloseEditor">取消</v-btn>
          <v-btn color="primary" :disabled="!editorValid || !editorDirty" :loading="saving" @click="save">{{ editingId ? '保存规则' : '创建规则' }}</v-btn>
        </div>
      </v-form>
    </v-card>
  </div>
</template>

<style scoped>
.rule-back { padding-inline-start: 0; }
.rule-main b { color: var(--text); font-size: 13px; }
.rule-main small { color: var(--text-muted); font-size: 11px; }
.rule-conditions { display: flex; flex-wrap: wrap; gap: 6px; }
.rule-conditions code { padding: 2px 7px; color: #3d5170; background: #f1f5fa; border-radius: 5px; font-size: 10.5px; }
.rule-actions { display: flex; justify-content: flex-end; align-items: center; gap: 2px; }
.rule-empty { padding: 30px 20px; color: var(--text-muted); font-size: 12px; text-align: center; }
.rule-editor { padding: 20px 22px 24px; }
.editor-head { display: flex; align-items: center; gap: 14px; margin-bottom: 16px; }
.editor-head div { display: flex; flex-direction: column; }
.editor-head b { color: var(--text); font-size: 15px; }
.editor-head small { color: var(--text-muted); font-size: 11px; }
.editor-grid { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 4px 16px; }
.editor-switch { display: flex; align-items: center; gap: 12px; margin: 4px 0 8px; }
.editor-switch small { color: var(--text-muted); font-size: 11px; }
.editor-section { margin-top: 16px; padding-top: 16px; border-top: 1px solid var(--border); }
.editor-section-head { display: flex; align-items: center; justify-content: space-between; gap: 12px; margin-bottom: 10px; }
.editor-section-head b { display: block; font-size: 13px; }
.editor-section-head small { color: var(--text-muted); font-size: 11px; }
.condition-block, .action-block { padding: 10px 0 4px; border-bottom: 1px dashed var(--border); }
.condition-block:last-of-type, .action-block:last-of-type { border-bottom: 0; }
.editor-row { display: grid; grid-template-columns: 150px 150px minmax(0, 1fr) 40px; gap: 8px; align-items: start; margin-bottom: 8px; }
.editor-row--action { grid-template-columns: 170px minmax(0, 1fr) 40px; }
.condition-value { min-width: 0; }
.size-input { display: grid; grid-template-columns: minmax(0, 1fr) 160px; gap: 8px; }
.time-input { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 8px; }
.size-note { grid-column: 1 / -1; color: var(--text-muted); font-size: 11px; }
.editor-hint { margin: 8px 0 0; color: var(--text-muted); font-size: 11px; }
.editor-hint.is-error { color: var(--error, #c43131); }
.editor-actions { display: flex; align-items: center; gap: 8px; margin-top: 20px; padding-top: 16px; border-top: 1px solid var(--border); }
@media (max-width: 1100px) {
}
@media (max-width: 720px) {
  .editor-grid, .editor-row, .editor-row--action, .size-input, .time-input { grid-template-columns: 1fr; }
}
</style>
