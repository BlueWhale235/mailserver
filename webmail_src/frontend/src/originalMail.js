import { captureFormat } from './rich-text.js'

async function restoreImage(img) {
  if (img.dataset.mailSrc?.startsWith('data:image/')) {
    img.src = img.dataset.mailSrc
    return
  }
  const path = img.dataset.mailInlineSrc
  if (!path || !path.startsWith('/api/webmail/mail/')) return
  try {
    const response = await fetch(path, { mode: 'same-origin' })
    if (response.status === 401) window.dispatchEvent(new Event('webmail-expired'))
    if (!response.ok) return
    const blob = await response.blob()
    if (blob.size > 780000 || !/^image\/(png|jpeg|webp)$/.test(blob.type)) return
    img.src = await new Promise((resolve, reject) => {
      const reader = new FileReader()
      reader.onload = () => resolve(reader.result)
      reader.onerror = reject
      reader.readAsDataURL(blob)
    })
  } catch { /* Leave unavailable or external images unloaded. */ }
}

export async function editableMail(message) {
  if (!message.htmlDocument) return [message.textBody || message.body || '']
  const parsed = new DOMParser().parseFromString(message.htmlDocument, 'text/html')
  for (const node of parsed.querySelectorAll('[data-mail-style]')) node.style.cssText = node.dataset.mailStyle
  await Promise.all([...parsed.querySelectorAll('img')].map(restoreImage))
  const wrapper = parsed.body.firstElementChild || parsed.body
  return captureFormat(wrapper.childNodes.length === 1 && wrapper.firstElementChild?.localName === 'div' ? wrapper.firstElementChild : wrapper)
}

export async function insertOriginal(contents, message) {
  const headers = ['发件人：' + message.from, '时间：' + [message.date, message.time].filter(Boolean).join(' '),
    '收件人：' + message.to, ...(message.cc ? ['抄送：' + message.cc] : []), '主题：' + message.subject]
  const original = await editableMail(message)
  contents.bodyFormat = [
    { tag: 'div', children: contents.body ? [contents.body] : [{tag:'br'}] },
    { tag: 'blockquote', children: [
      { tag: 'div', style: { color: '#64748b', fontSize: '12px' }, children: ['原始邮件'] },
      { tag: 'div', style: { backgroundColor: '#f3f5f8', fontSize: '14px' },
        children: headers.map(text => ({tag:'div', children:[text]})) },
      { tag: 'br' }, ...original
    ] }
  ]
  contents.body += '\n\n原始邮件\n' + headers.join('\n') + '\n\n' + (message.textBody || message.body || '')
  contents.quoteStyle = ''
}
