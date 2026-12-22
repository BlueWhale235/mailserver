import { computed, ref } from 'vue'
import { defineStore } from 'pinia'
import { api, jsonBody } from '../lib/api'

interface Session {
  id: string
  userName: string
  authenticated?: boolean
  expiresAt?: string
}

export interface PermissionSnapshot {
  fullAccess: boolean
  systemPermissions: string[]
  allDomainPermissions: string[]
  domainPermissions: Record<string, string[]>
}

const emptyPermissions = (): PermissionSnapshot => ({
  fullAccess: false,
  systemPermissions: [],
  allDomainPermissions: [],
  domainPermissions: {},
})

export const useAuthStore = defineStore('auth', () => {
  const session = ref<Session | null>(null)
  const permissions = ref<PermissionSnapshot>({
    fullAccess: false,
    systemPermissions: [],
    allDomainPermissions: [],
    domainPermissions: {},
  })
  const initialized = ref(false)

  const permissionsLoaded = computed(() => initialized.value && session.value !== null)

  async function initialize() {
    if (initialized.value) return
    try {
      session.value = await api<Session>('/session/me')
      permissions.value = await api<PermissionSnapshot>('/session/permissions')
    } catch {
      clearSession()
    }
    initialized.value = true
  }

  function can(code: string, domainId?: string): boolean {
    const snapshot = permissions.value
    if (snapshot.fullAccess) return true
    const candidates = permissionCandidates(code)
    const includes = (grants: string[], value: string) => grants.some(grant => grant.toLowerCase() === value)
    if (domainId) {
      const domainCandidates = domainPermissionCandidates(candidates)
      return domainCandidates.some(value => includes(snapshot.allDomainPermissions, value)
        || Object.entries(snapshot.domainPermissions).some(([key, ids]) => key.toLowerCase() === value && includes(ids, domainId.toLowerCase())))
    }
    if (code === 'queue.read' || code === 'queue.manage') {
      if (canAnyDomain(code)) return true
    }
    return candidates.some(value => includes(snapshot.systemPermissions, value))
  }

  function canAllDomains(code: string): boolean {
    return permissions.value.fullAccess || permissionCandidates(code).some(value =>
      permissions.value.allDomainPermissions.some(grant => grant.toLowerCase() === value))
  }

  function canAnyDomain(code: string): boolean {
    const snapshot = permissions.value
    if (snapshot.fullAccess) return true
    const candidates = domainPermissionCandidates(permissionCandidates(code))
    return candidates.some(value => snapshot.allDomainPermissions.some(grant => grant.toLowerCase() === value)
      || Object.entries(snapshot.domainPermissions).some(([key, ids]) => key.toLowerCase() === value && ids.length > 0))
  }

  async function login(userName: string, password: string, remember: boolean) {
    session.value = null
    permissions.value = emptyPermissions()
    const nextSession = await api<Session>('/session/login', {
      method: 'POST',
      body: jsonBody({ userName, password, remember }),
    })
    permissions.value = await api<PermissionSnapshot>('/session/permissions')
    session.value = nextSession
    initialized.value = true
  }

  /**
   * 清空本地会话与权限。用于退出登录，以及 API 统一上报的 401 会话失效。
   * 不发送网络请求，避免会话已失效时继续调用后端。
   */
  function clearSession() {
    session.value = null
    permissions.value = emptyPermissions()
    initialized.value = true
  }

  async function logout() {
    await api<void>('/session/logout', { method: 'POST' })
    clearSession()
  }

  return { session, permissions, initialized, permissionsLoaded, initialize, can, canAnyDomain, canAllDomains, login, logout, clearSession }
})

function permissionCandidates(code: string) {
  const canonical = code.trim().toLowerCase()
  const reads = ['domain.read', 'api-key.read', 'admin.account.read', 'firewall.read', 'queue.read', 'settings.read', 'dns.read', 'task.read', 'domain.quarantine.read', 'domain.account.read', 'domain.alias.read']
  return reads.includes(canonical) ? [canonical, canonical.replace(/\.read$/, '.manage')] : [canonical]
}

function domainPermissionCandidates(candidates: string[]) {
  return candidates.flatMap(value => /^domain\.(quarantine|account|alias)\./.test(value) ? [value, value.replace(/^domain\.(quarantine|account|alias)\./, 'domain.')] : [value])
}
