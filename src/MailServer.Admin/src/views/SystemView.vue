<script setup lang="ts">
import { computed } from 'vue'
import PageHeader from '../components/PageHeader.vue'
import { useAuthStore } from '../stores/auth'
import { canAccessPage, systemPages } from '../lib/pageAccess'

const auth = useAuthStore()
const groups = computed(() => [
  { title: '身份与访问', routes: ['system-admins', 'system-api-keys'] },
  { title: '运维与审计', routes: ['system-tasks', 'system-audit', 'system-recycle'] },
  { title: '服务配置', routes: ['system-plugins', 'system-templates', 'system-settings'] },
  { title: '运行环境', routes: ['system-info'] }
].map(group => ({ title: group.title, items: systemPages.filter(item => group.routes.includes(item.routeName) && canAccessPage(item, auth)) }))
  .filter(group => group.items.length))
</script>

<template>
  <PageHeader title="系统" />
  <section v-for="group in groups" :key="group.title" class="mb-5"><h2 class="text-subtitle-1 mb-2">{{ group.title }}</h2>
  <div class="open-list settings-list">
    <router-link
      v-for="item in group.items"
      :key="item.routeName"
      :to="item.path"
      class="module-link"
    >
      <span class="module-icon"><v-icon>{{ item.icon }}</v-icon></span>
      <div><h2>{{ item.title }}</h2><p>{{ item.description }}</p></div>
      <span class="module-chevron" aria-hidden="true"><v-icon>mdi-chevron-right</v-icon></span>
    </router-link>
  </div></section>
</template>
