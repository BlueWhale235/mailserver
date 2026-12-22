import { afterEach, describe, expect, it, vi } from 'vitest'
import { defineComponent, h, nextTick, ref } from 'vue'
import { flushPromises, mount } from '@vue/test-utils'
import { VDialog as NativeDialog } from 'vuetify/components'
import { useConfirmation, type ConfirmAction } from '../../src/lib/useConfirmation'
import { provideConfirmations } from '../lib/confirmations'
import { waitForPageExits } from '../lib/pageMotion'
import SidePage from './SidePage.vue'

vi.mock('vue-router', () => ({ useRoute: () => ({ name: 'delivery', params: {}, query: {} }) }))
// Simulate the outer Vuetify animation and explicitly signal its completion.
// The inner Vue Transition must run for real, including when a slot disappears.
vi.mock('vuetify/components', () => ({
  VDialog: {
    name: 'NativeDialog',
    props: ['modelValue', 'persistent', 'transition'],
    emits: ['update:modelValue', 'afterLeave'],
    template: '<section><slot /></section>',
  },
}))

afterEach(() => { document.body.replaceChildren() })

function openPage(persistent = false, onRequestClose?: () => void) {
  const record = ref('')
  const wrapper = mount(defineComponent({
    setup() {
      const close = () => { record.value = '' }
      return () => h(SidePage, {
        modelValue: !!record.value, persistent, onRequestClose, 'onUpdate:modelValue': close,
      }, () => record.value ? h('div', { class: 'v-card-title' }, record.value) : null)
    },
  }), {
    attachTo: document.body,
    global: { stubs: { transition: false, FlowArt: true, VIcon: true } },
  })
  const dialog = wrapper.getComponent(NativeDialog)
  record.value = '待删除的记录'
  return { wrapper, dialog, record }
}

describe('V2 right-side pages', () => {
  it('retains a cleared record until the rightward exit finishes, then releases navigation and focus', async () => {
    const opener = document.createElement('button')
    document.body.appendChild(opener)
    opener.focus()
    const { wrapper, dialog, record } = openPage()
    await flushPromises()
    expect(dialog.props('transition')).toBe('page-slide')
    const close = wrapper.get('.side-page__close')
    ;(close.element as globalThis.HTMLElement).focus()
    await close.trigger('click')
    expect(record.value).toBe('')
    expect(dialog.props('modelValue')).toBe(false)
    const continued = vi.fn()
    const navigation = waitForPageExits().then(continued)
    await flushPromises()
    expect(continued).not.toHaveBeenCalled()
    expect(wrapper.text()).toContain('待删除的记录')
    dialog.vm.$emit('afterLeave')
    await navigation
    expect(continued).toHaveBeenCalledOnce()
    expect(wrapper.text()).toBe('')
    expect(document.activeElement).toBe(opener)
    wrapper.unmount()
  })

  it('resolves an interrupted exit on rapid reopen and on unmount', async () => {
    const { wrapper, record } = openPage()
    await nextTick()
    record.value = ''
    await nextTick()
    const first = waitForPageExits()
    await nextTick()
    record.value = '第二封邮件'
    await first
    await nextTick()
    expect(wrapper.text()).toBe('第二封邮件')
    record.value = ''
    await nextTick()
    const second = waitForPageExits()
    await nextTick()
    wrapper.unmount()
    await second
  })

  it('keeps persistent acknowledgements locked until the editor allows dismissal', async () => {
    const { wrapper, dialog, record } = openPage(true)
    await flushPromises()
    expect(dialog.props('persistent')).toBe(true)
    expect(wrapper.find('.side-page__close').exists()).toBe(false)
    dialog.vm.$emit('update:modelValue', false)
    expect(record.value).toBeTruthy()
    wrapper.unmount()
  })

  it('sends the close button and backdrop through the same draft guard', async () => {
    const guard = vi.fn()
    const { wrapper, dialog, record } = openPage(true, guard)
    await flushPromises()
    expect(dialog.props('persistent')).toBe(false)
    await wrapper.get('.side-page__close').trigger('click')
    dialog.vm.$emit('update:modelValue', false)
    expect(guard).toHaveBeenCalledTimes(2)
    expect(record.value).toBeTruthy()
    wrapper.unmount()
  })
})

describe('workspace confirmations', () => {
  it('never confirms a competing request and cancels on teardown', async () => {
    let ask!: ConfirmAction
    const Editor = defineComponent({ setup() { ask = useConfirmation(); return () => null } })
    const host = mount(defineComponent({
      setup() { return provideConfirmations() },
      render: () => h(Editor),
    }))
    const original = ask('放弃规则？')
    expect(await ask('删除账号？')).toBe(false)
    expect(host.vm.question?.message).toBe('放弃规则？')
    host.vm.decide(true)
    expect(await original).toBe(true)
    const pending = ask('删除账号？')
    host.unmount()
    expect(await pending).toBe(false)
  })
})
