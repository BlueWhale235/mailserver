import { describe, expect, it } from 'vitest'
import { mockApi, mockApiDownload } from '../../src/lib/mockApi'
import type { DeliveryJob, DeliverySummary } from '../../src/views/delivery/types'
import type { Domain } from './domains'
import type { Overview, Traffic } from './overview'

type Page<T> = { items: T[]; totalCount: number }

describe('V2 demo data across workspaces', () => {
  it('matches the domain filters to the overview and searches both host and domain names', async () => {
    const totals = await mockApi<Overview>('/overview')
    const list = await mockApi<Page<Domain>>('/domains/search?page=1&pageSize=100')
    expect(list.totalCount).toBe(totals.domains)
    expect(list.items.reduce((sum, item) => sum + item.accountCount, 0)).toBe(totals.accounts)
    const [active, disabled, host] = await Promise.all([
      mockApi<Page<Domain>>('/domains/search?isActive=true&dnsStatus=PendingConfiguration'),
      mockApi<Page<Domain>>('/domains/search?isActive=false'),
      mockApi<Page<Domain>>('/domains/search?search=mail.northwind.cn'),
    ])
    expect(active.totalCount).toBe(totals.directMxUncheckedDomains)
    expect(disabled.items.length).toBeGreaterThan(0)
    expect(disabled.items.every(item => !item.isActive)).toBe(true)
    expect(host.items.map(row => row.name)).toEqual(['northwind.cn'])
  })

  it('uses the same successful deliveries in activity charts, queue metrics and history', async () => {
    const today = await mockApi<Traffic>('/overview/traffic?days=1')
    const week = await mockApi<Traffic>('/overview/traffic?days=7')
    const queue = await mockApi<DeliverySummary>('/queues/summary')
    const history = await mockApi<Page<DeliveryJob>>('/queues?scope=History')
    expect(today.buckets).toHaveLength(6)
    expect(week.buckets).toHaveLength(7)
    expect(today.buckets.reduce((sum, bucket) => sum + bucket.delivered, 0)).toBe(history.totalCount)
    expect(week.buckets.at(-1)?.delivered).toBe(history.totalCount)
    expect(history.totalCount).toBe(queue.deliveredLast24Hours)
  })

  it('links each delayed job to its recipient, attempt history and original message', async () => {
    const { items } = await mockApi<Page<DeliveryJob>>('/queues?status=Deferred')
    expect(items.length).toBeGreaterThan(0)
    for (const job of items) {
      const path = '/operations/messages/' + job.traceId
      const tracking = await mockApi<Page<{ address: string; deliveries: DeliveryJob[] }>>(path + '/recipient-tracking')
      expect(tracking.items[0].address).toBe(job.recipient)
      expect(tracking.items[0].deliveries[0]).toMatchObject({ id: job.id, attempts: job.attempts, status: job.status })
      const attempts = await mockApi<Page<{ attemptNumber: number }>>(path + '/deliveries/' + job.id + '/attempts')
      expect(attempts.totalCount).toBe(job.attempts)
      const raw = await mockApiDownload(path + '/raw')
      expect(raw.fileName).toBe('message-' + job.traceId + '.eml')
      expect(raw.blob.type).toBe('message/rfc822')
    }
  })

  it('clears authentication caches independently of ending an individual webmail session', async () => {
    const sessions = () => mockApi<{ devices: { id: string; accountId: string }[] }>('/settings/webmail-sessions?page=1')
    const before = await sessions()
    await mockApi('/settings/cache/authentication', { method: 'DELETE' })
    const metrics = await mockApi<Array<{ items: number }>>('/settings/cache/runtime')
    expect(metrics[0].items).toBe(0)
    expect(metrics[1].items).toBe(0)
    expect(metrics[2].items).toBeGreaterThan(0)
    expect(await sessions()).toEqual(before)
    const [device, ...others] = before.devices
    await mockApi('/settings/webmail-sessions/' + device.accountId + '/' + device.id, { method: 'DELETE' })
    expect((await sessions()).devices).toEqual(others)
  })

  it('provides both restorable and expired records, and rejects expired restoration', async () => {
    type Entry = { queueId: string; resourceId: string | null; purgeAfter: string }
    const items = await mockApi<Entry[]>('/recycle-bin')
    const expired = items.find(item => item.resourceId && Date.parse(item.purgeAfter) < Date.now())!
    expect(items.some(item => item.resourceId && Date.parse(item.purgeAfter) > Date.now())).toBe(true)
    await expect(mockApi('/recycle-bin/' + expired.queueId + '/restore', { method: 'POST' })).rejects.toThrow('保留期已结束')
  })
})
