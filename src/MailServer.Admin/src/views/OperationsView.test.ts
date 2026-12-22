import { afterEach, describe, expect, it, vi } from 'vitest'
import { defineComponent } from 'vue'
import { flushPromises, shallowMount } from '@vue/test-utils'
import OperationsView from './OperationsView.vue'
import { api } from '../lib/api'

let granted = ['operations.mail.read', 'settings.read', 'task.read']
const route = { name: 'operations', query: {} }
vi.mock('../lib/api', () => ({ api: vi.fn(), apiDownload: vi.fn() }))
vi.mock('../stores/auth', () => ({ useAuthStore: () => ({ can: (code: string) => granted.includes(code) }) }))
vi.mock('vue-router', () => ({ useRoute: () => route, useRouter: () => ({ push: vi.fn() }) }))

const SlotWrapper = defineComponent({ name: 'SlotWrapper', props: ['title'], template: '<div><span>{{ title }}</span><slot /></div>' })
const Button = defineComponent({ name: 'VBtn', emits: ['click'], template: '<button @click="$emit(`click`)"><slot /></button>' })
const Dialog = defineComponent({ name: 'VDialog', props: ['modelValue'], template: '<div v-if="modelValue"><slot /></div>' })

function mountView() {
  return shallowMount(OperationsView, { global: { stubs: {
    PageHeader: SlotWrapper, VCard: SlotWrapper, VCardText: SlotWrapper, VCardActions: SlotWrapper,
    VTable: SlotWrapper, VAlert: SlotWrapper, VBtn: Button, VDialog: Dialog,
    VSpacer: true, VTextField: true, VSelect: true, VIcon: true, VProgressLinear: true, VPagination: true,
  } } })
}

afterEach(() => { vi.resetAllMocks(); granted = ['operations.mail.read', 'settings.read', 'task.read'] })

describe('operations center', () => {
  it('starts with a direct database-backed mail query and keeps content controls permission-gated', async () => {
    granted = ['operations.mail.read']
    vi.mocked(api).mockImplementation(async path => {
      if (String(path).startsWith('/operations/deliveries?')) return { items: [{ messageId: 'mail-1', internetMessageId: 'case@example.test', sender: 'actual@example.test', updatedAt: '2026-09-28T00:00:00Z' }], totalCount: 1, page: 1 } as never
      if (path === '/operations/messages/mail-1') return { message: { id: 'mail-1', internetMessageId: 'case@example.test', envelopeFrom: 'actual@example.test' }, originalRecipients: [], mailboxCopies: [], deliveryRecipients: [], quarantineRecipients: [] } as never
      if (String(path).endsWith('/recipient-tracking?page=1&pageSize=25')) return { items: [], totalCount: 0, page: 1, pageSize: 25 } as never
      throw new Error(`Unexpected request ${path}`)
    })
    const wrapper = mountView()
    await flushPromises()
    expect(api).toHaveBeenCalledWith('/operations/deliveries?page=1&pageSize=20')
    expect(wrapper.text()).toContain('case@example.test')
    await wrapper.findAll('button').find(button => button.text() === '详情')!.trigger('click')
    await flushPromises()
    expect(wrapper.text()).not.toContain('预览内容')
    expect(wrapper.text()).not.toContain('仅看邮件头')
    expect(wrapper.text()).not.toContain('下载原文')
    wrapper.unmount()
  })

  it('shows local and remote outcomes by recipient with a retry schedule and attempt history', async () => {
    const attempt = { attemptNumber: 2, succeeded: false, smtpStatusCode: '451', response: 'Try again later', createdAt: '2026-11-26T11:00:00Z' }
    vi.mocked(api).mockImplementation(async path => {
      if (String(path).startsWith('/operations/deliveries?')) return { items: [{
        messageId: 'mail-1', jobId: 'job-1', sender: 'sender@example.test', recipient: 'retry@remote.test',
        updatedAt: '2026-11-26T11:00:00Z', status: 'Deferred', attempts: 2,
      }], totalCount: 1, page: 1 } as never
      if (path === '/operations/messages/mail-1') return { message: { id: 'mail-1' } } as never
      if (String(path).endsWith('/recipient-tracking?page=1&pageSize=25')) return {
        items: [{
          address: 'local@example.test', originalRecipient: true, quarantine: [],
          mailboxCopies: [{ id: 'local-1', mailboxName: 'INBOX', uid: 7 }], deliveries: [],
        }, {
          address: 'retry@remote.test', originalRecipient: true, quarantine: [], mailboxCopies: [],
          deliveries: [{ id: 'job-1', status: 'Deferred', attempts: 2, nextAttemptAt: '2026-11-26T12:00:00Z', latestAttempt: attempt }],
        }, {
          address: 'failed@remote.test', originalRecipient: true, quarantine: [], mailboxCopies: [],
          deliveries: [{ id: 'job-2', status: 'Failed', attempts: 2, bouncePending: true }],
        }],
        totalCount: 3, page: 1, pageSize: 25,
      } as never
      if (String(path).endsWith('/deliveries/job-1/attempts?page=1&pageSize=50')) return { items: [attempt], totalCount: 1 } as never
      throw new Error(`Unexpected request ${path}`)
    })
    const wrapper = mountView()
    await flushPromises()
    await wrapper.findAll('button').find(button => button.text() === '详情')!.trigger('click')
    await flushPromises()
    const [local, retry, failure] = wrapper.findAll('.tracking-recipient')
    expect(local!.text()).toContain('本地已入箱')
    expect(retry!.text()).toContain('等待重试')
    expect(retry!.text()).toContain('下次重试')
    expect(retry!.text()).toContain('451 Try again later')
    expect(failure!.text()).toContain('退信通知待处理')
    await retry!.findAll('button').find(button => button.text() === '查看尝试')!.trigger('click')
    await flushPromises()
    expect(retry!.find('.tracking-attempts').text()).toContain('第 2 次')
    expect(failure!.find('.tracking-attempts').exists()).toBe(false)
    wrapper.unmount()
  })

  it('does not request mail when only service status is permitted', async () => {
    granted = ['settings.read']
    vi.mocked(api).mockResolvedValue({ processes: [{ processId: 'api-1', instanceName: 'host', roles: ['api'], state: 'unreported', lastSeenAt: '2026-09-27T00:00:00Z', estimatedCacheBytes: 0 }] } as never)
    const wrapper = mountView()
    await flushPromises()
    expect(api).toHaveBeenCalledWith('/settings/resources/status')
    expect(wrapper.text()).toContain('上报过期')
    expect(wrapper.text()).not.toContain('应用筛选')
    wrapper.unmount()
  })
})
