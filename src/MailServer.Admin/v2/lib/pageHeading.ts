import type { Scene } from '../art/FlowArt.vue'
import type { RouteLocationNormalizedLoaded } from 'vue-router'

const copy: Record<string, [Scene, string]> = {
  'account-directory': ['accounts', '查询账号和关联别名，查看容量使用情况。'],
  'account-create': ['accounts', '为当前邮件域分配邮箱地址、初始密码和容量配额。'],
  'domain-rule-create': ['rules', '按顺序设置匹配条件和处理动作。'],
  'system-admins': ['credentials', '分配系统权限、限定可管理的邮件域，维护管理员账号。'],
  'system-api-keys': ['credentials', '管理外部应用访问凭据、授权范围和过期时间。'],
  'system-tasks': ['system', '查看任务周期、执行结果和最近的维护记录。'],
  'system-audit': ['operations', '按时间、操作人和资源查找变更记录。'],
  'system-plugins': ['system', '配置插件参数、运行顺序和启停状态。'],
  'system-templates': ['rules', '编辑和预览系统通知、退信等邮件模板。'],
  'system-settings': ['system', '按分区查看并保存服务配置，未保存的更改会单独标记。'],
  'system-recycle': ['archive', '查看已删除的对象，按需恢复或永久清理。'],
  'security-firewall': ['security', '根据 IP 地址和网段管理连接限制。'],
  'security-protection': ['security', '管理连接限制、登录保护和临时封禁。'],
  'security-events': ['operations', '按来源地址、事件类型与时间范围排查安全事件。'],
  quarantine: ['security', '核对隔离原因和邮件内容，审核后放行或删除。'],
}
const sections: Record<string, [Scene, string]> = {
  overview: ['domains', '域运行摘要、DNS 检查和客户端连接参数。'],
  rules: ['rules', '规则按优先级执行，展开规则可查看条件和处理动作。'],
  dns: ['domains', '生成和核对 DNS 记录，管理发件认证与传输安全。'],
  cert: ['certificates', '查看当前证书、有效期与邮件客户端连接方式。'],
  quota: ['archive', '核对当前使用量和域内邮箱的容量限制。'],
  quarantine: ['security', '核对隔离原因，审核当前邮件域的邮件。'],
  audit: ['operations', '查看当前邮件域的变更及操作人员。'],
  queue: ['delivery', '查看与当前域相关的投递、重试和失败任务。'],
}

export function editorHeading(route: RouteLocationNormalizedLoaded) {
  return copy[String(route.name)] ?? sections[String(route.params.tab)] ?? sections.overview
}

export function sidePageScene(route: RouteLocationNormalizedLoaded): Scene {
  switch (route.name) {
    case 'login': return 'credentials'
    case 'delivery': return route.query.tab === 'tls-reports' ? 'certificates' : 'delivery'
    case 'account-settings':
    case 'account-domains': return 'accounts'
    case 'operations': return route.query.tab === 'performance' ? 'performance' : 'operations'
    case 'performance': return 'performance'
    default: return editorHeading(route)[0]
  }
}
