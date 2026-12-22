<script setup>
import { computed, h, nextTick, ref } from 'vue'
import Icon from './Icon.vue'
import { cleanFormat } from './rich-text.js'

const props = defineProps({ gateway: Boolean, message: { type: Object, required: true }, files: { type: Array, required: true } })
const emit = defineEmits(['compose', 'send-reply'])
const replyKind = ref('')
const replyBody = ref('')
const replyInput = ref(null)
const sending = ref(false)
const quickReplyButton = ref(null)

function openReply(kind) {
  replyKind.value = kind
  nextTick(() => replyInput.value?.focus())
}

function closeReply() {
  replyKind.value = ''
  replyBody.value = ''
  nextTick(() => quickReplyButton.value?.focus())
}

function sendReply() {
  if (!replyBody.value.trim() || sending.value) return
  sending.value = true
  emit('send-reply', { kind: replyKind.value, body: replyBody.value }, sent => {
    sending.value = false
    if (sent) closeReply()
  })
}

function insertEmoji(emoji, event) {
  const input = replyInput.value
  const start = input.selectionStart
  input.setRangeText(emoji, start, input.selectionEnd, 'end')
  replyBody.value = input.value
  event.currentTarget.closest('details').open = false
  input.focus()
}

const formatted = computed(() => cleanFormat(props.message.bodyFormat))
const RichBody = () => h('div', { class: 'message-text formatted-text' }, formatted.value.map(renderNode))
const GatewayHtmlBody = () => h('webmail-message-body', { key: props.message.id, '.message': props.message })

function renderNode(node) {
  if (node?.tag === 'img') return h('img', { src: node.src, alt: '正文图片' })
  return typeof node === 'string' ? node : h(node.tag, { style: node.style }, node.children.map(renderNode))
}

const samples = {
  'demo-1': { name: '评审议程.pdf', file: 'agenda.pdf', sizeLabel: '27 K' },
  'demo-4': { name: '周会纪要.pdf', file: 'minutes.pdf', sizeLabel: '26 K' },
  'demo-9': { name: '片头试映.mp4', file: 'preview.mp4', sizeLabel: '57 K' },
}
const attachments = computed(() => {
  const sample = !props.gateway && samples[props.message.id]
  return props.files.map(file => sample?.name === file.name ? {
    ...file, sizeLabel: sample.sizeLabel, url: '/demo-attachments/' + sample.file,
    previewUrl: '/demo-attachments/' + sample.file + '?preview=1',
  } : file)
})
</script>

<template>
  <GatewayHtmlBody v-if="gateway && message.htmlDocument" />
  <RichBody v-else-if="formatted.length" />
  <div v-else class="message-text">{{ message.body }}</div>
  <section v-if="attachments.length" id="reader-attachments" tabindex="-1" class="reader-files" aria-label="附件">
    <div class="files-title"><Icon name="clip" /> {{ attachments.length }} 个附件</div>
    <div v-for="(file, index) in attachments" :key="file.id ?? index" class="file-line">
      <span class="file-type" :class="{ video: file.name.endsWith('.mp4') }" aria-hidden="true">{{ file.name.endsWith('.mp4') ? '▶' : '▤' }}</span>
      <span class="file-name">{{ file.name }}<small v-if="file.sizeLabel" class="file-size">（{{ file.sizeLabel }}）</small></span>
      <a v-if="file.previewUrl" :href="file.previewUrl" target="_blank" rel="noopener noreferrer" :aria-label="'预览 ' + file.name">预览</a>
      <a v-if="file.url" :href="file.url" :download="file.name" :aria-label="'下载 ' + file.name">下载</a>
    </div>
  </section>
  <form v-if="replyKind" class="inline-reply" aria-label="快捷回复" @submit.prevent="sendReply">
    <header>
      <Icon name="reply" />
      <select v-model="replyKind" aria-label="回复方式">
        <option value="reply">回复</option>
        <option value="replyAll">回复全部</option>
      </select>
      <span>{{ message.folder === 'sent' ? message.to : message.sender }}</span>
      <button class="button" type="button" @click="emit('compose', { kind: replyKind, body: replyBody })"><Icon name="copy" />切换完整写信</button>
    </header>
    <textarea ref="replyInput" v-model="replyBody" aria-label="回复正文" placeholder="输入正文" rows="3" />
    <footer>
      <button class="button primary" type="submit" :disabled="sending || !replyBody.trim()">发送</button>
      <button class="button subtle" type="button" :disabled="sending" @click="closeReply">取消</button>
      <details class="menu-anchor">
        <summary>☺ 表情</summary>
        <div class="popup-menu">
          <button v-for="emoji in ['🙂', '👍', '✨', '🎉']" :key="emoji" type="button" @click="insertEmoji(emoji, $event)">{{ emoji }}</button>
        </div>
      </details>
    </footer>
  </form>
  <div v-else-if="message.folder !== 'trash'" class="quick-actions">
    <button ref="quickReplyButton" type="button" @click="openReply('reply')"><Icon name="reply" /> 快捷回复给 {{ message.sender }}</button>
    <button type="button" @click="openReply('replyAll')"><Icon name="reply" /> 回复全部</button>
    <button type="button" @click="emit('compose', { kind: 'forward' })"><Icon name="forward" /> 转发</button>
  </div>
</template>

<style scoped>
.message-text { white-space: pre-wrap; overflow-wrap: anywhere; min-height: 140px; padding-block: 20px; line-height: 1.65; font-size: 14px; color: #222; }
.formatted-text :deep(p) { margin-block: .6em; }
.reader-files { padding: 12px; border: 1px solid #e3e7eb; border-radius: 6px; scroll-margin: 16px; }
.files-title, .file-line, .quick-actions, .quick-actions button { display: flex; align-items: center; gap: 6px; }
.files-title { height: 26px; margin-bottom: 8px; color: #606870; }
.file-line { min-height: 44px; padding: 6px; background: #f7f8fa; border-radius: 5px; }
.file-name { min-width: 0; overflow-wrap: anywhere; }
.file-size { color: #687584; white-space: nowrap; }
.file-type { flex: none; display: grid; place-items: center; width: 32px; height: 32px; border-radius: 4px; background: #cf5353; color: white; }
.file-type.video { background: #6b3abb; }
.file-line a { flex: none; padding: 6px; color: #516378; text-decoration: none; }
.file-line a:first-of-type { margin-left: auto; }
.file-line a:hover { color: #0f7af5; text-decoration: underline; }
.quick-actions { flex-wrap: wrap; gap: 8px; margin-top: 20px; }
.quick-actions button { min-height: 40px; padding: 6px 14px; border: 1px solid #e6e9ec; border-radius: 6px; background: #f3f4f6; }
.quick-actions button:first-child { flex: 1 1 145px; color: #637185; text-align: left; overflow-wrap: anywhere; }
.quick-actions button:hover:enabled { background-color: #eaf2fc; }
@media(max-width: 500px) { .quick-actions button { padding-inline: 8px; } }
.inline-reply { margin-top: 20px; border: 1px solid #a9b9cc; border-radius: 8px; background: #fff; }
.inline-reply:focus-within { border-color: var(--accent); }
.inline-reply header, .inline-reply footer { display: flex; align-items: center; gap: 8px; padding: 7px 10px; }
.inline-reply header { flex-wrap: wrap; }
.inline-reply header > span { overflow-wrap: anywhere; }
.inline-reply header select { font: inherit; color: inherit; background: transparent; border: 0; }
.inline-reply header button { margin-left: auto; }
.inline-reply textarea { display: block; width: 100%; min-height: 65px; padding: 8px 12px; resize: vertical; border: 0; outline: 0; font: inherit; }
.inline-reply footer { border-top: 1px solid var(--line); }
.inline-reply summary { cursor: pointer; padding: 6px; }
.inline-reply .popup-menu { top: auto; bottom: calc(100% + 4px); display: flex; }
@media print { .quick-actions, .inline-reply { display: none; } }
</style>
