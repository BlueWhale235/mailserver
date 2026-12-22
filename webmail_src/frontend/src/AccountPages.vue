<script>
export const accountPages = [
  { id: 'devices', path: '/settings/devices', label: '登录设备', icon: 'settings' },
  { id: 'folders', path: '/settings/folders', label: '新建文件夹', title: '文件夹管理', icon: 'folder' },
  { id: 'rules', path: '/settings/rules', label: '收信规则', icon: 'filter' },
  { id: 'settings', path: '/settings', label: '邮箱设置', icon: 'settings' },
]
</script>

<script setup>
import { computed, ref } from 'vue'
import { postMailbox } from './gateway.js'
import Icon from './Icon.vue'
import SessionDevices from './SessionDevices.vue'
import MailRules from './MailRules.vue'
import { useActions } from '../../wwwroot/actions.js'

const props = defineProps({ mailbox: Object, page: String })
const emit = defineEmits(['navigate', 'back', 'reload', 'deleted'])
const current = accountPages.find(item => item.id === props.page)
const actions = useActions({
  get mailbox() { return { csrfToken: props.mailbox.csrfToken } },
  reload: () => emit('reload'),
  onSaved: text => emit('back', text),
})
const { state, fields: Fields } = actions
const initialize = { folders: actions.folder, settings: actions.settings }[props.page]
initialize?.()
const target = ref(null)
const confirmation = ref(null)
const hasChildren = computed(() => target.value && props.mailbox.folders.some(f => f.name.startsWith(target.value.name + '/')))
const deletionError = ref('')
function askDelete(folder) {
  target.value = folder
  deletionError.value = ''
  confirmation.value.showModal()
}
async function deleteFolder() {
  if (state.busy) return
  state.busy = true
  try {
    const folderId = target.value.id
    await postMailbox('actions/folder-delete', props.mailbox.csrfToken, { folderId })
    confirmation.value.close()
    emit('deleted', folderId)
  } catch (error) { deletionError.value = error.message }
  finally { state.busy = false }
}
</script>

<template>
  <div class="workspace account-work">
    <header class="topbar">
      <div class="wordmark"><img :src="$assetBase + 'webmail-logo.svg'" alt="Webmail"></div>
      <button class="button subtle" type="button" :disabled="state.busy" @click="emit('back')"><Icon name="back"/>返回邮箱</button>
      <span class="address">{{ mailbox.address }}</span>
    </header>
    <nav aria-label="邮箱管理">
      <button v-for="item in accountPages" :key="item.id" type="button" class="folder" :disabled="state.busy"
        :class="{ active: page === item.id }" :aria-current="page === item.id ? 'page' : undefined" @click="emit('navigate', item.id)">
        <Icon :name="item.icon"/>{{ item.id === 'folders' ? '文件夹' : item.label }}
      </button>
    </nav>
    <main class="account-content">
      <h1>{{ current.title || current.label }}</h1>
      <SessionDevices v-if="page === 'devices'" :csrf-token="mailbox.csrfToken"/>
      <MailRules v-else-if="page === 'rules'" :mailbox="mailbox" @busy="state.busy = $event"/>
      <template v-else>
        <form v-if="state.modal" class="editor account-form" :class="{ inline: page === 'folders' }" @submit.prevent="actions.save">
          <div class="fields" :inert="state.busy"><Fields /></div>
          <p v-if="state.error" class="failure" role="alert">{{ state.error }}</p>
          <button type="submit" class="button primary" :disabled="state.busy">{{ state.busy ? '提交中…' : page === 'folders' ? '新建文件夹' : '保存' }}</button>
        </form>
        <p v-else-if="state.busy">正在加载…</p>
        <p v-else role="alert">{{ state.notice || '加载失败' }} <button class="text-button" @click="initialize()">重试</button></p>
        <table v-if="page === 'folders'">
          <thead><tr><th>文件夹名称</th><th>未读邮件</th><th>总邮件</th><th>操作</th></tr></thead>
          <tbody><tr v-for="folder in mailbox.folders" :key="folder.id">
            <td><Icon :name="({ sent: 'send', draft: 'file', junk: 'warning', archive: 'folder' })[folder.icon] || folder.icon"/>{{ folder.name }}</td>
            <td :class="{ unread: folder.unreadCount > 0 }">{{ folder.unreadCount }}</td><td>{{ folder.totalCount }}</td>
            <td><button v-if="folder.canDelete" type="button" class="text-button remove" :disabled="state.busy" @click="askDelete(folder)">删除</button></td>
          </tr></tbody>
        </table>
        <dialog ref="confirmation" aria-labelledby="delete-folder" @cancel.prevent="!state.busy && confirmation.close()">
          <h2 id="delete-folder">删除文件夹「{{ target?.name }}」？</h2>
          <p v-if="hasChildren">请先删除子文件夹。</p>
          <template v-else>
            <p>其中的 {{ target?.totalCount }} 封邮件将移回收件箱，邮件和标记会保留。</p>
            <p v-if="deletionError" class="failure" role="alert">{{ deletionError }}</p>
          </template>
          <footer>
            <button class="button subtle" autofocus :disabled="state.busy" @click="confirmation.close()">取消</button>
            <button v-if="target && !hasChildren" class="button primary" :disabled="state.busy" @click="deleteFolder">{{ state.busy ? '正在迁移…' : '确认删除' }}</button>
          </footer>
        </dialog>
      </template>
    </main>
  </div>
</template>

<style scoped>
.address { margin-left:auto; color:#44576b; overflow:hidden; text-overflow:ellipsis; }
nav { padding: 8px 24px 0 0; display:flex; flex-direction:column; gap:4px; }
.account-content { background:white; border-radius:12px 12px 0 0; overflow:auto; padding:24px 30px; }
h1 { font-size:19px; padding-bottom:18px; border-bottom:1px solid var(--line); margin-bottom:22px; }
.account-form { all:unset; display:grid; max-width:720px; gap:18px; justify-items:start; }
.fields { display:grid; gap:16px; width:100%; min-width:0; }
.fields :deep(.editor-field) { gap:7px; color:#3c5066; font-size:14px; }
.fields :deep(input) { padding:9px 10px; }
.fields :deep(textarea) { border-radius:5px; }
.inline { grid-template-columns:minmax(0,360px) auto; align-items:end; gap:12px; }
.inline .button { grid-area:1/2; min-height:39px; }
.failure { color:#b72937; grid-column:1/-1; }
.remove { color:#b72937; }
dialog { width:min(420px,92vw); padding:22px; border:0; border-radius:12px; color:var(--ink); overflow-wrap:anywhere; }
dialog::backdrop { background:#172c4959; }
dialog h2 { font-size:17px; }
dialog p { margin:16px 0; line-height:1.7; }
dialog footer { display:flex; gap:10px; justify-content:end; }
dialog .primary { background:#bd303d; }
table { border-collapse:collapse; margin-top:26px; width:100%; font-variant-numeric:tabular-nums; }
td,th { padding:14px; border-bottom:1px solid var(--line); text-align:right; white-space:nowrap; }
th { font-weight:500; color:#586b80; background:#f4f7fb; }
:is(td,th):first-child { text-align:left; width:60%; overflow-wrap:anywhere; white-space:normal; }
td svg { vertical-align:middle; margin-right:10px; color:#526780; }
.unread { color:var(--accent-strong); font-weight:600; }
@media(max-width:800px) {
  .account-work { grid-template:54px auto minmax(0,1fr) / minmax(0,1fr); padding:0; }
  .wordmark { display:none; }
  .topbar { padding:0 10px; }
  nav { padding:0 8px 8px; flex-direction:row; overflow:auto; }
  nav .folder { width:auto; padding:0 8px; white-space:nowrap; gap:5px; }
  .account-content { padding:18px 14px; }
  td,th { padding:12px 6px; font-size:13px; }
  .account-form { grid-template-columns:minmax(0,1fr); }
  .inline { grid-template-columns:minmax(0,1fr) auto; }
}
</style>
