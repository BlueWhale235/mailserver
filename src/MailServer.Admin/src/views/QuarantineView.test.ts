import { afterEach, describe, expect, it, vi } from 'vitest'
import { defineComponent } from 'vue'
import { flushPromises, shallowMount } from '@vue/test-utils'
import QuarantineView from './QuarantineView.vue'
import { api } from '../lib/api'
import { downloadQuarantineRaw } from '../lib/quarantine'
import { activeNotifications, clearNotifications } from '../lib/notifications'

afterEach(clearNotifications)

vi.mock('../lib/api', () => ({ api: vi.fn(), jsonBody: (value: unknown) => JSON.stringify(value) }))
vi.mock('../lib/quarantine', async importOriginal => {
  const actual = await importOriginal<typeof import('../lib/quarantine')>()
  return { ...actual, downloadQuarantineRaw: vi.fn() }
})
vi.mock('../stores/auth', () => ({ useAuthStore: () => ({ can: () => true, canAnyDomain: () => true }) }))
vi.mock('vue-router', () => ({ onBeforeRouteLeave: vi.fn() }))

const SlotWrapper = defineComponent({ name: 'SlotWrapper', template: '<div><slot /></div>' })
const Button = defineComponent({
  name: 'VBtn', props: ['disabled', 'loading'], emits: ['click'],
  template: '<button :disabled="disabled || loading" @click="$emit(`click`)"><slot /></button>',
})
const Dialog = defineComponent({
  name: 'VDialog', props: ['modelValue'],
  template: '<div v-if="modelValue" class="qa-dialog"><slot /></div>',
})

function mountView() {
  return shallowMount(QuarantineView, {
    global: { stubs: {
      PageHeader: SlotWrapper, StatusPill: true, VAlert: SlotWrapper, VProgressLinear: true,
      VTable: SlotWrapper, VCard: SlotWrapper, VCardText: SlotWrapper, VCardActions: SlotWrapper,
      VDialog: Dialog, VBtn: Button, VSelect: true, VTextField: true, VTextarea: true,
      VPagination: true, VCheckboxBtn: true,
    } },
  })
}

afterEach(() => {
  vi.restoreAllMocks()
})

describe('quarantine review', () => {
  it('uses each selected message domain for a batch operation and reports partial failures', async () => {
    const items = ['domain-1', 'domain-2'].map((domainId, index) => ({
      id: `record-${index + 1}`, domainId, sender: 'sender@example.net', recipients: ['alice@example.test'],
      reason: '命中策略', status: 'PendingReview', quarantinedAt: new Date().toISOString(),
    }))
    vi.mocked(api).mockClear()
    vi.mocked(api).mockImplementation(async (path, init) => {
      if (init?.method === 'POST') {
        if (path.includes('domain-2')) throw new Error('记录已处理')
        return undefined as never
      }
      if (path === '/quarantine/domains') return [] as never
      return { items, total: items.length } as never
    })
    const wrapper = mountView()
    await flushPromises()
    wrapper.findAllComponents({ name: 'VCheckboxBtn' })[0]!.vm.$emit('update:modelValue', true)
    await flushPromises()
    await wrapper.findAll('button').find(button => button.text() === '批量放行')!.trigger('click')
    wrapper.findAllComponents({ name: 'VTextField' }).find(field => field.attributes('label') === '输入「放行」确认')!
      .vm.$emit('update:modelValue', '放行')
    await flushPromises()
    await wrapper.findAll('button').find(button => button.text() === '确认放行')!.trigger('click')
    await flushPromises()
    expect(vi.mocked(api).mock.calls.filter(([, init]) => init?.method === 'POST').map(([path]) => path)).toEqual([
      '/domains/domain-1/quarantine/record-1/release', '/domains/domain-2/quarantine/record-2/release',
    ])
    expect(activeNotifications.value.map(item => item.message).join('\n')).toContain('1 封邮件处理失败')
    wrapper.unmount()
  })

  it('warns when preview is truncated and downloads the complete eml', async () => {
    const record = {
      id: 'record-1', domainId: 'domain-1', messageId: 'message-1', sender: 'sender@example.net',
      recipients: ['alice@example.test'], remoteAddress: '192.0.2.1', pluginId: 'risk', pluginName: '风险扫描',
      reason: '命中策略', status: 'PendingReview', quarantinedAt: '2026-09-21T08:00:00Z', size: 7_340_032,
    }
    vi.mocked(api).mockImplementation(async path => {
      if (path === '/quarantine/domains') return [{ id: 'domain-1', name: 'example.test' }] as never
      if (String(path).endsWith('/raw')) return { record, fileName: 'quarantine-record1.eml', content: 'preview', truncated: true } as never
      return { items: [record], page: 1, pageSize: 20, total: 1 } as never
    })
    vi.mocked(downloadQuarantineRaw).mockResolvedValue('quarantine-record1.eml')

    const wrapper = mountView()
    await flushPromises()
    const review = wrapper.findAll('button').find(button => button.text().trim() === '查看')!
    await review.trigger('click')
    await flushPromises()

    const dialog = wrapper.find('.qa-dialog')
    expect(dialog.text()).toContain('页面仅显示前 256K 字符')
    const download = dialog.findAll('button').find(button => button.text().includes('下载完整 .eml'))!
    await download.trigger('click')
    await flushPromises()
    expect(downloadQuarantineRaw).toHaveBeenCalledWith('domain-1', 'record-1')
    expect(activeNotifications.value.map(item => item.message).join('\n')).toContain('完整邮件原文已下载')
    wrapper.unmount()
  })
})
