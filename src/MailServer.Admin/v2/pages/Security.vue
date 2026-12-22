<script setup lang="ts">
import { computed } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { useAuthStore } from '../../src/stores/auth'
import { destinations, linksFor } from '../lib/navigation'
import ModuleTabs from '../components/ModuleTabs.vue'

const auth = useAuthStore()
const route = useRoute()
const router = useRouter()
const tabs = computed(() => linksFor(destinations(auth), ['security', 'quarantine', 'security-firewall', 'security-protection', 'security-events'])
  .map(({ name, title, icon }) => ({ key: name, title: name === 'security' ? '安全概览' : title, icon })))
</script>

<template>
  <ModuleTabs :tabs="tabs" :active="String(route.name)" label="安全中心" @select="name => router.push({ name })" />
  <div class="security-workspace"><router-view /></div>
</template>
