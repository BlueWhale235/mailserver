import { flushPromises, mount } from '@vue/test-utils'
import { describe, expect, it, vi } from 'vitest'
import { defineComponent } from 'vue'
import DomainMailProbe from './DomainMailProbe.vue'
import { api } from '../lib/api'

vi.mock('../lib/api', () => ({ api: vi.fn(), jsonBody: JSON.stringify }))

const Form = defineComponent({ template: '<form><slot /></form>' })
const Button = defineComponent({ template: '<button><slot /></button>' })
const Input = defineComponent({
  props: ['modelValue', 'label'],
  emits: ['update:modelValue'],
  template: '<input :aria-label="label" :value="modelValue" @input="$emit(\'update:modelValue\', $event.target.value)" />',
})

describe('domain mail probe', () => {
  it('sends one explicit test and refreshes the visible delivery and reply diagnostics', async () => {
    const path = '/domains/100/dns/mail-test'
    const sample = {
      sender: 'probe@example.test', recipient: 'recipient@remote.test', status: 'Pending', queueItemAvailable: true,
      createdAt: '2026-11-26T01:00:00Z', expiresAt: '2099-01-01T01:00:00Z',
    }
    const mock = vi.mocked(api)
    mock.mockResolvedValueOnce({ probe: null }).mockResolvedValueOnce(sample).mockResolvedValueOnce({
      probe: { ...sample, status: 'Delivered', route: 'DirectMx', remoteHost: 'mx.remote.test:25', tlsProtocol: 'Tls13',
        smtpResponse: '250 accepted', repliedAt: '2026-11-26T01:15:00Z' },
    })
    const wrapper = mount(DomainMailProbe, {
      props: { domainId: '100', domainName: 'example.test', canManage: true },
      global: { stubs: { VForm: Form, VBtn: Button, VTextField: Input, VAlert: true } },
    })
    await flushPromises()
    expect(mock).toHaveBeenCalledExactlyOnceWith(path)
    await wrapper.get('input[aria-label="本域回信邮箱"]').setValue(sample.sender)
    await wrapper.get('input[aria-label="站外测试邮箱"]').setValue(sample.recipient)
    await wrapper.get('form').trigger('submit')
    await flushPromises()
    expect(mock).toHaveBeenNthCalledWith(2, path, { method: 'POST',
      body: JSON.stringify({ sender: sample.sender, recipient: sample.recipient }) })
    expect(wrapper.text()).toContain('等待站外回信')

    await wrapper.get('button').trigger('click')
    await flushPromises()
    expect(mock).toHaveBeenNthCalledWith(3, path)
    for (const text of ['远端已接收', '入站已验证', 'Direct MX', 'mx.remote.test:25', 'Tls13', '250 accepted'])
      expect(wrapper.text()).toContain(text)
    wrapper.unmount()
  })
})
