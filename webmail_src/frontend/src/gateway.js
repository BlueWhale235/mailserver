export async function requestWebmail(path, options) {
  const response = await fetch('/api/webmail/' + path, { cache: 'no-store', ...options })
  if (response.status === 401 && path !== 'session') window.dispatchEvent(new Event('webmail-expired'))
  if (response.status === 204) return null
  const data = await response.json().catch(() => null)
  if (!response.ok || !data) {
    throw Object.assign(new Error(data?.message || '邮箱服务暂时不可用，请重试。'), { status: response.status })
  }
  return data
}

export function webmailPath(url) {
  const { pathname, search } = new URL(url, location.origin)
  return pathname.replace(/^\//, '') + search
}

export function mailboxMessage(message) {
  const date = new Date(message.date)
  const today = new Date()
  const yesterday = new Date(today)
  yesterday.setDate(today.getDate() - 1)
  const recent = date.toDateString() === today.toDateString() ? '今天' : date.toDateString() === yesterday.toDateString() ? '昨天' : ''
  return {
    ...message,
    folder: ({ 收件箱: 'inbox', 草稿箱: 'drafts', 已发送: 'sent', 已删除: 'trash', 垃圾邮件: 'spam' })[message.folder] || message.folder,
    from: message.from || '', sender: message.sender || '未知发件人',
    body: message.textBody || '', summary: message.textBody?.split('\n')[0] || '',
    attachments: (message.attachments || []).map(attachment => attachment.name),
    attachmentLinks: message.attachments || [],
    attachmentSizes: Object.fromEntries((message.attachments || [])
      .filter(attachment => Number.isFinite(attachment.size)).map(attachment => [attachment.name, attachment.size])),
    group: recent || '更早',
    time: recent ? date.toLocaleTimeString('zh-CN', { hour: '2-digit', minute: '2-digit', hour12: false }) : date.toLocaleDateString('zh-CN'),
    date: date.toLocaleDateString('zh-CN'),
  }
}

export function postMailbox(path, csrfToken, body) {
  const headers = { 'X-Webmail-CSRF': csrfToken }
  if (!(body instanceof FormData)) {
    headers['Content-Type'] = 'application/json'
    body = JSON.stringify(body)
  }
  return requestWebmail(path, { method: 'POST', headers, body })
}
