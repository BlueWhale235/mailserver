<script setup lang="ts">
import { computed, onMounted } from 'vue'
import { useAuthStore } from '../../src/stores/auth'
import ModuleHeader from '../components/ModuleHeader.vue'
import { destinations, linksFor } from '../lib/navigation'
import { useSystemInfo } from '../lib/system'
import { time } from '../lib/format'

const auth = useAuthStore()
const items = computed(() => destinations(auth))
const groups = computed(() => [
  { name: '身份与访问', tone: 'blue', routes: ['system-admins', 'system-api-keys', 'system-audit'] },
  { name: '邮件服务', tone: 'teal', routes: ['system-settings', 'system-templates', 'system-plugins'] },
  { name: '运行与维护', tone: 'violet', routes: ['system-info', 'system-tasks', 'system-recycle'] },
].map(group => ({ ...group, links: linksFor(items.value, group.routes) })).filter(group => group.links.length))
const { data: info, error, load } = useSystemInfo()
onMounted(() => { if (auth.can('settings.read')) void load() })
</script>

<template>
  <div class="stack">
    <ModuleHeader title="系统总览" scene="system" description="管理控制台访问权限、邮件服务配置和日常维护。">
      <template v-if="info">
        <span><v-icon size="15">mdi-server-outline</v-icon> {{ info.hostName }}</span>
        <span v-if="info.version">MailServer {{ info.version }}</span>
        <span>启动于 {{ time(info.startedAt) }}</span>
      </template>
      <button v-if="error" class="link" @click="load">无法获取主机信息，重试</button>
      <template #actions>
        <v-btn v-if="auth.can('settings.read')" variant="outlined" prepend-icon="mdi-chart-box-outline" to="/operations?tab=status">服务状态</v-btn>
        <v-btn v-if="auth.can('settings.read')" color="primary" prepend-icon="mdi-tune-variant" to="/system/settings">全局设置</v-btn>
      </template>
    </ModuleHeader>
    <div class="catalog">
      <section v-for="group in groups" :key="group.name" class="panel">
        <header class="panel-head"><h2>{{ group.name }}</h2></header>
        <router-link v-for="item in group.links" :key="item.name" :to="item.path" class="entry">
          <span :class="'tint-' + group.tone"><v-icon size="21">{{ item.icon }}</v-icon></span>
          <div><h3>{{ item.title }}</h3><p>{{ item.description }}</p></div>
          <v-icon size="18">mdi-chevron-right</v-icon>
        </router-link>
      </section>
    </div>
  </div>
</template>

<style scoped>
.catalog { display: grid; grid-template-columns: repeat(auto-fit, minmax(min(315px, 100%), 1fr)); gap: var(--gap); align-items: start; }
.panel-head { background: #fafbfd; }
.entry { display: flex; align-items: center; gap: 12px; padding: 15px 16px; border-top: 1px solid var(--border); }
.entry:hover, .entry:focus-visible { color: var(--color-primary-strong); background: #f5f9ff; outline-offset: -2px; }
.entry span { flex-shrink: 0; width: 37px; height: 37px; border-radius: 9px; display: grid; place-items: center; }
.entry p { font-size: 12px; color: var(--text-secondary); margin-top: 3px; }
.entry > .v-icon { margin-left: auto; color: var(--text-muted); }
</style>
