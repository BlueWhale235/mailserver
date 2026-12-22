import { adminPages, canAccessPage, type PermissionChecker } from '../../src/lib/pageAccess'

export type Destination = {
  name: string
  title: string
  path: string
  icon: string
  keywords?: string
  description?: string
}

const labels: Record<string, [string, string, string?]> = {
  overview: ['系统概览', 'mdi-view-dashboard-outline', '首页 仪表盘 流量'],
  monitor: ['资源监控', 'mdi-chart-line', 'CPU 内存 磁盘 网络'],
  domains: ['邮件域', 'mdi-earth', '域名管理 域与邮箱 DNS MX 证书'],
  'account-domains': ['账号与别名', 'mdi-account-multiple-outline', '邮箱 账户 用户 通讯录'],
  delivery: ['投递中心', 'mdi-send-outline', '队列 发信 投递历史 退信 TLS 报告'],
  security: ['安全中心', 'mdi-shield-check-outline', '防护'],
  operations: ['运维中心', 'mdi-tools', '邮件查询 服务状态 维护检查'],
  system: ['系统总览', 'mdi-cog-outline', '配置 系统管理'],
  'system-api-keys': ['API 密钥', 'mdi-key-outline', 'API Key'],
  'system-audit': ['审计日志', 'mdi-text-box-search-outline'],
  'system-settings': ['全局设置', 'mdi-tune-variant', 'SMTP 系统设置'],
  'system-plugins': ['插件管理', 'mdi-puzzle-outline'],
  'system-recycle': ['回收站', 'mdi-delete-outline'],
}

export function destinations(auth: PermissionChecker): Destination[] {
  return adminPages.filter(page =>
    !page.path.includes(':') && canAccessPage(page, auth)
  ).map(page => {
    const [title, icon, keywords] = labels[page.routeName] ?? [page.title, page.icon]
    return { name: page.routeName, title, icon, keywords, path: page.path, description: page.description }
  })
}

export function linksFor(items: Destination[], names: string[]) {
  return names.map(name => items.find(item => item.name === name)).filter(item => item !== undefined)
}

export function searchDestinations(items: Destination[], input: string) {
  const words = input.toLowerCase().trim().split(/\s+/)
  return items.filter(item => {
    const text = [item.title, item.keywords, item.description, item.path].join(' ').toLowerCase()
    return words.every(word => text.includes(word))
  })
}

export function safeReturnPath(path: unknown, auth: PermissionChecker) {
  if (typeof path === 'string' && /^\/(?![\\/])/.test(path)
    && !/^\/login(?:[/?#]|$)/i.test(path) && path !== '/') return path
  return destinations(auth).find(item => item.name !== 'domain-create')?.path ?? '/forbidden'
}
