export function grantScopeLabel(item: { hasSystemGrants?: boolean; allDomains?: boolean; domainCount?: number }) {
  if (item.domainCount == null) return ''
  const scopes = []
  if (item.hasSystemGrants) scopes.push('系统权限')
  if (item.allDomains) scopes.push('全部邮件域')
  else if (item.domainCount) scopes.push(`${item.domainCount} 个指定域`)
  return scopes.join('、') || '暂无授权'
}
