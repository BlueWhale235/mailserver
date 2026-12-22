<script setup lang="ts">
import { computed, provide, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import AccountDirectoryView from '../../src/views/AccountDirectoryView.vue'
import { useAuthStore } from '../../src/stores/auth'
import ModuleHeader from '../components/ModuleHeader.vue'
import LoadError from '../components/LoadError.vue'
import { readDirectories } from '../lib/domains'
import { useResource } from '../lib/useResource'

const route = useRoute()
const router = useRouter()
const auth = useAuthStore()
provide('admin.pageHeader', null)
const filter = ref('')
const page = ref(1)
const initialDomain = ref('')
const { data, error, busy, load } = useResource(() => readDirectories(filter.value, page.value))
// Searching the left column should not silently discard an open alias editor.
watch(data, result => { if (!initialDomain.value && result?.items.length) initialDomain.value = result.items[0].id })
const selected = computed(() => {
  const id = route.query.domain
  if (typeof id === 'string' && /^[a-zA-Z0-9-]+$/.test(id) &&
    (auth.can('domain.account.read', id) || auth.can('domain.alias.read', id))) return id
  return initialDomain.value
})
function pick(id: string) {
  if (id !== selected.value) void router.push({ name: 'account-domains', query: { domain: id } })
}
watch(filter, () => { page.value = 1 })
watch([filter, page], (_, previous, cleanup) => {
  if (!previous?.length) { void load(); return }
  const timer = globalThis.setTimeout(load, 220)
  cleanup(() => globalThis.clearTimeout(timer))
}, { immediate: true })
</script>

<template>
  <div class="stack">
    <ModuleHeader title="账号与别名" description="选择邮件域，搜索邮箱地址、管理账号或处理失效的别名。" scene="accounts">
      <template v-if="auth.canAnyDomain('domain.read')" #actions>
        <v-btn variant="outlined" prepend-icon="mdi-earth" to="/domains">邮件域管理</v-btn>
      </template>
    </ModuleHeader>
    <div class="directory-layout">
      <aside class="sheet domain-chooser">
        <div class="sheet-heading">
          <h2>邮件域 <small v-if="data" class="muted">({{ data.totalCount }})</small></h2>
          <button class="icon-btn" aria-label="刷新邮件域" @click="load"><v-icon size="17">mdi-refresh</v-icon></button>
        </div>
        <v-text-field :model-value="filter" clearable placeholder="查找邮件域" aria-label="查找邮件域" prepend-inner-icon="mdi-magnify" hide-details @update:model-value="filter = $event ?? ''" />
        <LoadError v-if="error" :message="error" class="mt-3" @retry="load" />
        <v-progress-linear v-if="busy" indeterminate color="primary" />
        <nav aria-label="可管理的邮件域">
          <button v-for="domain in data?.items" :key="domain.id" :aria-pressed="domain.id === selected" @click="pick(domain.id)">
            <v-icon size="17">mdi-earth</v-icon><span>{{ domain.name }}</span>
            <v-icon v-if="domain.id === selected" color="primary" size="17">mdi-check</v-icon>
          </button>
          <p v-if="!busy && data && !data.items.length" class="muted pa-3">没有匹配的邮件域</p>
        </nav>
        <v-pagination v-if="data && data.totalCount > data.pageSize" v-model="page" :length="Math.ceil(data.totalCount / data.pageSize)" :total-visible="3" />
      </aside>
      <section v-if="selected" class="directory-account-list">
        <AccountDirectoryView :key="selected" embedded :selected-domain-id="selected" />
      </section>
      <div v-else class="empty-state sheet">{{ busy ? '正在加载…' : '请选择可管理的邮件域' }}</div>
    </div>
  </div>
</template>

<style scoped>
.directory-layout { display: grid; grid-template-columns: clamp(200px, 17vw, 290px) minmax(0, 1fr); gap: var(--gap); align-items: start; }
.domain-chooser { padding: 10px 12px 12px; }
.sheet-heading { margin-bottom: 8px; }
nav { display: grid; gap: 3px; margin-top: 10px; }
nav button { display: flex; align-items: center; gap: 8px; padding: 8px 9px; text-align: left; border-radius: 6px; font-size: 13px; color: var(--text-secondary); }
nav button span { flex: 1; overflow-wrap: anywhere; }
nav button:hover { background: var(--bg-app); }
nav button[aria-pressed=true] { background: var(--color-primary-soft); font-weight: 620; color: var(--color-primary-strong); }
.directory-account-list { min-width: 0; }
.directory-account-list :deep(.page-header) { margin: 1px 0 5px; }
.directory-account-list :deep(h1) { font-size: 18px; }
@media (max-width: 950px) {
  .directory-layout { grid-template-columns: minmax(0, 1fr); }
  .domain-chooser { display: grid; align-items: center; grid-template-columns: auto minmax(0, 1fr); gap: 8px; }
  .sheet-heading { margin: 0; }
  nav { grid-column: 1/-1; display: flex; overflow-x: auto; margin-top: 0; }
  nav button { white-space: nowrap; }
}
</style>
