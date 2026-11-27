import { readonly, ref, watch } from 'vue'

type NotificationType = 'success' | 'error' | 'warning' | 'info'

interface Notification {
  id: number
  type: NotificationType
  message: string
}

const notifications = ref<Notification[]>([])
const timers = new Map<number, ReturnType<typeof setTimeout>>()
let nextId = 0

export const activeNotifications = readonly(notifications)

export function showNotification(type: NotificationType, message: string) {
  if (!message?.trim()) return
  const existing = notifications.value.find(item => item.type === type && item.message === message)
  if (existing) return
  const notification = { id: ++nextId, type, message }
  notifications.value.unshift(notification)
  const oldest = notifications.value[20]
  if (oldest) dismissNotification(oldest.id)
  resumeNotification(notification)
}

export function pauseNotification(id: number) {
  clearTimeout(timers.get(id))
  timers.delete(id)
}

export function resumeNotification({ id, type }: Notification) {
  if (type === 'error' || type === 'warning') return
  pauseNotification(id)
  timers.set(id, setTimeout(() => dismissNotification(id), 7000))
}

export function dismissNotification(id: number) {
  pauseNotification(id)
  notifications.value = notifications.value.filter(item => item.id !== id)
}

export function clearNotifications() {
  for (const id of timers.keys()) pauseNotification(id)
  notifications.value = []
}

// Some views also use their error state to show retry controls or suppress empty states.
export function useNotificationMessage(type: NotificationType) {
  const message = ref('')
  watch(message, value => showNotification(type, value), { flush: 'sync' })
  return message
}
