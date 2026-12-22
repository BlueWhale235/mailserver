<script setup lang="ts">
import { computed, onMounted } from 'vue'
import { useAuthStore } from '../../src/stores/auth'
import ModuleHeader from '../components/ModuleHeader.vue'
import LoadError from '../components/LoadError.vue'
import { time } from '../lib/format'
import { useSystemInfo } from '../lib/system'

const auth = useAuthStore()
const { data: info, busy, error, load } = useSystemInfo()
const sections = computed(() => {
  const data = info.value
  if (!data) return []
  return [
    { title: '主机环境', icon: 'mdi-server-outline', entries: {
      '主机名': data.hostName, '操作系统': data.operatingSystem, '系统架构': data.architecture, '可用逻辑处理器': data.processorCount,
    } },
    { title: '应用服务', icon: 'mdi-application-cog-outline', entries: {
      'MailServer 版本': data.version, '运行时': data.runtime, '运行模式': data.mode === 'all' ? '一体化部署' : '独立 API 服务',
      '数据库类型': data.databaseProvider, '启动时间': time(data.startedAt),
    } },
  ]
})
onMounted(load)
</script>

<template>
  <div class="stack">
    <ModuleHeader title="系统信息" :description="info?.hostName || '主机环境与应用服务'" scene="system">
      <router-link class="link" to="/system"><v-icon size="14">mdi-arrow-left</v-icon> 系统总览</router-link>
      <template #actions>
        <v-btn :loading="busy" variant="outlined" prepend-icon="mdi-refresh" @click="load">刷新</v-btn>
        <v-btn v-if="auth.can('dashboard.read')" color="primary" prepend-icon="mdi-chart-line" to="/monitor">资源监控</v-btn>
      </template>
    </ModuleHeader>
    <LoadError v-if="error" :message="error" @retry="load" />
    <div class="details">
      <section v-for="group in sections" :key="group.title" class="panel">
        <header class="panel-head"><h2><v-icon color="primary" size="19">{{ group.icon }}</v-icon> {{ group.title }}</h2></header>
        <dl>
          <div v-for="(value, label) in group.entries" :key="label">
            <dt>{{ label }}</dt><dd>{{ value ?? '未知' }}</dd>
          </div>
        </dl>
      </section>
    </div>
  </div>
</template>

<style scoped>
.details { display: grid; grid-template-columns: repeat(2, minmax(0,1fr)); gap: var(--gap); align-items: start; }
dl div { display: grid; grid-template-columns: minmax(9em, 32%) minmax(0, 1fr); border-top: 1px solid var(--border); font-size: 13px; }
dt, dd { overflow-wrap: anywhere; padding: 11px 16px; }
dt { background: #f8fafd; color: var(--text-secondary); }
@media (max-width: 835px) { .details { grid-template-columns: minmax(0,1fr); } }
</style>
