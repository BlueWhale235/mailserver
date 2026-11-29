<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import PageHeader from '../../components/PageHeader.vue'
import { api } from '../../lib/api'

interface SystemInfo {
  hostName: string
  operatingSystem: string
  architecture: string
  processorCount: number
  runtime: string
  version: string | null
  mode: 'all' | 'api'
  databaseProvider: string | null
  startedAt: string
}

const info = ref<SystemInfo | null>(null)
const error = ref('')
const sections = computed(() => {
  const data = info.value
  if (!data) return []
  return [
    { title: '服务器信息', groups: [
      [['主机名', data.hostName], ['操作系统', data.operatingSystem]],
      [['系统架构', data.architecture], ['可用逻辑处理器', data.processorCount]],
    ] },
    { title: '系统信息', groups: [
      [['MailServer 版本', data.version ?? '未知'], ['运行时', data.runtime]],
      [['运行模式', data.mode === 'all' ? '一体化部署' : '独立 API 服务'],
       ['数据库类型', data.databaseProvider ?? '未知'],
       ['当前服务启动时间', new Date(data.startedAt).toLocaleString()]],
    ] },
  ]
})

async function load() {
  error.value = ''
  try { info.value = await api<SystemInfo>('/system/info') }
  catch (e) { error.value = e instanceof Error ? e.message : '读取系统信息失败' }
}
onMounted(load)
</script>

<template>
  <PageHeader title="系统信息" />
  <v-alert v-if="error" type="error">{{ error }} <v-btn variant="text" @click="load">重试</v-btn></v-alert>
  <v-progress-linear v-else-if="!info" indeterminate aria-label="正在读取系统信息" />
  <section v-for="section in sections" :key="section.title" class="info-panel">
    <h2>{{ section.title }}</h2>
    <dl v-for="(group, index) in section.groups" :key="index">
      <div v-for="[label, value] in group" :key="label" class="info-row">
        <dt>{{ label }}</dt>
        <dd>{{ value }}</dd>
      </div>
    </dl>
  </section>
</template>

<style scoped>
.info-panel {
  margin-block-end: 16px;
  border: 1px solid var(--border-strong);
  border-radius: 5px;
  background: white;
  color: var(--text);
  overflow: hidden;
}
.info-panel h2 {
  padding: 11px 16px;
  border-bottom: 1px solid var(--border-strong);
  background: #f1f3f5;
  font-size: 16px;
  line-height: 1.45;
}
.info-panel dl { margin: 0 16px; padding: 12px 0; }
.info-panel dl + dl { border-top: 1px solid var(--border-strong); }
.info-row {
  display: grid;
  grid-template-columns: minmax(9em, 28%) minmax(0, 1fr);
  gap: 12px;
  padding-block: 4px;
  font-size: 14px;
  line-height: 1.55;
}
.info-row dt { font-weight: 600; }
.info-row dd { margin: 0; overflow-wrap: anywhere; }
@media (max-width: 600px) {
  .info-row { grid-template-columns: minmax(6em, 38%) minmax(0, 1fr); }
}
</style>
