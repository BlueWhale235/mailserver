<script setup>
import { onMounted, onUnmounted, ref, watch } from 'vue'
import ComposeInsertTools from './ComposeInsertTools.vue'
import { captureFormat, cleanFormat, fonts, formatToDom } from './rich-text.js'

const props = defineProps({ body: { type: String, default: '' }, format: { type: Array, default: null }, preview: Boolean })
const emit = defineEmits(['update'])
const editable = ref(null)
const showFormat = ref(true)
const states = ref({})
const formatMenu = ref(null)
const painter = ref(null)
const notice = ref('')
let savedRange
let lastPublished

const formats = [
  { name: '加粗', command: 'bold', label: 'B', style: 'bold-icon' },
  { name: '斜体', command: 'italic', label: 'I', style: 'italic-icon' },
  { name: '下划线', command: 'underline', label: 'U', style: 'underline-icon' },
  { name: '删除线', command: 'strikeThrough', label: 'S', style: 'strike-icon' },
]
const extended = [
  { name: '有序列表', command: 'insertOrderedList', icon: 'numbered' },
  { name: '无序列表', command: 'insertUnorderedList', icon: 'bullets' },
  { name: '减少缩进', command: 'outdent', icon: 'outdent' },
  { name: '增加缩进', command: 'indent', icon: 'indent' },
]
const emphasis = ['bold', 'italic', 'underline', 'strikeThrough']
const colors = [['默认黑', '#222222'], ['红色', '#b82121'], ['橙色', '#a24b08'], ['绿色', '#187745'], ['蓝色', '#0964cd'], ['紫色', '#6c49a8']]

const highlights = [['浅黄', '#fff0a3'], ['浅绿', '#d9f0e1'], ['浅蓝', '#d8e9fd'], ['移除高亮', '#ffffff']]
const alignments = [['左对齐', 'justifyLeft'], ['居中', 'justifyCenter'], ['右对齐', 'justifyRight'], ['两端对齐', 'justifyFull']]

function loadBody() {
  const encoded = JSON.stringify([props.body, props.format])
  if (!editable.value || encoded === lastPublished) return
  lastPublished = encoded
  savedRange = undefined
  painter.value = null
  notice.value = ''
  if (Array.isArray(props.format)) editable.value.replaceChildren(...formatToDom(cleanFormat(props.format)))
  else editable.value.textContent = props.body
}

function publish() {
  const body = editable.value.innerText.replace(/\u00a0/g, ' ')
  const bodyFormat = captureFormat(editable.value)
  lastPublished = JSON.stringify([body, bodyFormat])
  emit('update', { body, bodyFormat })
  rememberSelection()
}

function rememberSelection() {
  const selection = window.getSelection()
  if (!selection?.rangeCount || !editable.value?.contains(selection.anchorNode) || !editable.value.contains(selection.focusNode)) return
  savedRange = selection.getRangeAt(0).cloneRange()
  states.value = Object.fromEntries([...formats, ...extended].map(format => [format.command, document.queryCommandState(format.command)]))
}

function focus() {
  const selection = window.getSelection()
  const currentRange = selection?.rangeCount && editable.value.contains(selection.anchorNode) && editable.value.contains(selection.focusNode)
    ? selection.getRangeAt(0).cloneRange()
    : null
  editable.value.focus()
  const range = currentRange || savedRange
  if (range && editable.value.contains(range.startContainer) && editable.value.contains(range.endContainer)) {
    selection.removeAllRanges()
    selection.addRange(range)
    return
  }
  setSelectionRange()
}

function setSelectionRange() {
  const range = document.createRange()
  range.selectNodeContents(editable.value)
  range.collapse(true)
  const selection = window.getSelection()
  selection.removeAllRanges()
  selection.addRange(range)
  rememberSelection()
}

function apply(command, value) {
  if (formatMenu.value?.open) formatMenu.value.open = false
  focus()
  document.execCommand(command, false, value)
  publish()
}

function applyPainter() {
  const selection = window.getSelection()
  if (!painter.value || !selection?.rangeCount || selection.isCollapsed || !editable.value.contains(selection.anchorNode) || !editable.value.contains(selection.focusNode)) return false
  for (const command of emphasis) {
    if (painter.value[command] !== document.queryCommandState(command)) document.execCommand(command)
  }
  painter.value = null
  notice.value = '已应用选中文字样式。'
  publish()
  return true
}

function togglePainter() {
  if (painter.value) {
    if (applyPainter()) return
    painter.value = null
    notice.value = ''
    return
  }
  focus()
  painter.value = Object.fromEntries(emphasis.map(command => [command, document.queryCommandState(command)]))
  notice.value = '选取要应用样式的文字。'
  window.getSelection()?.collapseToEnd()
}

function dismissFormat(event) {
  if (!painter.value) notice.value = ''
  if (formatMenu.value?.open && !formatMenu.value.contains(event.target)) formatMenu.value.open = false
}

function selectFormat(event, command) {
  if (event.target.value) apply(command, event.target.value)
  event.target.value = ''
}

function pasteText(event) {
  event.preventDefault()
  document.execCommand('insertText', false, event.clipboardData.getData('text/plain'))
}

function insertText(text) {
  apply('insertText', text)
}

watch(() => [props.body, props.format], loadBody)
onMounted(() => {
  loadBody()
  document.addEventListener('selectionchange', rememberSelection)
  document.addEventListener('pointerdown', dismissFormat)
})
onUnmounted(() => {
  document.removeEventListener('selectionchange', rememberSelection)
  document.removeEventListener('pointerdown', dismissFormat)
})
defineExpose({ focus, setSelectionRange })
</script>

<template>
  <div class="rich-editor" :class="{ 'preview-mode': preview }">
    <svg class="editor-symbols" aria-hidden="true">
      <symbol id="editor-undo" viewBox="0 0 24 24"><path d="M8 7 3 12l5 5M3 12h11a5 5 0 0 1 5 5" /></symbol>
      <symbol id="editor-redo" viewBox="0 0 24 24"><path d="m16 7 5 5-5 5m5-5H10a5 5 0 0 0-5 5" /></symbol>
      <symbol id="editor-brush" viewBox="0 0 24 24"><path d="M4.5 4h12a1.5 1.5 0 0 1 1.5 1.5v3A1.5 1.5 0 0 1 16.5 10h-12A1.5 1.5 0 0 1 3 8.5v-3A1.5 1.5 0 0 1 4.5 4ZM18 7h3v6H11v3m-1 0h3v5h-3z" /></symbol>
      <symbol id="editor-erase" viewBox="0 0 24 24"><path d="m9 20-5-5a1.7 1.7 0 0 1 0-2.4L13 4a1.7 1.7 0 0 1 2.4 0L20 8.6a1.7 1.7 0 0 1 0 2.4l-9 9H9Zm-2-10 7 7m-3 3h10" /></symbol>
      <symbol id="editor-caret" viewBox="0 0 24 24"><path d="m6 9 6 6 6-6" /></symbol>
      <symbol id="editor-color" viewBox="0 0 24 24"><path d="m5 16 6-12 6 12m-9-5h6m-9 9h13" /></symbol>
      <symbol id="editor-highlight" viewBox="0 0 24 24"><path d="m4 15 6 5 3-3m-9-2L15 4l5 5-7 8m-6-5 6 5M3 21h5" /></symbol>
      <symbol id="editor-align" viewBox="0 0 24 24"><path d="M4 5h16M4 10h12M4 15h16M4 20h12" /></symbol>
      <symbol id="editor-numbered" viewBox="0 0 24 24"><path d="M10 6h10M10 12h10M10 18h10M5 4v4m-1 0h2m-2 3h2v1l-2 2h2m-2 2h2v4H4m0-2h2" /></symbol>
      <symbol id="editor-bullets" viewBox="0 0 24 24"><path d="M10 6h10M10 12h10M10 18h10M5 6h.1M5 12h.1M5 18h.1" /></symbol>
      <symbol id="editor-indent" viewBox="0 0 24 24"><path d="M4 5h16m-9 5h9m-9 5h9M4 20h16M4 10l3 2.5-3 2.5" /></symbol>
      <symbol id="editor-outdent" viewBox="0 0 24 24"><path d="M4 5h16m-9 5h9m-9 5h9M4 20h16m3-10-3 2.5 3 2.5" /></symbol>
      <symbol id="editor-more" viewBox="0 0 24 24"><path d="M5 12h.1m6.9 0h.1m6.9 0h.1" /></symbol>
      <symbol id="editor-image" viewBox="0 0 24 24"><path d="M4 5h16v14H4z M4 16l5-5 5 5 2-2 4 4m-5-9h.1" /></symbol>
    </svg>
    <div v-if="!preview" class="insert-toolbar" role="group" aria-label="插入和编辑">
      <button class="rich-tool" type="button" aria-label="撤销" title="撤销" @mousedown.prevent @click="apply('undo')"><svg class="editor-icon" viewBox="0 0 24 24" aria-hidden="true"><use href="#editor-undo" /></svg></button>
      <button class="rich-tool" type="button" aria-label="重做" title="重做" @mousedown.prevent @click="apply('redo')"><svg class="editor-icon" viewBox="0 0 24 24" aria-hidden="true"><use href="#editor-redo" /></svg></button>
      <span class="toolbar-divider" aria-hidden="true"></span>
      <ComposeInsertTools @insert="insertText" @image="src => apply('insertImage', src)" @toggle-format="showFormat = !showFormat" />
    </div>
    <div v-if="!preview && showFormat" class="rich-toolbar" role="group" aria-label="正文格式">
      <button class="rich-tool" type="button" aria-label="格式刷" title="格式刷" :aria-pressed="!!painter" @mousedown.prevent @click="togglePainter"><svg class="editor-icon" viewBox="0 0 24 24" aria-hidden="true"><use href="#editor-brush" /></svg></button>
      <button class="rich-tool" type="button" aria-label="清除格式" title="清除格式" @mousedown.prevent @click="apply('removeFormat')"><svg class="editor-icon" viewBox="0 0 24 24" aria-hidden="true"><use href="#editor-erase" /></svg></button>
      <span class="toolbar-divider" aria-hidden="true"></span>
      <label class="toolbar-select font-picker">
        <span aria-hidden="true">默认字体</span><svg class="editor-icon caret" viewBox="0 0 24 24" aria-hidden="true"><use href="#editor-caret" /></svg>
        <select aria-label="字体" @focus="rememberSelection" @change="selectFormat($event, 'fontName')">
          <option value="">默认字体</option>
          <option v-for="font in fonts" :key="font" :value="font">{{ font === 'Microsoft YaHei' ? '微软雅黑' : font === 'monospace' ? '等宽字体' : font }}</option>
        </select>
      </label>
      <label class="toolbar-select size-picker">
        <span aria-hidden="true">字号</span><svg class="editor-icon caret" viewBox="0 0 24 24" aria-hidden="true"><use href="#editor-caret" /></svg>
        <select aria-label="字号" @focus="rememberSelection" @change="selectFormat($event, 'fontSize')">
          <option value="">字号</option>
          <option v-for="(size, index) in [10, 12, 14, 16, 18, 24, 32]" :key="size" :value="index + 1">{{ size }} px</option>
        </select>
      </label>
      <span class="toolbar-divider" aria-hidden="true"></span>
      <button v-for="format in formats" :key="format.command" class="rich-tool" :class="format.style" :aria-pressed="!!states[format.command]" :aria-label="format.name" :title="format.name" type="button" @mousedown.prevent @click="apply(format.command)">{{ format.label }}</button>
      <label class="toolbar-select rgb-icon" title="文字颜色">
        <svg class="editor-icon" viewBox="0 0 24 24" aria-hidden="true"><use href="#editor-color" /></svg><svg class="editor-icon caret" viewBox="0 0 24 24" aria-hidden="true"><use href="#editor-caret" /></svg>
        <select aria-label="文字颜色" @focus="rememberSelection" @change="selectFormat($event, 'foreColor')">
          <option value="">颜色</option>
          <option v-for="[label, color] in colors" :key="color" :value="color">{{ label }}</option>
        </select>
      </label>
      <label class="toolbar-select marker-icon narrow-highlight" title="突出显示">
        <svg class="editor-icon" viewBox="0 0 24 24" aria-hidden="true"><use href="#editor-highlight" /></svg><svg class="editor-icon caret" viewBox="0 0 24 24" aria-hidden="true"><use href="#editor-caret" /></svg>
        <select aria-label="突出显示" @focus="rememberSelection" @change="selectFormat($event, 'hiliteColor')">
          <option value="">高亮</option>
          <option v-for="[label, color] in highlights" :key="color" :value="color">{{ label }}</option>
        </select>
      </label>
      <label class="toolbar-select narrow-alignment" title="对齐方式">
        <svg class="editor-icon" viewBox="0 0 24 24" aria-hidden="true"><use href="#editor-align" /></svg><svg class="editor-icon caret" viewBox="0 0 24 24" aria-hidden="true"><use href="#editor-caret" /></svg>
        <select aria-label="对齐方式" @focus="rememberSelection" @change="selectFormat($event, $event.target.value)">
          <option value="">对齐</option>
          <option v-for="[label, alignment] in alignments" :key="alignment" :value="alignment">{{ label }}</option>
        </select>
      </label>
      <span class="format-extended">
        <span class="toolbar-divider" aria-hidden="true"></span>
        <button v-for="format in extended" :key="format.command" class="rich-tool" :aria-label="format.name" :title="format.name" type="button" @mousedown.prevent @click="apply(format.command)"><svg class="editor-icon" viewBox="0 0 24 24" aria-hidden="true"><use :href="'#editor-' + format.icon" /></svg></button>
      </span>
      <details ref="formatMenu" class="tool-menu format-overflow" @keydown.esc="formatMenu.open = false; formatMenu.querySelector('summary').focus()">
        <summary class="rich-tool" aria-label="更多正文格式" title="更多正文格式" @mousedown.prevent><svg class="editor-icon" viewBox="0 0 24 24" aria-hidden="true"><use href="#editor-more" /></svg></summary>
        <div class="toolbar-menu-panel">
          <select class="overflow-alignment" aria-label="对齐方式" @change="selectFormat($event, $event.target.value)">
            <option value="">对齐方式</option>
            <option v-for="[label, alignment] in alignments" :key="alignment" :value="alignment">{{ label }}</option>
          </select>
          <select class="overflow-highlight" aria-label="突出显示" @change="selectFormat($event, 'hiliteColor')">
            <option value="">突出显示</option>
            <option v-for="[label, color] in highlights" :key="color" :value="color">{{ label }}</option>
          </select>
          <button v-for="format in extended" :key="format.command" class="rich-tool" type="button" @mousedown.prevent @click="apply(format.command)"><svg class="editor-icon" viewBox="0 0 24 24" aria-hidden="true"><use :href="'#editor-' + format.icon" /></svg>{{ format.name }}</button>
        </div>
      </details>
    </div>
    <p v-if="!preview && notice" class="toolbar-status" role="status">{{ notice }}</p>
    <div ref="editable" class="rich-canvas" :contenteditable="!preview" :role="preview ? 'region' : 'textbox'" :aria-label="preview ? '正文预览' : '正文'" :aria-multiline="preview ? undefined : 'true'" :aria-placeholder="preview ? undefined : '输入正文'" data-placeholder="输入正文" @input="publish" @paste="pasteText" @drop.prevent @pointerup="applyPainter"></div>
  </div>
</template>

<style src="./editor-toolbar.css"></style>
