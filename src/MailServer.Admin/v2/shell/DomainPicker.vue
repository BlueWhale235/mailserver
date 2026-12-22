<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { useRoute } from 'vue-router'
import { useAuthStore } from '../../src/stores/auth'
import { dnsState, fetchDomains, readDirectories } from '../lib/domains'
import UtilityPage from '../components/UtilityPage.vue'
import { useResource } from '../lib/useResource'

const auth = useAuthStore()
const route = useRoute()
const open = ref(false)
const query = ref('')
const page = ref(1)
const canRead = computed(() => auth.canAnyDomain('domain.read'))
const canBrowse = computed(() => canRead.value || auth.canAnyDomain('domain.account.read') || auth.canAnyDomain('domain.alias.read'))
const { data, error, busy, load, reset } = useResource(() => canRead.value
  ? fetchDomains(query.value, page.value, 10)
  : readDirectories(query.value, page.value))
watch(query, () => { page.value = 1 })
watch([open, query, page], ([visible], _, cleanup) => {
  reset()
  if (!visible) { page.value = 1; query.value = ''; return }
  const timer = globalThis.setTimeout(load, query.value ? 180 : 0)
  cleanup(() => globalThis.clearTimeout(timer))
})
</script>

<template>
  <template v-if="canBrowse">
    <button class="domain-picker" aria-label="切换邮件域" aria-haspopup="dialog" :aria-expanded="open" @click="open = true">
      <v-icon size="17">mdi-office-building-outline</v-icon><span>切换邮件域</span><v-icon size="16">mdi-chevron-right</v-icon>
    </button>
    <UtilityPage v-model="open" title="切换邮件域" scene="domains" :subtitle="data ? '共 ' + data.totalCount + ' 个邮件域' : ''">
      <template #tools>
        <div class="filter">
          <v-text-field v-model="query" autofocus placeholder="查找邮件域" aria-label="查找邮件域"
            hide-details prepend-inner-icon="mdi-magnify" />
        </div>
        <v-progress-linear v-if="busy" indeterminate color="primary" />
      </template>
      <button v-if="error" class="link" @click="load">加载失败，点击重试</button>
      <p v-else-if="data && !data.items.length" class="muted">没有匹配的邮件域</p>
      <div v-else class="menu-surface">
        <router-link v-for="item in data?.items" :key="item.id" :class="{ current: item.id === route.params.id }"
          :to="{ name: canRead ? 'domain-detail' : 'account-directory', params: { id: item.id } }" @click="open = false">
          <v-icon size="20">mdi-earth</v-icon>
          <span>{{ item.name }}
            <small v-if="'accountCount' in item && 'dnsStatus' in item">
              {{ item.accountCount }} 个账号 · DNS {{ dnsState(String(item.dnsStatus)).label }}
            </small>
          </span>
          <v-icon v-if="item.id === route.params.id" size="18" color="primary">mdi-check</v-icon>
          <v-icon v-else size="17">mdi-chevron-right</v-icon>
        </router-link>
      </div>
      <v-pagination v-if="data && data.totalCount > data.pageSize" v-model="page" :length="Math.ceil(data.totalCount / data.pageSize)" :total-visible="4" />
      <template #actions>
        <v-btn variant="outlined" :to="canRead ? '/domains' : '/account-domains'" append-icon="mdi-arrow-right" @click="open = false">全部邮件域</v-btn>
      </template>
    </UtilityPage>
  </template>
</template>

<style scoped>
.domain-picker { display: inline-flex; align-items: center; gap: 7px; background: white; border: 1px solid var(--border-strong); border-radius: 6px; padding: 0 10px; height: 33px; font-size: 13px; font-weight: 550; margin-right: 4px; }
.domain-picker:hover { border-color: var(--blue); color: var(--blue); }
.filter { padding: 16px var(--page-pad) 0; }
.menu-surface a { font-size: 14px; font-weight: 560; }
.menu-surface a.current { color: var(--color-primary); background: var(--color-primary-soft); }
small { display: block; font-size: 12px; font-weight: 400; color: var(--text-secondary); }
@media (max-width: 1080px) {
  .domain-picker { border: 0; width: 32px; margin: 0; justify-content: center; padding: 0; color: var(--text-secondary); }
  .domain-picker span, .domain-picker .v-icon:last-child { display: none; }
}
@media (max-width: 480px) { .domain-picker { display: none; } }
</style>
