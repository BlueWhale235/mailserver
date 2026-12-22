<script setup lang="ts">
import { useConfirmation } from '../lib/useConfirmation'
import { onMounted, ref } from 'vue'
import { api } from '../lib/api'

defineProps<{ manage: boolean }>()
type Size = string | number
interface Stat { name: string; hits: Size; misses: Size; errors: Size; items: Size | null }
interface Device { address: string; accountId: string; id: string; deviceName: string; active: string; created: string; expires: string }
const confirmAction = useConfirmation()
const stats = ref<Stat[]>([])
const devices = ref<Device[]>([])
const page = ref(1)
const more = ref(false)
const busy = ref(false)
const error = ref('')
function ratio(s: Stat) {
  const total = Number(s.hits) + Number(s.misses)
  return total ? (100 * Number(s.hits) / total).toFixed(1) + '%' : '—'
}
async function load(target = page.value, remove = '') {
  if (busy.value) return
  busy.value = true
  error.value = ''
  try {
    if (remove) await api(remove, { method: 'DELETE' })
    const [metrics, sessions] = await Promise.all([
      api<Stat[]>('/settings/cache/runtime'),
      api<{ more: boolean; devices: Device[] }>('/settings/webmail-sessions?page=' + target),
    ])
    stats.value = metrics
    devices.value = sessions.devices
    more.value = sessions.more
    page.value = target
  } catch {
    error.value = '未能完成操作，请刷新后核对缓存和会话状态。'
  } finally { busy.value = false }
}
async function revoke(row: Device) {
  if (await confirmAction('确认让 ' + row.address + ' 的 ' + row.deviceName + ' 下线？', { title: '结束 Webmail 会话', accept: '确认下线', cancel: '取消' }))
    void load(page.value, '/settings/webmail-sessions/' + row.accountId + '/' + row.id)
}
async function clearCache() {
  if (await confirmAction('清空本机认证缓存？现有 Webmail 会话会保留。', { title: '清空认证缓存', accept: '确认清空', cancel: '取消' }))
    void load(page.value, '/settings/cache/authentication')
}
onMounted(() => load())
</script>

<template>
  <section class="mb-6">
    <div class="d-flex align-center flex-wrap ga-2">
      <h3 class="mr-auto">当前进程缓存</h3>
      <v-btn size="small" :loading="busy" @click="load()">刷新</v-btn>
      <v-btn v-if="manage" size="small" :disabled="busy" @click="clearCache">清空认证缓存</v-btn>
    </div>
    <v-alert v-if="error" type="warning" density="compact">{{ error }}</v-alert>
    <v-table density="compact" class="mb-4">
      <thead><tr><th>类型</th><th>条目</th><th>命中</th><th>未命中</th><th>命中率</th><th>错误</th></tr></thead>
      <tbody><tr v-for="row in stats" :key="row.name">
        <td>{{ row.name }}</td><td>{{ row.items ?? '—' }}</td><td>{{ row.hits }}</td><td>{{ row.misses }}</td><td>{{ ratio(row) }}</td><td>{{ row.errors }}</td>
      </tr></tbody>
    </v-table>
    <h3>Webmail 有效会话</h3>
    <v-table density="compact">
      <thead><tr><th>账号</th><th>设备</th><th>登录</th><th>最后活动</th><th>到期</th><th /></tr></thead>
      <tbody><tr v-for="row in devices" :key="row.id">
        <td>{{ row.address }}</td><td>{{ row.deviceName }}</td>
        <td>{{ new Date(row.created).toLocaleString() }}</td><td>{{ new Date(row.active).toLocaleString() }}</td>
        <td>{{ new Date(row.expires).toLocaleString() }}</td>
        <td><v-btn v-if="manage" color="error" variant="text" size="small" :disabled="busy" @click="revoke(row)">下线</v-btn></td>
      </tr></tbody>
    </v-table>
    <p v-if="!busy && !error && !devices.length">暂无有效会话</p>
    <div v-if="page > 1 || more">
      <v-btn :disabled="busy || page === 1" @click="load(page - 1)">上一页</v-btn>
      <v-btn :disabled="busy || !more" @click="load(page + 1)">下一页</v-btn>
    </div>
  </section>
</template>
