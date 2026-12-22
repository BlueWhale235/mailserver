<script setup>
import ComposeRecipients from './ComposeRecipients.vue'
import Icon from './Icon.vue'
import { useActions } from '../../wwwroot/actions.js'

const props = defineProps({ mailbox: Object })
const emit = defineEmits(['back'])
const actions = useActions({
  ComposeRecipients,
  get mailbox() { return { csrfToken: props.mailbox.csrfToken } },
  onSaved: message => emit('back', message),
})
const { state, fields: Fields } = actions
actions.meeting()
</script>

<template>
  <main class="main meeting-page">
    <div class="meeting-content">
      <h1><Icon name="calendar"/>新建会议</h1>
      <form class="editor meeting-form" @submit.prevent="actions.save">
        <div class="fields" :inert="state.busy"><Fields /></div>
        <p v-if="state.error" role="alert">{{ state.error }}</p>
        <div class="meeting-actions">
          <button type="button" class="button subtle" :disabled="state.busy" @click="emit('back')">取消</button>
          <button class="button primary" :disabled="state.busy"><Icon name="send"/>{{ state.busy ? '发送中…' : '发送邀请' }}</button>
        </div>
      </form>
    </div>
  </main>
</template>

<style scoped>
.main.meeting-page { display:block; overflow:auto; padding:22px 30px; }
.meeting-content { max-width:840px; margin:0 auto; }
h1, .meeting-actions { display:flex; align-items:center; gap:12px; }
h1 { font-size:19px; padding-bottom:16px; border-bottom:1px solid var(--line); }
h1 svg { color:var(--accent); width:22px; height:22px; }
.meeting-form { display:block; border:0; width:auto; max-height:none; box-shadow:none; }
.fields { display:grid; gap:14px; grid-template-columns:minmax(0,1fr); margin:18px 0; }
.fields :deep(.editor-field) { gap:6px; font-size:14px; color:#3c5066; }
.fields :deep(input) { padding:9px 10px; width:100%; }
.meeting-actions { justify-content:flex-end; border-top:1px solid var(--line); padding-top:16px; }
[role=alert] { margin-bottom:12px; color:#b72937; }
@media(max-width:540px) {
  .main.meeting-page { padding:16px; }
}
</style>
