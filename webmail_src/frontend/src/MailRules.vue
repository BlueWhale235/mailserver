<script setup>
import { onMounted, ref } from 'vue'
import { postMailbox } from './gateway.js'
import { fields, folderName } from './mailRules.js'
import Icon from './Icon.vue'

const props = defineProps({ mailbox: Object })
const emit = defineEmits(['busy'])
const rules = ref([])
const dialog = ref(null)
const draft = ref({})
const pending = ref('')
const removing = ref(false)
const busy = ref(false)
const error = ref('')
const ready = ref(false)
const hasBackup = ref(false)
let original
const snapshot = rules => JSON.stringify(rules, ['name', 'field', 'op', 'values', 'folder', 'enabled'])
const index = ref(-1)
const post = (action, data = {}) => postMailbox('actions/settings-' + action, props.mailbox.csrfToken, data)
const destination = name => props.mailbox.folders.find(f => folderName(f) === name)?.name || '收件箱（原文件夹已删除）'
const describe = r => fields[r.field] + (r.op === 'is' ? '等于' : '包含') + '「' + r.values.join('、') + '」 → ' + destination(r.folder)

onMounted(async () => {
  try {
    const settings = await post('get')
    hasBackup.value = settings.hasLegacyBackup
    rules.value = settings.rules || []
    original = snapshot(rules.value)
    ready.value = true
  } catch (e) { error.value = e.message }
})
function edit(i, remove = false) {
  index.value = i
  removing.value = remove
  error.value = ''
  pending.value = ''
  draft.value = i === -1 ? { field: 'From', op: 'contains', values: [], folder: '', name: '', enabled: true }
    : { ...rules.value[i], values: [...rules.value[i].values] }
  dialog.value.showModal()
}
async function save(next) {
  if (busy.value) return
  busy.value = true
  emit('busy', true)
  error.value = ''
  try {
    const latest = await post('get')
    if (snapshot(latest.rules || []) !== original) throw new Error('收信规则已发生变化，请刷新后重试。')
    await post('save', { ...latest, rules: next })
    original = snapshot(next)
    rules.value = next
    dialog.value.close()
  } catch (e) { error.value = e.message }
  finally { busy.value = false; emit('busy', false) }
}
function addValue() {
  const value = pending.value.trim()
  if (value && !draft.value.values.includes(value)) draft.value.values.push(value)
  pending.value = ''
}
function commitValue(event) {
  if (event.isComposing) return
  event.preventDefault()
  addValue()
}
function submit() {
  if (!removing.value) {
    addValue()
    if (!draft.value.values.length) { error.value = '请添加匹配内容。'; return }
  }
  const next = [...rules.value]
  if (removing.value) next.splice(index.value, 1)
  else if (index.value === -1) next.push(draft.value)
  else next[index.value] = draft.value
  save(next)
}
function move(i, step) {
  const next = [...rules.value]
  next.splice(i + step, 0, ...next.splice(i, 1))
  save(next)
}
</script>

<template>
  <p v-if="hasBackup" role="status">旧版自定义过滤内容已停用，原文保留在服务器。请核对下方规则并补充缺少的条件。</p>
  <div class="rule-tools">
    <button class="button primary" :disabled="busy || !ready" @click="edit(-1)"><Icon name="plus"/>新建收信规则</button>
    <p>新邮件按列表顺序匹配，命中第一条已启用的规则后停止。</p>
  </div>
  <p v-if="error && !dialog?.open" role="alert">{{ error }}</p>
  <div v-if="ready && !rules.length" class="empty-rules">暂无可视化规则</div>
  <div v-for="(rule, i) in rules" :key="i" class="rule">
    <div class="order">
      <button class="icon-button" aria-label="上移" :disabled="busy || !i" @click="move(i,-1)"><Icon name="chevron"/></button>
      <button class="icon-button" aria-label="下移" :disabled="busy || i === rules.length-1" @click="move(i,1)"><Icon name="chevron"/></button>
    </div>
    <div class="summary"><strong v-if="rule.name">{{ rule.name }}</strong><p>{{ describe(rule) }}</p></div>
    <button role="switch" class="toggle" :aria-checked="rule.enabled" :aria-label="rule.name || describe(rule)" :disabled="busy"
      @click="save(rules.map((r,j) => i === j ? { ...r, enabled: !r.enabled } : r))"></button>
    <button class="text-button" :disabled="busy" @click="edit(i)">编辑</button>
    <button class="text-button danger" :disabled="busy" @click="edit(i,true)">删除</button>
  </div>
  <dialog ref="dialog" class="rule-dialog" aria-labelledby="rule-title" @cancel.prevent="!busy && dialog.close()" @close="error = ''">
    <form @submit.prevent="submit">
      <header><h2 id="rule-title">{{ removing ? '删除收信规则？' : index === -1 ? '新建收信规则' : '编辑收信规则' }}</h2>
        <button type="button" class="icon-button" aria-label="关闭" :disabled="busy" @click="dialog.close()"><Icon name="close"/></button>
      </header>
      <p v-if="removing">{{ draft.name || describe(draft) }}</p>
      <template v-else>
        <label>规则名称<input v-model.trim="draft.name" maxlength="80" placeholder="可选，留空时显示规则内容"/></label>
        <div><strong>匹配以下任一内容</strong>
          <div class="condition">
            <select v-model="draft.field" aria-label="匹配字段"><option v-for="(text, key) in fields" :key="key" :value="key">{{ text }}</option></select>
            <select v-model="draft.op" aria-label="匹配方式"><option value="contains">包含</option><option value="is">等于</option></select>
            <div class="pills" @click.self="$refs.matchInput.focus()">
              <span v-for="(value, i) in draft.values" :key="value">{{ value }}
                <button type="button" :aria-label="'移除 ' + value" @click="draft.values.splice(i, 1)">×</button>
              </span>
              <input ref="matchInput" v-model="pending" aria-label="匹配内容" placeholder="输入后按回车" maxlength="512"
                @keydown.enter="commitValue" @blur="addValue" @keydown.backspace="!pending && draft.values.pop()"/>
            </div>
          </div>
        </div>
        <label>投递到<select v-model="draft.folder" required><option disabled value="">选择文件夹</option>
          <option v-for="f in mailbox.folders" :key="f.id" :value="folderName(f)">{{ f.name }}</option>
        </select></label>
        <label class="enabled"><input type="checkbox" v-model="draft.enabled"/>启用此规则</label>
      </template>
      <p v-if="error" role="alert">{{ error }}</p>
      <footer><button class="button subtle" type="button" :disabled="busy" @click="dialog.close()">取消</button>
        <button class="button primary" :class="{ remove: removing }" :disabled="busy">{{ removing ? '确认删除' : '保存规则' }}</button>
      </footer>
    </form>
  </dialog>
</template>

<style scoped>
.rule-tools,.rule,.order,header,footer,.enabled { display:flex; align-items:center; gap:14px; }
.rule-tools { flex-wrap:wrap; color:#57697c; margin-bottom:22px; }
.rule { padding:14px 6px; border-top:1px solid var(--line); }
.summary { flex:1; overflow-wrap:anywhere; }
.summary strong + p { margin-top:6px; font-size:13px; color:#546579; }
.order { gap:0; }
.order button { padding:0 4px; }
.order button:first-child { transform:rotate(180deg); }
.order button:disabled { opacity:.28; }
.toggle { width:36px; height:21px; padding:3px; border:0; border-radius:12px; background:#9baabc; }
.toggle:before { content:''; display:block; background:white; width:15px; height:15px; border-radius:50%; }
.toggle[aria-checked=true] { background:var(--accent); }
.toggle[aria-checked=true]:before { margin-left:auto; }
.danger,[role=alert] { color:#b52d35; }
.empty-rules { padding:60px 0; text-align:center; color:#647689; border-top:1px solid var(--line); }
dialog { width:min(580px,94vw); border:none; border-radius:12px; padding:0; color:inherit; box-shadow:0 10px 40px #132d5233; }
dialog::backdrop { background:#172c4959; }
form { display:grid; gap:20px; padding:20px 24px; overflow-wrap:anywhere; grid-template-columns:minmax(0,1fr); }
header { justify-content:space-between; }
footer { justify-content:end; border-top:1px solid var(--line); padding-top:16px; }
h2 { font-size:18px; }
label:not(.enabled) { display:grid; gap:9px; font-weight:600; }
input:not([type=checkbox]),select { padding:9px; border:1px solid #ced9e7; border-radius:6px; background:white; font:inherit; font-weight:400; min-width:0; }
.condition { display:grid; grid-template-columns:110px 90px minmax(0,1fr); gap:8px; margin-top:10px; }
.button.remove { background:#b52d35; }
.pills { display:flex; align-items:center; gap:5px; flex-wrap:wrap; padding:5px; border:1px solid #ced9e7; border-radius:6px; min-width:0; }
.pills:focus-within { border-color:var(--accent); }
.pills span { display:inline-flex; align-items:center; max-width:100%; border-radius:16px; padding:3px 5px 3px 10px; background:#e4f0ff; color:#125fae; font-size:13px; }
.pills button { background:transparent; border:none; font-size:16px; }
.condition .pills input { border:0; outline:none; padding:4px; flex:1 1 110px; }
.condition { align-items:start; }
@media(max-width:620px) {
  .condition { grid-template-columns:1fr 1fr; }
  .pills { grid-column:1/-1; }
  .rule { flex-wrap:wrap; }
  .summary { flex-basis:calc(100% - 80px); }
  .toggle { margin-right:auto; }
}
</style>
