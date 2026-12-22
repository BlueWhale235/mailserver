// The demo selection belongs to this browser tab. Keep fixture data out of
// the normal application path and activate it only on the development server.
const key = 'mailserver-admin-preview'
const requested = import.meta.env.DEV ? new URLSearchParams(globalThis.location.search).get('preview') : null
if (import.meta.env.DEV && requested === '0') globalThis.sessionStorage.removeItem(key)
let preview = import.meta.env.DEV && (requested === '1' || globalThis.sessionStorage.getItem(key) === '1')

export function enablePreviewMode() {
  if (!import.meta.env.DEV) return
  preview = true
  globalThis.sessionStorage.setItem(key, '1')
}

export function isPreviewMode() { return import.meta.env.DEV && preview }
