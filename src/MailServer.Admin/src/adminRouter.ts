import { createRouter, createWebHistory, type RouteComponent, type Router } from 'vue-router'
import { useAuthStore } from './stores/auth'
import { setSessionExpiredHandler } from './lib/api'
import { enablePreviewMode, isPreviewMode } from './lib/previewMode'
import { canAccessPage, firstAccessiblePath, getPageDefinition } from './lib/pageAccess'

const domainWorkspace = () => import('./views/DomainWorkspaceView.vue')

// Both entry points share the route contract, editor workspaces and authorization.
// createWebHistory reads the server-provided <base>, including AdminServer.PathBase.
type ViewLoader = () => Promise<{ default: RouteComponent }>
interface AdminViews {
  shell: RouteComponent
  login: ViewLoader
  overview: ViewLoader
  monitor: ViewLoader
  domains: ViewLoader
  directory: ViewLoader
  createDomain: ViewLoader
  delivery: ViewLoader
  operations: ViewLoader
  security: ViewLoader
  securityHome: ViewLoader
  system: ViewLoader
  systemInfo: ViewLoader
  forbidden: ViewLoader
}

export function createAdminRouter(views: AdminViews) {
  const router = createRouter({
    history: createWebHistory(),
    routes: [
      { path: '/login', name: 'login', component: views.login, meta: { public: true } },
      {
        path: '/', component: views.shell, children: [
          { path: '', name: 'overview', component: views.overview },
          { path: 'monitor', name: 'monitor', component: views.monitor },
          { path: 'domains', name: 'domains', props: to => ({ readiness: to.query.readiness }), component: views.domains },
          { path: 'account-domains', name: 'account-domains', component: views.directory },
          { path: 'domains/new', name: 'domain-create', component: views.createDomain },
          { path: 'domains/:id/accounts', name: 'account-directory', component: domainWorkspace },
          { path: 'domains/:id/accounts/new', name: 'account-create', component: () => import('./views/AccountSettingsView.vue') },
          { path: 'domains/:id/accounts/:accountId', name: 'account-settings', component: () => import('./views/AccountSettingsView.vue') },
          { path: 'domains/:id/aliases', redirect: to => ({ name: 'account-directory', params: { id: to.params.id }, query: to.query }) },
          { path: 'domains/:id/:tab(rules)/:section(incoming|outgoing)/create', name: 'domain-rule-create', component: domainWorkspace },
          { path: 'domains/:id/:tab?/:section?', name: 'domain-detail', component: domainWorkspace, beforeEnter: to => ['accounts', 'aliases'].includes(String(to.params.tab)) ? { name: 'account-directory', params: { id: to.params.id }, query: to.query } : true },
          { path: 'delivery', name: 'delivery', component: views.delivery,
            beforeEnter: to => {
              const { tab, ...query } = to.query
              return tab === 'operations' ? { name: 'operations', query: { ...query, tab: 'mail' } } : true
            } },
          { path: 'operations', name: 'operations', component: views.operations },
          { path: 'operations/performance', name: 'performance', component: views.operations },
          { path: 'security', component: views.security, children: [
            { path: '', name: 'security', component: views.securityHome },
            { path: 'quarantine', name: 'quarantine', component: () => import('./views/QuarantineView.vue') },
            { path: 'firewall', name: 'security-firewall', component: () => import('./views/SecurityView.vue') },
            { path: 'connection-protection', name: 'security-protection', component: () => import('./components/ConnectionProtectionPanel.vue') },
            { path: 'events', name: 'security-events', component: () => import('./views/security/SecurityEvents.vue') },
          ] },
          { path: 'system', name: 'system', component: views.system },
          { path: 'system/info', name: 'system-info', component: views.systemInfo },
          { path: 'system/admins', name: 'system-admins', component: () => import('./views/system/AdminsView.vue') },
          { path: 'system/api-keys', name: 'system-api-keys', component: () => import('./views/system/ApiKeysView.vue') },
          { path: 'system/tasks', name: 'system-tasks', component: () => import('./views/system/TasksView.vue') },
          { path: 'system/audit', name: 'system-audit', component: () => import('./views/system/AuditView.vue') },
          { path: 'system/plugins', name: 'system-plugins', component: () => import('./views/system/PluginsView.vue') },
          { path: 'system/message-templates', name: 'system-templates', component: () => import('./views/system/MessageTemplatesView.vue') },
          { path: 'system/settings', name: 'system-settings', component: () => import('./views/system/SystemSettingsView.vue') },
          { path: 'system/recycle-bin', name: 'system-recycle', component: () => import('./views/system/RecycleBinView.vue') },
          { path: 'forbidden', name: 'forbidden', component: views.forbidden },
        ]
      },
      { path: '/:pathMatch(.*)*', redirect: '/' }
    ]
  })

  router.beforeEach(async to => {
    if (import.meta.env.DEV && (to.query.preview === '1' || isPreviewMode())) {
      enablePreviewMode()
    }
    installSessionExpiryHandler(router)
    const auth = useAuthStore()
    await auth.initialize()
    if (!to.meta.public && !auth.session) return { name: 'login', query: { redirect: to.fullPath } }
    if (to.name === 'login' && auth.session && !isPreviewMode()) return firstAccessiblePath(auth)
    const page = getPageDefinition(to.name)
    const routeDomainId = typeof to.params.id === 'string' ? to.params.id : undefined
    if (page && !canAccessPage(page, auth, routeDomainId)) {
      return {
        name: 'forbidden',
        query: {
          from: to.fullPath.startsWith('/') && !to.fullPath.startsWith('//') ? to.fullPath : undefined,
          target: page.title,
        },
      }
    }
  })
  return router
}

/**
 * 任意 API 返回 401 时统一清理会话并回到登录页，保留安全的站内返回地址。
 * 并发 401 由 api.ts 去重，这里只处理一次；403 不触发本逻辑。
 */
function installSessionExpiryHandler(router: Router) {
  setSessionExpiredHandler(() => {
    const auth = useAuthStore()
    const current = router.currentRoute.value
    // 启动时的会话探测也会得到 401（此时本就没有会话），不应提示“会话已过期”。
    if (!auth.session) return
    const redirect = current.name === 'login' ? undefined : current.fullPath
    auth.clearSession()
    if (current.name === 'login') return
    void router.replace({
      name: 'login',
      query: {
        expired: '1',
        ...(redirect && redirect.startsWith('/') && !redirect.startsWith('//') ? { redirect } : {}),
      },
    })
  })
}
