<script setup lang="ts">
import { computed } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { canAccessPage, getPageDefinition } from '../../lib/pageAccess'
import { useAuthStore } from '../../stores/auth'

const auth = useAuthStore()
const route = useRoute()
const router = useRouter()
const tabs = computed(() => ['security', 'quarantine', 'security-firewall', 'security-protection', 'security-events']
  .map(getPageDefinition)
  .filter(item => item !== undefined)
  .filter(item => canAccessPage(item, auth)))
function selectTab(name: unknown) {
  if (typeof name === 'string' && name !== route.name) void router.push({ name })
}
</script>

<template>
  <div class="security-workspace">
    <h1 class="security-title">安全</h1>
    <v-tabs :model-value="route.name" slider-color="primary" class="security-tabs" aria-label="安全模块" @update:model-value="selectTab">
      <v-tab v-for="tab in tabs" :key="tab.routeName" :value="tab.routeName">{{ tab.routeName === 'security' ? '概览' : tab.title }}</v-tab>
    </v-tabs>
    <RouterView />
  </div>
</template>

<style>
.security-workspace { min-width: 0; }
.security-title { margin: 0; color: var(--text); font-size: 26px; }
.security-tabs { margin: 4px 0 20px; border-bottom: 1px solid var(--border); }
.security-tabs .v-tab { text-transform: none; color: var(--text); }
.security-tabs .v-tab[aria-selected="true"] { color: var(--color-primary-strong); }
.security-tabs .v-tab[aria-selected="true"]:not(:hover):not(:focus-visible) .v-btn__overlay { opacity: 0; }
.security-panel { padding: 20px; min-width: 0; }
.security-workspace .page-header { align-items: center; margin-bottom: 16px; gap: 12px; }
.security-workspace .page-header h1 { margin: 0; font-size: 20px; }
.security-workspace .bg-primary { color: #fff !important; }
.security-panel .v-table { border: 1px solid var(--border); border-radius: 8px; }
.security-panel .table-footer { border: 0; padding: 10px 0 0; }
.security-panel td { overflow-wrap: anywhere; }
@media (max-width: 720px) {
  .security-panel { padding: 12px; }
  .security-workspace .page-header { align-items: flex-start; }
}
</style>
