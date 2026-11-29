export interface SecurityEvent {
  id: string
  content: string
  action: string
  source: string
  status: 'Running' | 'Succeeded' | 'Failed' | 'Warning'
  createdAt: string
}

export const securityStatus = {
  Running: { label: '处理中', tone: 'neutral' },
  Succeeded: { label: '成功', tone: 'success' },
  Failed: { label: '失败', tone: 'danger' },
  Warning: { label: '需关注', tone: 'warning' },
} as const

export function eventType(action: string) {
  if (action.endsWith('.auth.failed')) return '登录失败'
  if (action === 'plugin.runtime.quarantine' || action.startsWith('quarantine.')) return '邮件隔离'
  if (action.startsWith('firewall.')) return '防火墙规则变更'
  return '邮件拒绝'
}

export function eventTime(value: string) {
  return new Date(value).toLocaleString('zh-CN', { hour12: false, timeZone: 'Asia/Shanghai' })
}
