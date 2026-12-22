<script setup>
import { ref, onBeforeUnmount, onMounted } from 'vue'
import Icon from './Icon.vue'

const emit = defineEmits(['insert', 'image', 'toggle-format'])
const emojiMenu = ref(null)
const menu = ref(null)
const moreMenu = ref(null)
const fileInput = ref(null)
const imageInput = ref(null)
const error = ref('')

function closeMenus() {
  for (const item of [menu.value, moreMenu.value, emojiMenu.value]) if (item) item.open = false
}

function insert(text) {
  closeMenus()
  emit('insert', text)
}

async function importImage(event) {
  const file = event.target.files[0]
  event.target.value = ''
  if (!file) return
  error.value = ''
  let bitmap
  try {
    bitmap = await createImageBitmap(file)
    const scale = Math.min(1, 960 / Math.max(bitmap.width, bitmap.height))
    const canvas = document.createElement('canvas')
    canvas.width = Math.max(1, Math.round(bitmap.width * scale))
    canvas.height = Math.max(1, Math.round(bitmap.height * scale))
    canvas.getContext('2d').drawImage(bitmap, 0, 0, canvas.width, canvas.height)
    emit('image', canvas.toDataURL('image/webp', 0.75))
  } catch {
    error.value = '图片读取失败，请选择 PNG、JPEG 或 WebP 图片。'
  } finally {
    bitmap?.close()
  }
}

async function importText(event) {
  const file = event.target.files[0]
  event.target.value = ''
  if (!file) return
  error.value = ''
  if (file.size > 512 * 1024) {
    error.value = '请选择 512 KB 以内的文本文件。'
    return
  }
  try {
    insert(await file.text())
  } catch {
    error.value = '未能读取文件，请重新选择。'
  }
}

const now = (kind) => kind === 'date'
  ? new Date().toLocaleDateString('zh-CN', { dateStyle: 'long' })
  : new Date().toLocaleTimeString('zh-CN', { timeStyle: 'short' })

function chooseDocument() {
  closeMenus()
  fileInput.value?.click()
}

function closeMenu(event) {
  for (const item of [menu.value, moreMenu.value, emojiMenu.value]) {
    if (item?.open && !item.contains(event.target)) item.open = false
  }
}
onMounted(() => document.addEventListener('pointerdown', closeMenu))
onBeforeUnmount(() => document.removeEventListener('pointerdown', closeMenu))
</script>

<template>
  <button class="rich-tool" type="button" @mousedown.prevent @click="imageInput.click()"><svg class="editor-icon" viewBox="0 0 24 24" aria-hidden="true"><use href="#editor-image" /></svg> 图片</button>
  <input ref="imageInput" type="file" accept="image/png,image/jpeg,image/webp" hidden @change="importImage" />
  <details ref="menu" class="tool-menu wide-insert" @keydown.esc="menu.open = false; menu.querySelector('summary').focus()">
    <summary class="rich-tool" @mousedown.prevent><Icon name="plus" /> 插入 <svg class="editor-icon caret" viewBox="0 0 24 24" aria-hidden="true"><use href="#editor-caret" /></svg></summary>
    <div class="toolbar-menu-panel">
      <button class="rich-tool" type="button" @mousedown.prevent @click="insert(now('date'))">当前日期</button>
      <button class="rich-tool" type="button" @mousedown.prevent @click="insert(now('time'))">当前时间</button>
    </div>
  </details>
  <button class="rich-tool wide-insert" type="button" title="导入纯文本文件 (.txt)" @mousedown.prevent @click="chooseDocument"><Icon name="file" /> 导入文档</button>
  <input ref="fileInput" type="file" accept=".txt,text/plain" hidden @change="importText" />
  <details ref="emojiMenu" class="tool-menu full-insert"><summary class="rich-tool" @mousedown.prevent>☻ 表情</summary>
    <div class="toolbar-menu-panel"><button v-for="emoji in ['🙂','👍','✨','🎉']" :key="emoji" class="rich-tool" type="button" @mousedown.prevent @click="insert(emoji)">{{ emoji }}</button></div>
  </details>
  <button type="button" class="rich-tool full-insert" @mousedown.prevent @click="emit('toggle-format')">格式 ▾</button>
  <details ref="moreMenu" class="tool-menu insert-overflow" @keydown.esc="moreMenu.open = false; moreMenu.querySelector('summary').focus()">
    <summary class="rich-tool" aria-label="更多插入工具" @mousedown.prevent><svg class="editor-icon" viewBox="0 0 24 24" aria-hidden="true"><use href="#editor-more" /></svg> 更多</summary>
    <div class="toolbar-menu-panel">
      <button class="rich-tool" type="button" @mousedown.prevent @click="closeMenus(); emit('toggle-format')">显示或隐藏格式栏</button>
      <button class="rich-tool compact-insert" type="button" @mousedown.prevent @click="chooseDocument">导入文档</button>
      <button class="rich-tool" type="button" @mousedown.prevent @click="insert(now('date'))">当前日期</button>
      <button class="rich-tool" type="button" @mousedown.prevent @click="insert(now('time'))">当前时间</button>
    </div>
  </details>
  <span v-if="error" role="alert" class="insert-notice">{{ error }}</span>
</template>

<style scoped>
.rich-tool > :deep(svg) { width: 16px; height: 16px; }
.rich-tool > :deep(.caret) { width: 10px; height: 10px; }
.insert-notice { position: absolute; z-index: 5; left: 6px; top: calc(100% + 3px); max-width: calc(100% - 12px); padding: 6px 9px; color: #415168; background: #fff; border: 1px solid #e1e5ea; border-radius: 5px; box-shadow: 0 2px 9px #26384a22; }
.insert-notice[role='alert'] { color: #a33424; }
</style>
