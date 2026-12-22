<script setup>
import { computed, nextTick, onMounted, onUnmounted, ref } from 'vue'
import MailFlag, { colors, flagName } from './MailFlag.vue'
import Icon from './Icon.vue'

const props = defineProps({ folders: Array, address: String, url: String, colorOnly: Boolean, contextActions: Boolean, targets: Array, x: Number, y: Number })
const emit = defineEmits(['close', 'apply'])
const panel = ref(null)
const main = ref(null)
const child = ref(null)
const submenu = ref(props.colorOnly ? 'color' : '')
const compact = window.innerWidth < 480
const spam = computed(() => props.targets.every(m => m.folder === 'spam'))
let opener
function position(element, x, y) {
  const box = element.getBoundingClientRect()
  element.style.left = Math.max(8, Math.min(x, innerWidth - box.width - 8)) + 'px'
  element.style.top = Math.max(8, Math.min(y, innerHeight - box.height - 8)) + 'px'
}
async function expand(button, focus = true) {
  if (!focus && compact) return
  opener = button
  const rect = button.getBoundingClientRect()
  const root = main.value.getBoundingClientRect()
  submenu.value = button.dataset.sub
  await nextTick()
  if (!child.value) return
  const right = root.right - 3
  const fitsRight = right + child.value.offsetWidth + 8 <= innerWidth
  const x = fitsRight || innerWidth - right > root.left ? right : root.left - child.value.offsetWidth + 3
  position(child.value, compact ? root.left : x, compact ? root.top : rect.top - 7)
  if (focus) (child.value.querySelector('[aria-checked=true]') || child.value.querySelector('button:enabled:not(.back)'))?.focus()
}
function collapse() {
  submenu.value = ''
  nextTick(() => opener?.focus({ preventScroll: true }))
}
function hover(event) {
  if (compact || event.pointerType !== 'mouse') return
  const button = event.target.closest('button')
  if (!button) return
  if (button.dataset.sub === submenu.value) return
  if (button.dataset.sub) expand(button, false)
  else submenu.value = ''
}
const single = computed(() => props.targets.length === 1)
const marked = computed(() => props.targets.some(m => m.starred && m.flagColor))
const unread = computed(() => props.targets.some(m => m.unread))
const trash = computed(() => props.targets.every(m => m.folder === 'trash'))
const current = computed(() => {
  const first = props.targets[0]
  return first.starred && props.targets.every(m => m.starred && m.flagColor === first.flagColor) ? first.flagColor : null
})

function dismiss(event) {
  if (!panel.value?.contains(event.target)) emit('close')
}
function keydown(event) {
  const key = event.key
  const inChild = child.value?.contains(event.target)
  if (key === 'ArrowRight' && submenu.value && !inChild && !event.target.dataset.sub) {
    event.preventDefault()
    expand(opener)
    return
  }
  if (key === 'Escape' || key === 'ArrowLeft' || key === 'Tab') {
    if (key !== 'Tab') event.preventDefault()
    if (!props.colorOnly && submenu.value && key !== 'Tab') collapse()
    else emit('close', true)
    return
  }
  if (key === 'ArrowRight' && event.target.dataset.sub) {
    event.preventDefault()
    expand(event.target)
    return
  }
  const buttons = [...(inChild ? child.value : main.value).querySelectorAll('button:enabled')]
  const index = buttons.indexOf(document.activeElement)
  const step = { ArrowDown: 1, ArrowUp: -1, Home: -index, End: buttons.length - index - 1 }[key]
  if (step === undefined) return
  event.preventDefault()
  if (!inChild) submenu.value = ''
  buttons[(index + step + buttons.length) % buttons.length].focus()
}
function close() { emit('close') }
onMounted(() => {
  const menu = props.colorOnly ? child.value : main.value
  position(menu, props.x, props.y)
  const active = menu.querySelector('[aria-checked=true]') || menu.querySelector('button:enabled')
  active?.focus({ preventScroll: true })
  document.addEventListener('pointerdown', dismiss, true)
  document.addEventListener('scroll', dismiss, true)
  window.addEventListener('resize', close)
  window.addEventListener('blur', close)
})
onUnmounted(() => {
  document.removeEventListener('pointerdown', dismiss, true)
  document.removeEventListener('scroll', dismiss, true)
  window.removeEventListener('resize', close)
  window.removeEventListener('blur', close)
})
</script>

<template>
  <Teleport to="body">
    <div ref="panel" @keydown.stop="keydown" @contextmenu.prevent>
      <div v-if="!colorOnly" ref="main" v-show="!compact || !submenu" class="message-menu" role="menu" aria-label="邮件操作" @pointermove="hover">
        <div v-if="!single" class="count">已选 {{ targets.length }} 封</div>
        <template v-if="single && !trash && targets[0].folder !== 'drafts'">
          <button role="menuitem" @click="emit('apply', 'reply')"><Icon name="reply"/>回复</button>
          <button role="menuitem" @click="emit('apply', 'replyAll')"><Icon name="replyAll"/>回复全部</button>
          <button role="menuitem" @click="emit('apply', 'forward')"><Icon name="forward"/>转发</button>
          <hr>
        </template>
        <button v-if="trash || targets.every(m => m.folder !== 'trash')" role="menuitem" @click="emit('apply', trash ? 'restore' : 'trash')">
          <Icon :name="trash ? 'restore' : 'trash'"/>{{ trash ? '恢复' : '删除' }}
        </button>
        <button v-if="contextActions && targets.every(m => ['trash','spam'].includes(m.folder))" role="menuitem" class="purge" @click="emit('apply','purge')">
          <Icon name="trash"/>彻底删除
        </button>
        <button v-if="folders.length" role="menuitem" @click="emit('apply','archive')"><Icon name="folder"/>归档</button>
        <hr>
        <button role="menuitem" @click="emit('apply', unread ? 'read' : 'unread')">
          <Icon :name="unread ? 'read' : 'mail'"/>{{ unread ? '标为已读' : '标为未读' }}
        </button>
        <button role="menuitem" aria-haspopup="menu" aria-label="标色" data-sub="color" :aria-expanded="submenu === 'color'" @click="expand($event.currentTarget)">
          <MailFlag v-if="current" :color="current"/><Icon v-else name="bookmark"/>标色<Icon class="arrow" name="chevron"/>
        </button>
        <button v-if="folders.length" role="menuitem" data-sub="move" aria-haspopup="menu" :aria-expanded="submenu === 'move'" @click="expand($event.currentTarget)">
          <Icon name="folder"/>移动到<Icon class="arrow" name="chevron"/>
        </button>
        <template v-if="spam || targets.every(m => !['trash','spam'].includes(m.folder))">
          <hr>
          <button role="menuitem" @click="emit('apply', spam ? 'restore' : 'junk')"><Icon :name="spam ? 'restore' : 'warning'"/>{{ spam ? '移出垃圾箱' : '移到垃圾箱' }}</button>
        </template>
        <template v-if="address">
          <hr>
          <button role="menuitem" :title="address" @click="emit('apply','search')"><Icon name="search"/>查看往来邮件<span class="contact">{{ address.split('@')[0] }}</span></button>
        </template>
        <template v-if="url">
          <hr>
          <button role="menuitem" @click="emit('apply','window')"><Icon name="window"/>新窗口打开</button>
          <button role="menuitem" @click="emit('apply','tab')"><Icon name="tab"/>新标签页打开</button>
        </template>
      </div>
      <div v-if="submenu" ref="child" class="message-menu child" role="menu" :aria-label="submenu === 'color' ? '标色' : '移动到'">
        <button v-if="compact && !colorOnly" class="back" role="menuitem" @click="collapse"><Icon name="back"/>返回</button>
        <template v-if="submenu === 'color'">
          <button v-for="([name], color) in colors" :key="color" role="menuitemradio" :aria-label="flagName(color)"
            :aria-checked="current === color" @click="emit('apply', 'color', color)">
            <MailFlag :color="color"/>{{ name }}色<Icon v-if="current === color" class="tick" name="check"/>
          </button>
          <hr>
          <button role="menuitem" :disabled="!marked" @click="emit('apply', 'unstar')"><Icon name="close"/>清除旗标</button>
        </template>
        <template v-else>
          <button v-for="folder in folders" :key="folder.id" role="menuitem" @click="emit('apply','move',folder.id)">
            <Icon name="folder"/><span>{{ folder.name }}</span>
          </button>
        </template>
      </div>
    </div>
  </Teleport>
</template>

<style scoped>
.message-menu {
  position: fixed; z-index: 100; width: min(248px, calc(100vw - 16px)); max-height: calc(100dvh - 16px);
  overflow: auto; padding: 6px; border-radius: 10px; background: white; border: 1px solid #d8e1ec;
  box-shadow: 0 8px 28px #193c6624, 0 2px 6px #193c6612; font-size: 14px; color: #253345;
}
.child { width: 178px; }
.purge { color:#b52d35; }
.count { padding: 6px 10px; color: #55677c; font-size: 12px; }
button { display: flex; align-items: center; border: none; border-radius: 5px; background: none; padding: 8px 10px; width: 100%; gap: 10px; min-height: 36px; }
button:hover:enabled, button[aria-expanded=true], button[aria-checked=true] { background: #edf5ff; }
button:disabled { color: #8994a2; }
button:focus-visible { outline-offset: -2px; }
button > svg { width: 17px; height: 17px; flex: none; }
button span { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.contact { margin-left: auto; font-size: 12px; color: #526781; }
.arrow { margin-left: auto; transform: rotate(-90deg); }
.tick { margin-left: auto; color: #1272df; }
hr { margin: 5px -6px; border: 0; border-top: 1px solid var(--line); }
@media(max-width:479px) { .child { width: min(248px, calc(100vw - 16px)); } button { min-height: 44px; } }
</style>
