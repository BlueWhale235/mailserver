import { onMounted, onUnmounted, ref, shallowRef, watch } from 'vue'
import { deleteLocal, listDrafts, saveLocal, takeSnapshot } from './draftStore.js'
import { requestWebmail } from './gateway.js'

export function useDraftRecovery({ props, mailbox, draft, files, sources, composing, busy, submit, announce, open, updateUrl }) {
  const account = props.accountId
  const status = ref('')
  const recoverable = shallowRef([])
  const conflict = ref(false)
  const pending = ref({})
  let editor = '', draftId = '', revision = 0, synced = 0
  let debounce, interval, lastInput = 0, lastHeartbeat = 0

  function start(id = '', key = crypto.randomUUID()) {
    editor = ''
    pending.value = {}
    clearTimeout(debounce)
    editor = key
    draftId = id
    revision = synced = 0
    status.value = ''
    conflict.value = false
  }

  function changed() {
    if (!editor || !composing.value) return
    revision++
    status.value = '尚未同步'
    clearTimeout(debounce)
    debounce = setTimeout(flush, 600)
  }
  watch([draft, pending], changed, { deep: true, flush: 'sync' })

  async function flush() {
    clearTimeout(debounce)
    if (!editor || revision === synced) return
    if (props.privateMode) {
      status.value = '仅保留在当前页面，请及时同步草稿'
      return false
    }
    const key = editor, version = revision
    try {
      await saveLocal({
        account, editor, draftId, stamp: crypto.randomUUID(), updated: Date.now(),
        contents: JSON.parse(JSON.stringify(draft.value)), pending: { ...pending.value },
        files: new Map(files), sources: new Map(sources),
      })
      if (key === editor && version === revision && version !== synced) {
        status.value = navigator.onLine ? '已保存到本机' : '离线 · 已保存到本机'
      }
      return true
    } catch {
      if (key === editor && version !== synced) status.value = '本机保存失败，请勿关闭页面'
      return false
    }
  }

  async function sync({ send = false, manual = false } = {}) {
    if (!editor || props.locked || busy.value || conflict.value || !composing.value) return false
    if (!manual && revision === synced) return true
    if (Object.values(pending.value).some(Boolean)) return false
    if (!navigator.onLine) {
      await flush()
      if (manual) announce('当前离线，请联网后重试。')
      return false
    }
    const key = editor, version = revision
    const submitted = new Map(files)
    const previous = new Map(sources)
    void flush()
    try {
      const result = await submit(draft.value, !send, draftId, true, !manual)
      if (!result || editor !== key) return false
      if (result.partiallySent) {
        status.value = '已部分发送，请核对收件人'
        return false
      }
      if (!send) {
        if (!result.draftId) throw new Error('未收到草稿编号')
        draftId = result.draftId
        const canReuse = [...submitted.values()].reduce((n, file) => n + file.size, 0) <= 5 * 1024 * 1024
        for (const attachment of result.attachments || []) {
          const name = attachment.name
          // Keep the local File for offline recovery. Reuse the server copy only if
          // the user did not replace or remove the file during the request.
          const unchanged = files.has(name) && submitted.get(name) === files.get(name)
          const existing = sources.has(name) && previous.get(name) === sources.get(name)
          if (unchanged && !canReuse) sources.delete(name)
          else if (unchanged || existing) sources.set(name, attachment.id)
        }
        updateUrl(draftId)
      } else {
        draftId = ''
        for (const name of files.keys()) sources.delete(name)
      }
      synced = version
      if (revision !== version) {
        await flush()
        return false
      }
      clearTimeout(debounce)
      status.value = send ? '已提交发送' : '草稿已同步'
      try { if (!props.privateMode) await deleteLocal(account, key) }
      catch { announce('本机草稿清理失败') }
      return key === editor && version === revision
    } catch (failure) {
      if (key !== editor) return false
      if (draftId && [404, 409].includes(failure.status)) conflict.value = true
      if (status.value !== '本机保存失败，请勿关闭页面') status.value = '同步失败，稍后重试'
      if (manual) announce(failure.message)
      return false
    }
  }

  async function refresh() {
    if (props.privateMode) return
    try {
      recoverable.value = (await listDrafts(account)).filter(row => !composing.value || row.editor !== editor).sort((a,b) => b.updated - a.updated)
    } catch { announce('浏览器本地存储不可用，请及时保存草稿。') }
  }

  async function recover(row, discard = false) {
    if (busy.value || props.locked || row.account !== account) return
    if (discard && !confirm('确认删除此本机草稿？')) return
    if (!discard && composing.value && revision !== synced) {
      announce('请先保存当前草稿。')
      return
    }
    const key = discard ? null : crypto.randomUUID()
    try {
      const data = await takeSnapshot(row, key)
      if (!discard) {
        start(data.draftId, key)
        files.clear()
        sources.clear()
        data.files.forEach((file, name) => files.set(name, file))
        data.sources.forEach((id, name) => sources.set(name, id))
        open(data.contents, data.draftId, data.pending)
        pending.value = data.pending
        changed()
      }
    } catch (error) { announce(error.message) }
    await refresh()
  }

  function copy() {
    draftId = ''
    for (const name of files.keys()) sources.delete(name)
    conflict.value = false
    updateUrl('')
    changed()
    void flush()
  }

  function activity(event) {
    if (event.isTrusted && !props.locked && !document.hidden) lastInput = Date.now()
  }
  function tick() {
    if (props.locked || !navigator.onLine) return
    if (lastInput > lastHeartbeat && !document.hidden) {
      lastHeartbeat = Date.now()
      requestWebmail('session/activity', { method: 'POST', headers: { 'X-Webmail-CSRF': mailbox.value.csrfToken } }).catch(() => {})
    }
    if (composing.value) void sync()
  }
  function visibility() { if (document.hidden) void flush() }
  onMounted(() => {
    if (!account) return
    void refresh()
    interval = setInterval(tick, 30000)
    window.addEventListener('online', tick)
    window.addEventListener('pagehide', flush)
    document.addEventListener('visibilitychange', visibility)
    document.addEventListener('input', activity, true)
    document.addEventListener('pointerdown', activity, true)
  })
  watch(composing, active => {
    if (!account) return
    if (active) {
      recoverable.value = recoverable.value.filter(row => row.editor !== editor)
    } else if (revision !== synced) {
      flush().then(() => refresh())
    }
  })
  watch(() => props.locked, locked => { if (locked) void flush(); else tick() })
  onUnmounted(() => {
    clearTimeout(debounce)
    clearInterval(interval)
    window.removeEventListener('online', tick)
    window.removeEventListener('pagehide', flush)
    document.removeEventListener('visibilitychange', visibility)
    document.removeEventListener('input', activity, true)
    document.removeEventListener('pointerdown', activity, true)
  })
  return { start, flush, sync, status, recoverable, recover, conflict, copy, pending, refresh }
}
