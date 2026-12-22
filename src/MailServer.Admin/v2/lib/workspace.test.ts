import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createPinia, setActivePinia } from 'pinia'
import { effectScope, ref } from 'vue'
import { api, apiDownload } from '../../src/lib/api'
import { useMessageTrace } from '../../src/lib/useMessageTrace'
import { useAuthStore } from '../../src/stores/auth'
import { useInspector } from './inspector'
import { destinations, safeReturnPath, searchDestinations } from './navigation'
import { useResource } from './useResource'
import { fetchDomains } from './domains'

vi.mock('../../src/lib/api', () => ({ api: vi.fn(), apiDownload: vi.fn() }))
beforeEach(() => { setActivePinia(createPinia()) })
afterEach(() => { vi.resetAllMocks() })

describe('workspace access', () => {
  it('uses the first authorized module and rejects off-site or recursive login returns', () => {
    const auth = useAuthStore()
    auth.permissions.systemPermissions = ['queue.read']
    expect(destinations(auth).map(row => row.name)).toEqual(['delivery'])
    expect(searchDestinations(destinations(auth), 'SMTP 设置')).toEqual([])
    expect(searchDestinations(destinations(auth), '投递 队列')[0].name).toBe('delivery')
    for (const unsafe of ['//other.example', '/\\other.example', '/login?redirect=/', null, '/', 'https://other.example']) {
      expect(safeReturnPath(unsafe, auth)).toBe('/delivery')
    }
    expect(safeReturnPath('/delivery?tab=history', auth)).toBe('/delivery?tab=history')
  })

  it('guards mail inspection separately from content access', () => {
    const auth = useAuthStore()
    const inspector = useInspector()
    inspector.open('10')
    expect(inspector.id).toBe('')
    auth.permissions.systemPermissions = ['operations.mail.read']
    inspector.open('11')
    expect(inspector.id).toBe('11')
    expect(inspector.canReadContent).toBe(false)
    auth.permissions.systemPermissions.push('operations.mail.content.read')
    expect(inspector.canReadContent).toBe(true)
    inspector.close()
    expect(inspector.id).toBe('')
  })
})

describe('request lifecycle', () => {
  it('drops late responses to superseded searches and closed pages', async () => {
    const scope = effectScope()
    const pending: Array<(result: string) => void> = []
    const resource = scope.run(() => useResource(() => new Promise<string>(resolve => pending.push(resolve))))!
    const older = resource.load()
    const newer = resource.load()
    pending[1]('当前')
    await newer
    pending[0]('之前')
    await older
    expect(resource.data.value).toBe('当前')
    const last = resource.load()
    resource.reset()
    pending[2]('已关闭')
    await last
    expect(resource.data.value).toBeNull()
    expect(resource.busy.value).toBe(false)
    scope.stop()
  })

  it('does not request mail bodies, headers or downloads without permission', async () => {
    const scope = effectScope()
    const trace = scope.run(() => useMessageTrace(ref(false)))!
    vi.mocked(api).mockResolvedValueOnce({ message: { id: '42' } }).mockResolvedValueOnce({ items: [] })
    await trace.openDetail('42')
    await trace.preview()
    await trace.previewHeaders()
    await trace.downloadRaw()
    expect(vi.mocked(api).mock.calls.map(([path]) => path)).toEqual([
      '/operations/messages/42', '/operations/messages/42/recipient-tracking?page=1&pageSize=25',
    ])
    expect(apiDownload).not.toHaveBeenCalled()
    scope.stop()
  })

  it('ignores a late message response after another message is opened', async () => {
    const scope = effectScope()
    const trace = scope.run(() => useMessageTrace(ref(true)))!
    let respond!: (result: unknown) => void
    vi.mocked(api).mockReturnValueOnce(new Promise(resolve => { respond = resolve }))
      .mockResolvedValueOnce({ message: { id: '2' } }).mockResolvedValueOnce({ items: [] })
    const first = trace.openDetail('1')
    trace.toggleDetail(false)
    await trace.openDetail('2')
    respond({ message: { id: '1' } })
    await first
    expect(trace.detail.value?.message.id).toBe('2')
    expect(api).toHaveBeenCalledTimes(3)
    scope.stop()
  })

  it('pages across disjoint certificate expiry buckets without skipping items', async () => {
    const ids: Record<string, string[]> = { Expired: ['a'], Within7Days: ['b','c','d','e'], Within30Days: ['f','g'] }
    vi.mocked(api).mockImplementation(async path => {
      const query = new URL('http://local' + path).searchParams
      const bucket = ids[query.get('expiry')!]
      const start = (Number(query.get('page')) - 1) * 3
      return { items: bucket.slice(start, start + 3).map(id => ({ id })), totalCount: bucket.length }
    })
    const pages = await Promise.all([1, 2, 3].map(n => fetchDomains('', n, 3, '', '', 'attention')))
    expect(pages.map(page => page.totalCount)).toEqual([7, 7, 7])
    expect(pages.flatMap(page => page.items.map(row => row.id))).toEqual(['a', 'b', 'c', 'd', 'e', 'f', 'g'])
  })
})
