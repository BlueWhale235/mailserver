import { beforeEach, describe, expect, it, vi } from 'vitest'
import { nextTick, reactive } from 'vue'
import { shallowMount } from '@vue/test-utils'
import DomainWorkspaceView from './DomainWorkspaceView.vue'
import AccountDirectoryView from './AccountDirectoryView.vue'
import DomainDetailView from './DomainDetailView.vue'

const access = vi.hoisted(() => ({ canReadDomain: true }))
const route = reactive({ name: 'account-directory', params: { id: 'domain-a' } })
vi.mock('vue-router', () => ({ useRoute: () => route }))
vi.mock('../composables/usePermission', () => ({ usePermission: () => ({ can: (permission: string, domainId: string) => permission === 'domain.read' && domainId === 'domain-a' && access.canReadDomain }) }))

beforeEach(() => {
  route.name = 'account-directory'
  route.params.id = 'domain-a'
})

describe('domain workspace layout', () => {
  it('shows the directory inside domain details when domain access is granted', () => {
    access.canReadDomain = true
    const wrapper = shallowMount(DomainWorkspaceView)
    expect(wrapper.findComponent(DomainDetailView).exists()).toBe(true)
    expect(wrapper.findComponent(AccountDirectoryView).exists()).toBe(false)
  })

  it('keeps account and alias access available without exposing domain details', () => {
    access.canReadDomain = false
    const wrapper = shallowMount(DomainWorkspaceView)
    expect(wrapper.findComponent(AccountDirectoryView).exists()).toBe(true)
    expect(wrapper.findComponent(DomainDetailView).exists()).toBe(false)
  })

  it('keeps domain details mounted across tabs and reloads them for another domain', async () => {
    access.canReadDomain = true
    route.name = 'domain-detail'
    const wrapper = shallowMount(DomainWorkspaceView)
    const details = wrapper.getComponent(DomainDetailView).vm

    route.name = 'account-directory'
    await nextTick()
    expect(wrapper.getComponent(DomainDetailView).vm).toBe(details)

    route.name = 'domain-detail'
    route.params.id = 'domain-b'
    await nextTick()
    expect(wrapper.getComponent(DomainDetailView).vm).not.toBe(details)
  })
})
