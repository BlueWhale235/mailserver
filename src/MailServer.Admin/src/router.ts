import AppShell from './layouts/AppShell.vue'
import { createAdminRouter } from './adminRouter'

export default createAdminRouter({
  shell: AppShell,
  login: () => import('./views/LoginView.vue'),
  overview: () => import('./views/OverviewView.vue'),
  monitor: () => import('./views/MonitorView.vue'),
  domains: () => import('./views/DomainsView.vue'),
  directory: () => import('./views/AccountDomainsView.vue'),
  createDomain: () => import('./views/CreateDomainView.vue'),
  delivery: () => import('./views/DeliveryView.vue'),
  operations: () => import('./views/OperationsView.vue'),
  security: () => import('./views/security/SecurityWorkspace.vue'),
  securityHome: () => import('./views/security/SecurityOverview.vue'),
  system: () => import('./views/SystemView.vue'),
  systemInfo: () => import('./views/system/SystemInfoView.vue'),
  forbidden: () => import('./views/ForbiddenView.vue'),
})
