const tags = new Set(['div', 'p', 'br', 'span', 'b', 'strong', 'i', 'em', 'u', 's', 'ol', 'ul', 'li', 'blockquote'])
const nativeTags = new Map([['font', 'span'], ['strike', 's']])
export const fonts = ['Microsoft YaHei', 'Arial', 'Georgia', 'monospace']
const sizes = { 1: '10px', 2: '12px', 3: '14px', 4: '16px', 5: '18px', 6: '24px', 7: '32px' }
const alignments = ['left', 'center', 'right', 'justify']
const color = /^(#[0-9a-f]{6}|rgb\(\d{1,3},\s*\d{1,3},\s*\d{1,3}\))$/i

function fontName(value) {
  if (typeof value !== 'string') return undefined
  return fonts.find(font => font.toLowerCase() === value.replaceAll('"', '').replaceAll("'", '').toLowerCase())
}

function safeStyle(style) {
  if (!style) return {}
  const result = {}
  const family = fontName(style.fontFamily)
  if (family) result.fontFamily = family
  if (Object.values(sizes).includes(style.fontSize)) result.fontSize = style.fontSize
  if (typeof style.color === 'string' && color.test(style.color)) result.color = style.color
  if (typeof style.backgroundColor === 'string' && color.test(style.backgroundColor)) result.backgroundColor = style.backgroundColor
  if (alignments.includes(style.textAlign)) result.textAlign = style.textAlign
  if (style.fontWeight === 'bold') result.fontWeight = 'bold'
  if (style.fontStyle === 'italic') result.fontStyle = 'italic'
  if (['underline', 'line-through'].includes(style.textDecoration)) result.textDecoration = style.textDecoration
  return result
}

export function cleanFormat(value, depth = 0) {
  if (!Array.isArray(value) || depth > 32) return []
  return value.flatMap(node => {
    if (typeof node === 'string') return [node]
    if (node?.tag === 'img') return inlineImage(node.src)
    if (!node || !tags.has(node.tag)) return []
    return [{ tag: node.tag, style: safeStyle(node.style), children: cleanFormat(node.children, depth + 1) }]
  })
}

function inlineImage(src) {
  return typeof src === 'string' && /^data:image\/(webp|png|jpeg);base64,[A-Za-z0-9+/]+=*$/.test(src)
    ? [{ tag: 'img', src }] : []
}

export function captureFormat(parent, depth = 0) {
  if (depth > 32) return []
  return Array.from(parent.childNodes).flatMap(node => {
    if (node.nodeType === Node.TEXT_NODE) return [node.textContent]
    if (node.nodeType !== Node.ELEMENT_NODE) return []
    if (node.localName === 'img') return inlineImage(node.getAttribute('src'))
    const tag = nativeTags.get(node.localName) || node.localName
    if (!tags.has(tag)) return captureFormat(node, depth + 1)
    const style = safeStyle({
      fontFamily: node.style.fontFamily || node.getAttribute('face'),
      fontSize: node.style.fontSize || sizes[node.getAttribute('size')],
      color: node.style.color || node.getAttribute('color'),
      backgroundColor: node.style.backgroundColor,
      textAlign: node.style.textAlign || node.getAttribute('align'),
      fontWeight: node.style.fontWeight,
      fontStyle: node.style.fontStyle,
      textDecoration: node.style.textDecoration,
    })
    return [{ tag, style, children: captureFormat(node, depth + 1) }]
  })
}

export function formatToDom(nodes) {
  return nodes.map(node => {
    if (typeof node === 'string') return document.createTextNode(node)
    const element = document.createElement(node.tag)
    if (node.tag === 'img') {
      element.src = node.src
      element.alt = '正文图片'
      return element
    }
    Object.assign(element.style, node.style)
    element.append(...formatToDom(node.children))
    return element
  })
}
