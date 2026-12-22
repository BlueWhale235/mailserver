import { createAdminRouter } from '../src/adminRouter'
import { firstAccessiblePath, getPageDefinition } from '../src/lib/pageAccess'
import { useAuthStore } from '../src/stores/auth'
import WorkspaceShell from './shell/WorkspaceShell.vue'
import { waitForPageExits } from './lib/pageMotion'

const router = createAdminRouter({
  shell: WorkspaceShell,
  login: () => import('./pages/SignIn.vue'),
  overview: () => import('./pages/Overview.vue'),
  monitor: () => import('./pages/Monitor.vue'),
  domains: () => import('./pages/Domains.vue'),
  directory: () => import('./pages/Directory.vue'),
  createDomain: () => import('./pages/NewDomain.vue'),
  delivery: () => import('./pages/Delivery.vue'),
  operations: () => import('./pages/Operations.vue'),
  security: () => import('./pages/Security.vue'),
  securityHome: () => import('./pages/SecurityHome.vue'),
  system: () => import('./pages/System.vue'),
  systemInfo: () => import('./pages/SystemInfo.vue'),
  forbidden: () => import('./pages/NoAccess.vue'),
})

// A scoped administrator may have no dashboard grant. Send only root visits
// to their own landing page, leaving real authorization failures visible.
router.beforeEach(to => {
  if (to.name === 'forbidden' && to.redirectedFrom?.name === 'overview') {
    const home = firstAccessiblePath(useAuthStore())
    if (home !== '/forbidden') return home
  }
})

router.beforeResolve(waitForPageExits)

router.afterEach((to, from, failure) => {
  if (failure) return
  const title = getPageDefinition(to.name)?.title ?? (to.name === 'login' ? '登录' : '访问受限')
  document.title = title + ' - MailServer 管理控制台'
  if (to.path !== from.path) window.scrollTo({ top: 0 })
})

export default router
