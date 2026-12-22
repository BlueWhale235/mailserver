import { captureFormat, cleanFormat, formatToDom } from './rich-text.js'
export { default as RichEditor } from './RichEditor.vue'

export function serializeFormat(format) {
  if (!format) return ''
  const container = document.createElement('div')
  container.append(...formatToDom(cleanFormat(format)))
  return container.innerHTML
}

// Only consume the gateway's filtered document. Never mount the original MIME HTML.
export function draftFormat(html) {
  if (!html) return null
  const doc = new DOMParser().parseFromString(html, 'text/html')
  const wrapper = doc.body.children.length === 1 && doc.body.firstElementChild?.localName === 'div'
  return captureFormat(wrapper ? doc.body.firstElementChild : doc.body)
}
