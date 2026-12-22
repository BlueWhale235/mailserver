import { computed } from 'vue'
import { defineStore } from 'pinia'
import { useAuthStore } from '../../src/stores/auth'
import { api } from '../../src/lib/api'
import { useResource } from './useResource'

export interface Overview {
  domains: number
  accounts: number
  aliases: number
  pendingDeliveries: number
  failedDeliveries: number
  storedBytes: number
  directMxHealthyDomains: number
  directMxAttentionDomains: number
  directMxUncheckedDomains: number
  expiringCertificates: number
  deliveredLast24Hours: number
  failedLast24Hours: number
  oldestPendingDeliveryAt: string | null
  generatedAt: string
}

export interface Traffic {
  days: number
  generatedAt: string
  p95DeliveryMilliseconds: number | null
  buckets: Array<{
    from: string
    to: string
    storedMessages: number
    delivered: number
    temporaryFailures: number
    permanentFailures: number
  }>
}

export const useOverview = defineStore('workspace-overview', () => {
  const auth = useAuthStore()
  const resource = useResource(() => api<Overview>('/overview'))
  const alerts = computed(() => {
    const data = resource.data.value
    if (!data) return []
    const domains = auth.canAnyDomain('domain.read')
    return [
      { title: '投递失败', count: data.failedDeliveries, icon: 'mdi-email-alert-outline', tone: 'red',
        to: auth.can('queue.read') ? '/delivery?tab=bounces' : '' },
      { title: 'Direct MX 检查失败', count: data.directMxAttentionDomains, icon: 'mdi-earth-off', tone: 'orange',
        to: domains ? '/domains?readiness=Unhealthy' : '' },
      { title: '未检查的邮件域', count: data.directMxUncheckedDomains, icon: 'mdi-earth', tone: 'blue',
        to: domains ? '/domains?readiness=PendingConfiguration' : '' },
      { title: '已过期或 30 天内到期的证书', count: data.expiringCertificates, icon: 'mdi-certificate-outline', tone: 'orange',
        to: domains ? '/domains?certificate=attention' : '' },
    ]
  })
  const pending = computed(() => alerts.value.filter(item => item.count > 0))
  return { ...resource, alerts, pending }
})
