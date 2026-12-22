import { api } from '../../src/lib/api'
import type { DirectoryPage } from '../../src/lib/accountDirectory'

export interface Domain {
  id: string
  name: string
  mailHostName?: string
  isActive: boolean
  dnsStatus: string
  dnsCheckedAt?: string
  accountCount: number
  usedBytes: number
  quotaBytes: number
  hasCertificate: boolean
  certificateIssuer?: string
  certificateNotAfter?: string
  dkimSelector?: string
  createdAt: string
}

export const dnsStates = {
  Healthy: { label: '已就绪', tone: 'success' },
  Unhealthy: { label: '检查失败', tone: 'warning' },
  Checking: { label: '检查中', tone: 'neutral' },
  PendingConfiguration: { label: '未检查', tone: 'neutral' },
} as const

export function dnsState(status: string) {
  return dnsStates[status as keyof typeof dnsStates] ?? dnsStates.PendingConfiguration
}

export const expiryOptions = [
  { value: '', title: '全部证书' },
  { value: 'attention', title: '已过期或 30 天内到期' },
  { value: 'none', title: '未配置证书' },
  { value: 'present', title: '已配置证书' },
  { value: 'Expired', title: '已过期' },
  { value: 'Within7Days', title: '7 天内到期' },
  { value: 'Within30Days', title: '8–30 天到期' },
  { value: 'Within60Days', title: '31–60 天到期' },
  { value: 'Later', title: '60 天后到期' },
]

export function fetchDomains(search: string, page: number, pageSize: number, enabled = '', dnsStatus = '', expiry = ''): Promise<DirectoryPage<Domain>> {
  if (expiry === 'attention') return certificateAlerts(search, page, pageSize, enabled, dnsStatus)
  const params = new URLSearchParams({ page: String(page), pageSize: String(pageSize) })
  if (search.trim()) params.set('search', search.trim())
  if (enabled) params.set('isActive', enabled)
  if (dnsStatus) params.set('dnsStatus', dnsStatus)
  if (expiry === 'none' || expiry === 'present') params.set('hasCertificate', String(expiry === 'present'))
  else if (expiry) params.set('expiry', expiry)
  return api<DirectoryPage<Domain>>('/domains/search?' + params)
}

// The API has disjoint expiry buckets. Page across them in urgency order,
// reading only the first pages and the slices needed for the requested page.
async function certificateAlerts(search: string, page: number, size: number, enabled: string, dns: string) {
  const buckets = ['Expired', 'Within7Days', 'Within30Days']
  const read = (index: number, n: number) => fetchDomains(search, n, size, enabled, dns, buckets[index])
  const first = await Promise.all(buckets.map((_, index) => read(index, 1)))
  const totalCount = first.reduce((sum, result) => sum + result.totalCount, 0)
  let skip = (page - 1) * size
  const items: Domain[] = []
  for (const [index, result] of first.entries()) {
    if (items.length >= size) break
    if (skip >= result.totalCount) { skip -= result.totalCount; continue }
    const n = Math.floor(skip / size) + 1
    const current = n === 1 ? result : await read(index, n)
    items.push(...current.items.slice(skip % size, skip % size + size - items.length))
    if (items.length < size && result.totalCount > n * size) {
      items.push(...(await read(index, n + 1)).items.slice(0, size - items.length))
    }
    skip = 0
  }
  return { items, totalCount, page, pageSize: size }
}

export function readDirectories(query: string, page: number) {
  const params = new URLSearchParams({ query: query.trim(), page: String(page) })
  return api<DirectoryPage<{ id: string; name: string }>>('/account-directories?' + params)
}
