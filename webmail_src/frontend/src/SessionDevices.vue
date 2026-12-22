<script setup>
import { onMounted, ref, watch } from 'vue'
import { requestWebmail } from './gateway.js'

const props = defineProps({ csrfToken: String })
const devices = ref([])
const busy = ref(false)
const error = ref('')

async function refresh(revoke) {
  if (busy.value) return
  if (revoke && !confirm(`确定让「${revoke.deviceName}」退出登录？`)) return
  busy.value = true
  error.value = ''
  try {
    if (revoke) {
      await requestWebmail('session/devices/' + encodeURIComponent(revoke.id), {
        method: 'DELETE', headers: { 'X-Webmail-CSRF': props.csrfToken },
      })
      devices.value = devices.value.filter(device => device.id !== revoke.id)
    }
    devices.value = await requestWebmail('session/devices')
  } catch (failure) {
    error.value = failure.message
  } finally {
    busy.value = false
  }
}

onMounted(() => refresh())
watch(() => props.csrfToken, () => refresh())
</script>

<template>
  <button class="button subtle" :disabled="busy" @click="refresh()">{{ busy ? '正在更新…' : '刷新设备列表' }}</button>
  <button v-if="devices.some(d => !d.current)" class="text-button" :disabled="busy"
    @click="refresh({ id: 'others', deviceName: '其他所有设备' })">退出其他所有设备</button>
  <p v-if="error" role="alert">{{ error }}</p>
  <article v-for="device in devices" :key="device.id">
    <div>
      <strong>{{ device.deviceName }}</strong>
      <p>登录于 {{ new Date(device.createdAt).toLocaleString() }}</p>
      <p>最近活动 {{ new Date(device.lastActiveAt).toLocaleString() }}</p>
    </div>
    <span v-if="device.current">当前设备</span>
    <button v-else class="text-button" :disabled="busy" @click="refresh(device)">退出登录</button>
  </article>
</template>

<style scoped>
article { display:flex; align-items:center; justify-content:space-between; gap:12px; padding:18px 0; border-bottom:1px solid var(--line); }
article div { min-width:0; overflow-wrap:anywhere; }
article p { color:#586b80; margin-top:6px; font-size:13px; }
span,button { flex:none; }
[role=alert],.text-button { color:#b72937; }
</style>
