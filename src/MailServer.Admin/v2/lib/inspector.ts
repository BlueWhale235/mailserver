import { computed, ref } from 'vue'
import { defineStore } from 'pinia'
import { useAuthStore } from '../../src/stores/auth'
import { showNotification } from '../../src/lib/notifications'

export const useInspector = defineStore('message-inspector', () => {
  const auth = useAuthStore()
  const id = ref('')
  const available = computed(() => auth.can('operations.mail.read'))
  const canReadContent = computed(() => available.value && auth.can('operations.mail.content.read'))
  function open(value: string) {
    if (available.value && value) id.value = value
  }
  function close() { id.value = '' }
  return { id, available, canReadContent, open, close }
})

export async function copyMessageId(id: string) {
  try {
    await globalThis.navigator.clipboard.writeText(id)
    showNotification('success', '已复制邮件 ID')
  } catch { showNotification('warning', '当前浏览器无法写入剪贴板，请手动复制邮件 ID。') }
}
