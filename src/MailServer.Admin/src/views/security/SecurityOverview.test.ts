import { flushPromises, shallowMount } from '@vue/test-utils'
import { expect, it, vi } from 'vitest'
import SecurityOverview from './SecurityOverview.vue'
import { api } from '../../lib/api'

vi.mock('../../lib/api', () => ({ api: vi.fn() }))
vi.mock('../../stores/auth', () => ({
  useAuthStore: () => ({ canAnyDomain: () => true, can: () => false }),
}))

it.each([0, 2])('shows the quarantine review task only for a positive count (%i)', async count => {
  vi.mocked(api).mockResolvedValueOnce(count)
  const wrapper = shallowMount(SecurityOverview, {
    global: { stubs: { RouterLink: true, VIcon: true, VBtn: true, VBtnToggle: true, VProgressLinear: true } },
  })
  expect(wrapper.find('.review-task').exists()).toBe(false)
  await flushPromises()
  expect(wrapper.find('.review-task').exists()).toBe(count > 0)
  expect(wrapper.find('.security-overview-grid').exists()).toBe(count > 0)
  wrapper.unmount()
})
