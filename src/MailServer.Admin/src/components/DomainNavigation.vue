<script setup lang="ts">
import { useRoute, useRouter } from 'vue-router'
import { computed } from 'vue'
import { domainPageTitles } from '../lib/domainNavigation'
import { usePermission } from '../composables/usePermission'

const props = defineProps<{ domainId: string; active: string }>()
const emit = defineEmits<{ select: [key: string] }>()
const { can } = usePermission()
const route = useRoute()
const router = useRouter()
const selected = computed(() => props.active === 'rules'
  ? (route.params.section === 'outgoing' ? 'outgoing' : 'incoming')
  : props.active)
function select(key: string) {
  if (key === 'incoming' || key === 'outgoing') {
    void router.push({ name: 'domain-detail', params: { id: props.domainId, tab: 'rules', section: key } })
  } else {
    emit('select', key)
  }
}
const groups = computed(() => {
  const read = can('domain.read', props.domainId)
  const directory = can('domain.account.read', props.domainId) || can('domain.alias.read', props.domainId)
  return [
    { title: '日常管理', items: [
      ['overview', 'mdi-view-dashboard-outline', read],
      ['accounts', 'mdi-account-multiple-outline', directory],
      ['incoming', 'mdi-inbox-arrow-down-outline', read],
      ['outgoing', 'mdi-send-outline', read],
      ['quarantine', 'mdi-shield-search', read && can('domain.quarantine.read', props.domainId)],
      ['queue', 'mdi-tray-full', read],
      ['audit', 'mdi-history', read],
    ] },
    { title: '域配置', items: [
      ['dns', 'mdi-dns-outline', read],
      ['cert', 'mdi-certificate-outline', read],
      ['quota', 'mdi-database-outline', read],
    ] },
  ].map(group => ({ title: group.title, items: group.items.filter(item => item[2]).map(item => ({
    key: String(item[0]), label: domainPageTitles[String(item[0])], icon: String(item[1]),
  })) })).filter(group => group.items.length)
})
</script>

<template>
  <nav aria-label="域管理">
    <section v-for="group in groups" :key="group.title">
      <div class="nav-label">{{ group.title }}</div>
      <button v-for="item in group.items" :key="item.key" type="button"
        :aria-current="selected === item.key ? 'page' : undefined" @click="select(item.key)">
        <v-icon size="18">{{ item.icon }}</v-icon>{{ item.label }}
      </button>
    </section>
  </nav>
</template>

<style scoped>
nav { padding: 0 12px 12px; }
.nav-label { padding: 12px 12px 5px; }
button { display: flex; align-items: center; gap: 12px; width: 100%; margin-block: 4px; padding: 9px 12px; border: 0; background: transparent; cursor: pointer; border-radius: 7px; color: var(--text-secondary); font-size: 14px; text-align: left; }
button:hover { background: var(--bg-app); }
button[aria-current] { background: var(--color-primary-soft); color: var(--color-primary-strong); font-weight: 650; }
</style>
