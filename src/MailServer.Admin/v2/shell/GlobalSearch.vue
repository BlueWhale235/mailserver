<script setup lang="ts">
import { computed, nextTick, onMounted, onUnmounted, ref, watch } from 'vue'
import { useRouter } from 'vue-router'
import { api } from '../../src/lib/api'
import { useAuthStore } from '../../src/stores/auth'
import { linksFor, searchDestinations, type Destination } from '../lib/navigation'
import { useInspector } from '../lib/inspector'
import { waitForPageExits } from '../lib/pageMotion'
import UtilityPage from '../components/UtilityPage.vue'
import { useResource } from '../lib/useResource'

const props = defineProps<{ items: Destination[] }>()
const auth = useAuthStore()
const inspector = useInspector()
const router = useRouter()
const open = ref(false)
const input = ref<globalThis.HTMLInputElement>()
const query = ref('')
const active = ref(0)
const canFindDomains = computed(() => auth.canAnyDomain('domain.read'))
const placeholder = computed(() => ['搜索功能', canFindDomains.value ? '域名' : '', inspector.available ? '邮件 ID' : ''].filter(Boolean).join('、'))
const phrase = computed(() => query.value.trim())
const trace = computed(() => inspector.available && /^[1-9]\d{0,18}$/.test(phrase.value) ? phrase.value : '')
const pages = computed(() => {
  if (phrase.value) return searchDestinations(props.items, phrase.value).slice(0, 8)
  const frequent = linksFor(props.items, ['domains', 'account-domains', 'delivery', 'quarantine', 'system-settings', 'system-audit'])
  return frequent.length ? frequent : props.items.slice(0, 6)
})
type DomainResult = { id: string; name: string; mailHostName?: string }
const { data, busy, error, load, reset } = useResource(async () => {
  const params = new URLSearchParams({ search: phrase.value, page: '1', pageSize: '5' })
  return (await api<{ items: DomainResult[] }>('/domains/search?' + params)).items
})
const domains = computed(() => (data.value ?? []).filter(row => auth.can('domain.read', row.id)).map(row => ({
  title: row.name, path: '/domains/' + encodeURIComponent(row.id), icon: 'mdi-earth', description: row.mailHostName,
})))
const results = computed(() => [
  ...(trace.value ? [{ title: '追踪邮件 ' + trace.value, icon: 'mdi-email-search-outline', path: '#trace', description: '查看收件人和投递尝试' }] : []),
  ...pages.value, ...domains.value,
])

watch([phrase, open], ([term, visible], _, cleanup) => {
  reset()
  active.value = 0
  if (!term || !visible || !canFindDomains.value || trace.value || term.includes('@')) return
  const timer = globalThis.setTimeout(load, 260)
  cleanup(() => globalThis.clearTimeout(timer))
})

watch(open, visible => { if (!visible) query.value = '' })
watch(input, field => field?.focus({ preventScroll: true }), { flush: 'post' })
function show() {
  open.value = true
  void nextTick(() => input.value?.focus())
}
async function go(index: number) {
  const result = results.value[index]
  if (!result) return
  const id = trace.value
  open.value = false
  if (result.path === '#trace') {
    await waitForPageExits()
    inspector.open(id)
  } else void router.push(result.path)
}
function move(delta: number) {
  if (!results.value.length) return
  active.value = (active.value + delta + results.value.length) % results.value.length
  document.getElementById('result-' + active.value)?.scrollIntoView({ block: 'nearest' })
}
function shortcut(event: globalThis.KeyboardEvent) {
  if (event.key.toLowerCase() !== 'k' || !(event.metaKey || event.ctrlKey)) return
  event.preventDefault()
  if (!open.value && document.querySelector('.v-dialog.v-overlay--active')) return
  show()
}
onMounted(() => window.addEventListener('keydown', shortcut))
onUnmounted(() => window.removeEventListener('keydown', shortcut))
</script>

<template>
  <button class="search-trigger" :aria-label="placeholder" aria-haspopup="dialog" :aria-expanded="open" @click="show">
    <v-icon size="19">mdi-magnify</v-icon><span>{{ placeholder }}</span><kbd>Ctrl K</kbd>
  </button>
  <UtilityPage v-model="open" title="全局搜索" scene="operations" :width="506">
    <template #tools>
      <div class="search-input">
        <v-icon size="21">mdi-magnify</v-icon>
        <input ref="input" v-model="query" role="combobox" autocomplete="off" aria-controls="search-results"
          :aria-expanded="open" :aria-label="placeholder" :placeholder="placeholder" aria-autocomplete="list"
          :aria-activedescendant="open && results[active] ? 'result-' + active : undefined"
          @keydown.down.prevent="move(1)" @keydown.up.prevent="move(-1)" @keydown.enter.prevent="!$event.isComposing && go(active)" />
        <button v-if="query" class="icon-btn" aria-label="清空搜索" @click="query = ''; show()"><v-icon size="20">mdi-close</v-icon></button>
      </div>
    </template>
    <div class="result-label">{{ phrase ? '搜索结果' : '常用功能' }}</div>
    <section id="search-results" role="listbox" :aria-label="placeholder">
      <div v-for="(result, index) in results" :id="'result-' + index" :key="result.path" role="option"
        :aria-selected="index === active" @mouseover="active = index" @mousedown.prevent @click="go(index)">
        <v-icon size="21">{{ result.icon }}</v-icon>
        <span>{{ result.title }}<small v-if="result.description">{{ result.description }}</small></span>
        <v-icon v-if="active === index" size="18">mdi-keyboard-return</v-icon>
      </div>
      <p v-if="error" role="alert">未能查询邮件域。{{ error }}</p>
      <p v-else-if="busy" role="status">正在搜索邮件域…</p>
      <p v-else-if="!results.length">没有匹配的结果</p>
    </section>
    <template #actions>
      <div class="search-tips"><span><kbd>↑</kbd> <kbd>↓</kbd> 选择</span><span><kbd>Enter</kbd> 打开</span><span><kbd>Esc</kbd> 关闭</span></div>
    </template>
  </UtilityPage>
</template>

<style scoped>
.search-trigger, .search-input { display: flex; align-items: center; gap: 8px; border-radius: 6px; color: #667389; border: 1px solid var(--border-strong); }
.search-trigger { width: clamp(254px, 19vw, 335px); height: 34px; padding-inline: 10px 7px; font-size: 13px; }
.search-trigger:hover { border-color: #8aa8d3; color: var(--color-primary); }
.search-trigger kbd { margin-left: auto; }
.search-input { margin: 16px var(--page-pad) 0; padding: 0 6px 0 11px; height: 42px; flex-shrink: 0; }
.search-input:focus-within { color: var(--color-primary); border-color: var(--color-primary); box-shadow: 0 0 0 2px #e6efff; }
input { border: 0; background: transparent; outline: none; flex: 1; min-width: 0; height: 100%; font: inherit; font-size: 14px; color: var(--text); }
input::placeholder { color: #6e7989; opacity: 1; }
kbd { font: 11px var(--font-family); background: #eff2f7; color: #55657b; border-radius: 4px; padding: 2px 5px; }
.result-label { color: var(--text-muted); font-size: 12px; margin-bottom: 6px; }
[role=option] { padding: 11px 12px; display: flex; align-items: center; gap: 13px; cursor: pointer; border-radius: 7px; }
[role=option][aria-selected=true] { background: #eaf2ff; color: var(--color-primary-strong); }
[role=option] span { flex: 1; overflow-wrap: anywhere; font-weight: 550; }
[role=option] small { display: block; margin-top: 2px; color: var(--text-secondary); font-weight: 400; }
p { padding: 14px 0; color: var(--text-secondary); }
.search-tips { display: flex; gap: 15px; color: var(--text-secondary); font-size: 12px; margin-right: auto; }
@media (max-width: 760px) {
  .search-trigger { margin-left: auto; width: 32px; border: none; padding: 0; justify-content: center; }
  .search-trigger kbd, .search-trigger span { display: none; }
}
</style>
