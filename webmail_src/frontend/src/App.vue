<script setup>
import { computed, nextTick, onMounted, onUnmounted, ref, watch } from 'vue'
import { useDraftRecovery } from './useDraftRecovery.js'
import { editableMail, insertOriginal } from './originalMail.js'
import MeetingPage from './MeetingPage.vue'
import AccountPages, { accountPages } from './AccountPages.vue'
import Icon from './Icon.vue'
import MailFlag, { flagName } from './MailFlag.vue'
import MessageMenu from './MessageMenu.vue'
import MailList from './MailList.vue'
import ReaderContent from './ReaderContent.vue'
import RichEditor from './RichEditor.vue'
import ComposeRecipients from './ComposeRecipients.vue'
import { captureFormat, cleanFormat, formatToDom } from './rich-text.js'
import { blankDraft, createDemoMail, demoAddress, folders, loadDemoMail, persistDemoMail } from './mail.js'
import { mailboxMessage, postMailbox, requestWebmail, webmailPath } from './gateway.js'
import { useActions } from '../../wwwroot/actions.js'
import './gateway-actions.css'
import './compose.css'

const props = defineProps({ initialMailbox: Object, accountId: String, locked: Boolean, privateMode: Boolean })
const live = Boolean(props.initialMailbox)
const mailbox = ref(props.initialMailbox)
const messages = ref(live ? [] : loadDemoMail())
const liveError = ref('')
const liveBusy = ref(false)
const liveWriting = ref(false)
const composeFiles = new Map()
const attachmentSources = new Map()
const sending = ref(false)
defineExpose({ resume(token) { mailbox.value.csrfToken = token } })

let mailboxRequest
const pages = [...accountPages, { id: 'meeting', path: '/meetings/new' }]
const accountPage = ref(currentPage())
const inMeeting = computed(() => accountPage.value === 'meeting')
const deletedFolders = new Set()
let mailUrl = accountPage.value ? '' : location.href

function currentPage() {
  const path = location.pathname.replace(/\/$/, '').toLowerCase()
  return live && pages.find(item => item.path === path)?.id || ''
}
function showPage(page) {
  openMenu.value = ''
  closeDrawer()
  if (page === accountPage.value) return
  if (!accountPage.value) mailUrl = location.href
  const depth = accountPage.value ? history.state?.mailDepth : 0
  history.pushState({ mailDepth: depth == null ? null : depth + 1 }, '', pages.find(item => item.id === page).path)
  accountPage.value = page
}
function leavePage(message) {
  if (history.state?.mailDepth) history.go(-history.state.mailDepth)
  else {
    history.replaceState({}, '', '/mail')
    onHistory()
  }
  if (message) announce(message)
}
async function folderDeleted(id) {
  deletedFolders.add(id)
  if (route.value.folder === id) {
    checked.value = []
    route.value = { folder: mailbox.value.folders.find(f => f.icon === 'inbox')?.id,
      id: '', mode: '', filters: new URLSearchParams(), query: '' }
  }
  await loadMailbox()
}
function onHistory() {
  const previous = accountPage.value
  if (live && deletedFolders.has(new URLSearchParams(location.search).get('folder'))) {
    history.replaceState({}, '', '/mail')
  }
  accountPage.value = currentPage()
  if (accountPage.value) {
    if (!previous) mailUrl = ''
    return
  }
  if (!previous || mailUrl !== location.href) refreshRoute()
  if (previous) nextTick(() => accountButton.value?.focus())
}
const route = ref(readRoute())
const query = ref(route.value.query)
const filter = ref('all')
const checked = ref([])
const openMenu = ref('')
const showHeaders = ref(false)
const drawer = ref(false)
const searchInput = ref(null)
const list = ref(null)
const reader = ref(null)
const mailSplitKey = 'mail-workspace-list-width'
const minListWidth = 30
const maxListWidth = 66
const listWidth = ref(readListWidth())
const splitPointer = ref(null)
let splitOffset = 0
const recipient = ref(null)
const ccRecipient = ref(null)
const bccRecipient = ref(null)
const editor = ref(null)
const mobileMenu = ref(null)
const draft = ref(blankDraft())
const showCc = ref(false)
const showBcc = ref(false)
const showComposePreview = ref(false)
const composeExpanded = ref(false)
const notice = ref('')
let noticeTimer
let opener
let listPosition = 0
let draftBaseline = JSON.stringify(blankDraft())
const composeBufferKey = 'mail-workspace-compose-v1'
const mailboxStored = ref(true)

const navigationFolders = computed(() => {
  if (!live) return folders
  const items = mailbox.value.folders.map(folder => ({
    ...folder, icon: { sent: 'send', draft: 'file', junk: 'warning', archive: 'folder' }[folder.icon] || folder.icon,
  }))
  const inbox = items.findIndex(folder => folder.icon === 'inbox')
  items.splice(inbox + 1, 0, folders.find(folder => folder.id === 'starred'))
  return items
})
const activeFolder = computed(() => navigationFolders.value.find(folder => folder.id === route.value.folder))
const accountAddress = computed(() => live ? mailbox.value.address : demoAddress)
const sharedAddresses = computed(() => live ? mailbox.value.sharedAddresses || [] : [])
const unread = computed(() => live ? activeFolder.value?.unreadCount || 0 : messages.value.filter(mail => mail.folder === 'inbox' && mail.unread).length)
const selected = computed(() => live
  ? mailbox.value.reader?.id === route.value.id ? mailboxMessage(mailbox.value.reader) : undefined
  : messages.value.find(mail => mail.id === route.value.id))
const tools = live ? useActions({
  ComposeRecipients,
  get mailbox() { return mailbox.value },
  get busy() { return liveBusy.value || liveWriting.value },
  reload: () => loadMailbox(),
  async writeTo(address) { await compose(); draft.value.to = address },
}) : null
const Overlay = () => tools?.overlay()
const Cards = () => tools?.cards(selected.value)

async function moveToFolder(action, folderId, messageId = selected.value.id) {
  try {
    await postMailbox('actions/change', mailbox.value.csrfToken, { action, folderId, messageId })
    checked.value = []
    if (messageId === route.value.id) await closeMessage()
    else await loadMailbox()
  } catch (error) { showMailboxFailure(error) }
}

const readerAttachments = computed(() => {
  const message = selected.value
  if (!message) return []
  return message.attachmentLinks
    ? message.attachmentLinks.filter(file => !file.inline)
    : message.attachments.map(name => ({ name }))
})
const readerPending = computed(() => live && route.value.id && !selected.value && (liveBusy.value || liveError.value))
const isSearch = computed(() => Boolean(live ? route.value.filters.get('search') : route.value.query))
const isCompose = computed(() => route.value.mode === 'compose')
const recovery = useDraftRecovery({
  props, mailbox, draft, files: composeFiles, sources: attachmentSources, composing: isCompose,
  busy: liveWriting, submit: submitLiveMessage, announce,
  updateUrl(id) {
    if (isCompose.value && !accountPage.value) navigate({ id, mode: 'compose' }, true)
  },
  open(contents, id, pending) {
    navigate({ id, mode: 'compose' }, true)
    draft.value = contents
    showCc.value = Boolean(contents.cc || pending.cc)
    showBcc.value = Boolean(contents.bcc || pending.bcc)
    showComposePreview.value = false
    composeExpanded.value = false
    recoveryDialog.value.close()
    closeDrawer()
  },
})
const { status: draftStatus, pending, conflict, recoverable } = recovery
const recoveryDialog = ref(null)
async function chooseRecovery() {
  await recovery.refresh()
  recoveryDialog.value.showModal()
}
const visible = computed(() => {
  if (live) return mailbox.value.messages.map(mailboxMessage)
  const { folder, query: term } = route.value
  return messages.value.filter(mail => {
    if (term) {
      const searchable = `${mail.sender} ${mail.from} ${mail.to} ${mail.subject} ${mail.body}`.toLowerCase()
      return !['trash', 'spam'].includes(mail.folder) && searchable.includes(term.toLowerCase())
    }
    const inFolder = folder === 'starred' ? mail.starred && !['trash', 'spam'].includes(mail.folder) : mail.folder === folder
    return inFolder && (filter.value === 'all' || mail.unread || mail.id === route.value.id)
  })
})
const groups = computed(() => {
  const byDate = new Map()
  for (const mail of visible.value) {
    if (!byDate.has(mail.group)) byDate.set(mail.group, [])
    byDate.get(mail.group).push(mail)
  }
  return [...byDate]
})
const title = computed(() => isSearch.value ? '搜索结果' : activeFolder.value?.name || '邮箱')
const readerPosition = computed(() => visible.value.findIndex(mail => mail.id === route.value.id))
const previousLetter = computed(() => readerPosition.value > 0 ? visible.value[readerPosition.value - 1] : null)
const nextLetter = computed(() => readerPosition.value >= 0 ? visible.value[readerPosition.value + 1] : null)
const checkedMessages = computed(() => visible.value.filter(mail => checked.value.includes(mail.id)))
const allChecked = computed(() => visible.value.length > 0 && checkedMessages.value.length === visible.value.length)

function readListWidth() {
  try {
    const saved = Number(localStorage.getItem(mailSplitKey))
    if (saved >= minListWidth && saved <= maxListWidth) return saved
  } catch {
    // The split can still be adjusted for the current visit.
  }
  return 40
}

function setListWidth(width) {
  listWidth.value = Math.min(maxListWidth, Math.max(minListWidth, width))
}

function saveListWidth() {
  try {
    localStorage.setItem(mailSplitKey, String(listWidth.value))
  } catch {
    // Keep the adjusted width in memory.
  }
}

function startSplit(event) {
  if (event.button !== 0 || splitPointer.value !== null) return
  const handle = event.currentTarget
  splitOffset = event.clientX - handle.getBoundingClientRect().left
  handle.setPointerCapture(event.pointerId)
  splitPointer.value = event.pointerId
}

function moveSplit(event) {
  if (event.pointerId !== splitPointer.value) return
  const handle = event.currentTarget
  const pane = handle.parentElement.getBoundingClientRect()
  const width = pane.width - handle.offsetWidth
  if (width > 0) setListWidth((event.clientX - pane.left - splitOffset) / width * 100)
}

function stopSplit(event) {
  if (event.pointerId !== splitPointer.value) return
  splitPointer.value = null
  saveListWidth()
}

function adjustSplit(event) {
  const widths = { ArrowLeft: listWidth.value - 2, ArrowRight: listWidth.value + 2, Home: minListWidth, End: maxListWidth }
  if (!Object.hasOwn(widths, event.key)) return
  event.preventDefault()
  setListWidth(widths[event.key])
  saveListWidth()
}

if (!live) watch(messages, current => { mailboxStored.value = persistDemoMail(current) }, { deep: true, flush: 'sync' })
watch(draft, current => {
  if (!live && isCompose.value) writeComposeBuffer({ id: route.value.id, contents: current })
}, { deep: true, flush: 'sync' })

function readRoute() {
  if (live) {
    const filters = new URLSearchParams(location.search)
    const id = location.pathname.match(/^\/mail\/(\d+)$/)?.[1] || ''
    const starred = filters.get('folder') === 'starred'
    if (starred) filters.delete('folder')
    const mode = new URLSearchParams(location.hash.slice(1)).get('mode') === 'compose' ? 'compose' : ''
    return { folder: starred ? 'starred' : filters.get('folder') || mailbox.value.selectedFolder, query: filters.get('keyword') || '', id, mode, filters }
  }
  const params = new URLSearchParams(location.hash.slice(1))
  const folder = folders.some(item => item.id === params.get('folder')) ? params.get('folder') : 'inbox'
  return { folder, query: params.get('q') || '', id: params.get('mail') || '', mode: params.get('mode') === 'compose' ? 'compose' : '' }
}

function refreshRoute() {
  const previous = route.value
  const next = readRoute()
  if (live) {
    route.value = next
    query.value = next.query
    showHeaders.value = false
    openMenu.value = ''
    if (previous.folder !== next.folder || previous.filters.toString() !== next.filters.toString()) {
      checked.value = []
      if (list.value) list.value.scrollTop = 0
    }
    filter.value = next.filters.get('unread') === 'unread' ? 'unread' : 'all'
    if (!next.mode) loadMailbox(Boolean(next.id && previous.filters.toString() === next.filters.toString()
      && mailbox.value.messages.some(message => message.id === next.id)))
    return
  }
  const changingEditor = previous.mode === 'compose' && (next.mode !== 'compose' || previous.id !== next.id)
  if (changingEditor) holdDraft(previous.id)
  if (!previous.id && next.id && next.mode !== 'compose') listPosition = list.value?.scrollTop ?? 0
  route.value = next
  openMenu.value = ''
  if (previous.id !== next.id) showHeaders.value = false
  query.value = route.value.query
  if (previous.folder !== route.value.folder || previous.query !== route.value.query) {
    filter.value = 'all'
    checked.value = []
    if (list.value) list.value.scrollTop = 0
  } else if (previous.id && !next.id && !next.mode && previous.mode !== 'compose') {
    nextTick(() => { if (list.value) list.value.scrollTop = listPosition })
  }
  if (isCompose.value && (!previous.mode || previous.id !== route.value.id)) loadCompose()
  if (!isCompose.value && selected.value?.folder !== 'drafts' && selected.value) selected.value.unread = false
}

async function loadMailbox(detailOnly = false) {
  mailboxRequest?.abort()
  const controller = new AbortController()
  mailboxRequest = controller
  liveBusy.value = true
  liveError.value = ''
  try {
    const { id, filters, folder } = route.value
    const params = new URLSearchParams(filters)
    if (folder === 'starred') {
      params.delete('folder')
      params.set('search', 'true')
      params.set('scope', 'mailbox')
      params.set('starred', 'true')
    }
    if (id && detailOnly === true) {
      const detail = await requestWebmail('mail/' + encodeURIComponent(id) + '/detail', { signal: controller.signal })
      if (controller.signal.aborted) return
      mailbox.value.reader = detail
      nextTick(() => reader.value?.focus({ preventScroll: true }))
      return
    }
    const data = await requestWebmail(`mail${id ? '/' + id : ''}?${params}`, { signal: controller.signal })
    if (controller.signal.aborted) return
    if (data.address !== props.initialMailbox.address) return emit('session-expired')
    mailbox.value = data
    if (!accountPage.value) route.value = readRoute()
    if (id) nextTick(() => reader.value?.focus({ preventScroll: true }))
  } catch (error) {
    if (controller.signal.aborted) return
    if (error.status === 401) emit('session-expired')
    else liveError.value = error.message
  } finally {
    if (mailboxRequest === controller) liveBusy.value = false
  }
}

function goLive(url, replace = false) {
  history[replace ? 'replaceState' : 'pushState'](null, '', '/' + webmailPath(url))
  refreshRoute()
}

async function readLiveDetail(message) {
  if (selected.value?.id === message.id) return selected.value
  try {
    const reader = await requestWebmail('mail/' + encodeURIComponent(message.id) + '/detail')
    return mailboxMessage(reader)
  } catch (error) {
    showMailboxFailure(error)
  }
}

function showMailboxFailure(error) {
  if (error.status === 401) emit('session-expired')
  else announce(error.message)
}

async function updateLiveMessages(targets, action, close = false, quiet = false, flagColor) {
  if (!targets.length) return
  if (!quiet && liveWriting.value) return
  if (!quiet) liveWriting.value = true
  openMenu.value = ''
  try {
    await postMailbox('mail/actions', mailbox.value.csrfToken, { action, flagColor, ids: targets.map(message => message.id) })
    if (quiet) {
      if (action === 'read') {
        for (const target of targets) {
          const row = mailbox.value.messages.find(row => row.id === target.id)
          if (!row?.unread) continue
          row.unread = false
          const folder = mailbox.value.folders.find(folder => folder.name === row.folder)
          if (folder) folder.unreadCount = Math.max(0, folder.unreadCount - 1)
        }
      }
      return
    }
    checked.value = []
    if (close && route.value.id) await closeMessage()
    else await loadMailbox()
  } catch (error) {
    if (!quiet || error.status === 401) showMailboxFailure(error)
  } finally {
    if (!quiet) liveWriting.value = false
  }
}

async function submitLiveMessage(contents, isDraft, existingDraft, includeComposeAttachments = true, quiet = false) {
  if (liveWriting.value) return
  liveWriting.value = true
  try {
    const data = new FormData()
    for (const [key, value] of Object.entries({
      from: contents.from || accountAddress.value, to: contents.to, cc: contents.cc, bcc: contents.bcc, subject: contents.subject,
      source: contents.source || '', mode: contents.mode || 'new', receipt: !!contents.receipt,
      quote: !!contents.quoteStyle, plainQuote: contents.quoteStyle === 'plain',
      urgent: !!contents.urgent, sendAt: contents.sendAt || '',
      textBody: contents.body, draft: isDraft, separate: contents.separate,
    })) data.set(key, value)
    if (existingDraft) data.set('draftId', existingDraft)
    if (contents.bodyFormat?.length) {
      const rendered = document.createElement('div')
      rendered.append(...formatToDom(cleanFormat(contents.bodyFormat)))
      data.set('htmlBody', rendered.innerHTML)
    }
    if (includeComposeAttachments) {
      for (const file of contents.attachments) {
        if (attachmentSources.has(file)) data.append('sourceAttachments', attachmentSources.get(file))
        else if (composeFiles.has(file)) data.append('files', composeFiles.get(file), file)
      }
    }
    const session = await requestWebmail('session')
    if (!session.authenticated || session.accountId !== props.accountId || props.locked) {
      emit('session-expired')
      return
    }
    const result = await postMailbox('mail/compose', mailbox.value.csrfToken, data)
    if (quiet) return result
    if (result.partiallySent) {
      announce(`已提交 ${result.sentCount} 封邮件，其余发送未完成。`)
    } else {
      announce(isDraft ? '草稿已保存' : contents.sendAt ? '已安排发送 · ' + new Date(contents.sendAt).toLocaleString() : result.sentCount > 1 ? `已提交 ${result.sentCount} 封邮件` : '邮件已提交发送')
    }
    return result
  } catch (error) {
    if (includeComposeAttachments) throw error
    showMailboxFailure(error)
  } finally {
    liveWriting.value = false
  }
}

async function saveBeforeLeavingCompose() {
  if (!isCompose.value) return true
  if (liveWriting.value || !commitRecipients()) return false
  if (await recovery.sync()) return true
  if (navigator.onLine || props.locked || !await recovery.flush()) return false
  announce('离线草稿已保留，可从“恢复草稿”继续编辑。')
  return true
}

function navigate(changes, replace = false) {
  if (live) {
    if (inMeeting.value) accountPage.value = ''
    const filters = new URLSearchParams(route.value.filters)
    const { folder, id, query, mode } = { ...route.value, ...changes }
    if ('folder' in changes || 'query' in changes) {
      for (const key of [...filters.keys()]) {
        if (key.toLowerCase() !== 'pagesize') filters.delete(key)
      }
      if (folder) filters.set('folder', folder)
      if (query) {
        filters.set('search', 'true')
        filters.set('scope', 'mailbox')
        filters.set('keyword', query)
      }
    }
    if (folder === 'starred' && !query) filters.set('folder', 'starred')
    const target = `/mail${id ? '/' + id : ''}?${filters}${mode ? '#mode=compose' : ''}`
    if (mode || isCompose.value) {
      history[replace ? 'replaceState' : 'pushState'](null, '', target)
      route.value = readRoute()
      if (!mode) loadMailbox()
    } else goLive(target, replace)
    return
  }
  const { folder, query: term, id, mode } = { ...route.value, ...changes }
  const params = new URLSearchParams()
  if (folder !== 'inbox') params.set('folder', folder)
  if (term) params.set('q', term)
  if (id) params.set('mail', id)
  if (mode) params.set('mode', mode)
  const url = `${location.pathname}${location.search}${params.size ? `#${params}` : ''}`
  if (`${location.pathname}${location.search}${location.hash}` === url) return
  history[replace ? 'replaceState' : 'pushState'](null, '', url)
  refreshRoute()
}

async function changeFolder(folder) {
  if (live && !await saveBeforeLeavingCompose()) return
  navigate({ folder, query: '', id: '', mode: '' })
  query.value = ''
  closeDrawer()
}

function toggleCheck(id) {
  checked.value = checked.value.includes(id) ? checked.value.filter(item => item !== id) : [...checked.value, id]
}

function toggleAll() {
  checked.value = allChecked.value ? [] : visible.value.map(mail => mail.id)
}

function changeFilter(value) {
  if (live) {
    const filters = new URLSearchParams(route.value.filters)
    filters.delete('cursor')
    if (value === 'unread') {
      filters.set('search', 'true')
      filters.set('unread', 'unread')
      if (route.value.folder) filters.set('folder', route.value.folder)
    } else {
      filters.delete('unread')
      if (!route.value.query) filters.delete('search')
    }
    goLive('/mail?' + filters)
    return
  }
  filter.value = value
  checked.value = []
  openMenu.value = ''
}

function toggleMenu(menu) {
  openMenu.value = openMenu.value === menu ? '' : menu
}

async function updateBatch(action) {
  openMenu.value = ''
  if (!checkedMessages.value.length) return
  const targets = checkedMessages.value
  if (!live && action === 'trash' && targets.every(m => m.folder === 'drafts')) {
    messages.value = messages.value.filter(m => !targets.includes(m))
    checked.value = []
    return
  }
  if (action === 'forward') {
    const items = live ? await Promise.all(targets.map(readLiveDetail)) : targets
    if (items.some(item => !item)) return
    await compose(items[0], 'forward')
    if (targets.length > 1) {
      draft.value.subject = `Fwd: ${targets.length} 封邮件`
      draft.value.bodyFormat = null
      draft.value.body = items.map(mail => `${mail.sender} · ${mail.subject}\n\n${mail.body}`).join('\n\n────────────\n\n')
      draft.value.attachments = [...new Set(items.flatMap(mail => mail.attachments))]
      draft.value.attachmentSizes = Object.assign({}, ...items.map(mail => mail.attachmentSizes))
      for (const attachment of items.flatMap(mail => mail.attachmentLinks || [])) {
        if (!attachmentSources.has(attachment.name)) attachmentSources.set(attachment.name, attachment.id)
      }
    }
  } else if (live) {
    return updateLiveMessages(targets, action, action === 'restore' || action === 'trash')
  } else if (action === 'read' || action === 'star') {
    for (const mail of targets) {
      if (action === 'read') mail.unread = false
      else if (!mail.starred) { mail.starred = true; mail.flagColor = '' }
    }
    announce(action === 'read' ? '已标为已读' : '已添加星标')
  } else {
    for (const mail of targets) {
      if (action === 'trash') mail.previousFolder = mail.folder
      mail.folder = action === 'restore' ? mail.previousFolder || 'inbox' : 'trash'
    }
    if (targets.some(mail => mail.id === route.value.id)) closeMessage()
    announce(action === 'restore' ? '邮件已恢复' : '邮件已移到已删除')
  }
  checked.value = []
}

async function submitSearch() {
  if (live && !await saveBeforeLeavingCompose()) return
  query.value = query.value.trim()
  navigate({ query: query.value, id: '', mode: '' })
  searchInput.value?.blur()
}

async function openMessage(message, event) {
  if (live && !await saveBeforeLeavingCompose()) return
  opener = event?.currentTarget || document.activeElement
  if (live && message.folder === 'drafts') {
    const item = await readLiveDetail(message)
    if (item) compose(item)
    return
  }
  if (!live && message.folder === 'drafts') {
    compose(message)
    return
  }
  navigate({ id: message.id, mode: '' })
  if (live && message.unread) void updateLiveMessages([message], 'read', false, true)
  nextTick(() => reader.value?.focus({ preventScroll: true }))
}

async function closeMessage() {
  if (live && !await saveBeforeLeavingCompose()) return
  navigate({ id: '', mode: '' }, true)
  nextTick(() => opener?.focus({ preventScroll: true }))
}

async function compose(message, kind, body = '') {
  if (isCompose.value && !message) {
    if (inMeeting.value) leavePage()
    showComposePreview.value = false
    nextTick(() => recipient.value?.focus())
    return
  }
  if (live) {
    if (message && (kind === 'forward' || message.folder === 'drafts') && message.textBody === undefined) {
      message = await readLiveDetail(message)
      if (!message) return
    }
    composeFiles.clear()
    attachmentSources.clear()
    const draftSourceId = !kind && message?.folder === 'drafts' ? message.id : ''
    const initial = draftSourceId ? draftValues(message) : blankDraft()
    if (message?.htmlDocument && draftSourceId) initial.bodyFormat = await editableMail(message)
    draft.value = initial
    recovery.start(draftSourceId)
    for (const attachment of message?.attachmentLinks || []) attachmentSources.set(attachment.name, attachment.id)
    showCc.value = Boolean(draft.value.cc)
    showBcc.value = Boolean(draft.value.bcc)
    showComposePreview.value = false
    composeExpanded.value = false
  }
  const reply = kind ? composeFromMessage(message, kind, body) : null
  if (reply) await insertOriginal(reply, message)
  navigate({ id: !kind && message?.folder === 'drafts' ? message.id : '', mode: 'compose' })
  if (kind) {
    draft.value = reply
    showCc.value = Boolean(draft.value.cc)
  }
  nextTick(() => {
    const isReply = kind === 'reply' || kind === 'replyAll'
    const field = isReply ? editor.value : recipient.value
    field?.focus()
    if (isReply) field?.setSelectionRange(0, 0)
  })
}

function composeFromMessage(message, kind, body = '') {
  const contents = blankDraft()
  const isReply = kind !== 'forward'
  const prefix = isReply ? 'Re:' : 'Fwd:'
  const primary = message.folder === 'sent' ? message.to : message.replyAddress || message.from
  if (isReply && live) {
    contents.from = sharedAddresses.value.find(value => value.toLowerCase() === message.mailboxAddress?.toLowerCase()) || accountAddress.value
  }
  contents.to = isReply ? live ? addresses(primary).join(', ') : primary : ''
  if (kind === 'replyAll') {
    const headers = [contents.to, message.to, message.cc || ''].join(',')
    const recipients = live ? addresses(headers) : headers.split(',').map(address => address.trim())
    const own = new Set([accountAddress.value, contents.from || accountAddress.value].map(value => value.toLowerCase()))
    contents.to = [...new Set(recipients.filter(address => address && !own.has(address.toLowerCase())))].join(', ')
  }
  contents.subject = message.subject.toLowerCase().startsWith(prefix.toLowerCase()) ? message.subject : `${prefix} ${message.subject}`
  contents.body = body
  if (live) {
    contents.mode = kind === 'replyAll' ? 'all' : kind
    contents.source = message.id
    contents.quoteStyle = 'html'
    contents.originalText = message.textBody || message.body
    contents.originalFrom = message.from
  }
  if (!isReply) {
    contents.attachments = [...message.attachments]
    contents.attachmentSizes = { ...message.attachmentSizes }
  }
  return contents
}

async function sendQuickReply(message, { kind, body }, finished) {
  if (!body.trim()) return
  const contents = composeFromMessage(message, kind, body.trim())
  if (!contents.to) {
    compose(message, kind, body)
    return
  }
  if (live) {
    const result = await submitLiveMessage(contents, false, '', false)
    finished?.(Boolean(result))
    return
  }
  storeMessage('sent', '', contents)
  finished?.(true)
  announce(mailboxStored.value ? '回复已模拟发送' : '浏览器存储不可用，回复仅在本次访问保留')
}

function writeComposeBuffer(buffer) {
  try {
    if (buffer) localStorage.setItem(composeBufferKey, JSON.stringify(buffer))
    else localStorage.removeItem(composeBufferKey)
  } catch {
    if (buffer) announce('浏览器存储不可用，编辑内容仅在当前页面保留')
  }
}

function loadCompose() {
  const saved = selected.value
  const initial = saved?.folder === 'drafts' ? draftValues(saved) : blankDraft()
  draftBaseline = JSON.stringify(initial)
  let contents = initial
  try {
    const buffer = JSON.parse(localStorage.getItem(composeBufferKey))
    if (buffer?.id === route.value.id && buffer.contents) {
      contents = draftValues(buffer.contents)
    }
  } catch {
    // Continue from the saved draft if the editor buffer is unavailable.
  }
  draft.value = contents
  showCc.value = Boolean(contents.cc)
  showBcc.value = Boolean(contents.bcc)
  showComposePreview.value = false
  composeExpanded.value = false
}

function draftValues(message) {
  return {
    from: message.from || accountAddress.value,
    to: message.to || '', cc: message.cc || '', bcc: message.bcc || '', subject: message.subject || '', body: message.body || '',
    urgent: message.draftUrgent, sendAt: message.draftSendAt || '',
    source: message.draftSource, mode: message.draftMode || 'new', receipt: message.draftReceipt,
    quoteStyle: message.draftQuote ? (message.draftPlain ? 'plain' : 'html') : '',
    bodyFormat: Array.isArray(message.bodyFormat) ? cleanFormat(message.bodyFormat) : null, separate: Boolean(message.separate),
    attachments: [...message.attachments], attachmentSizes: { ...message.attachmentSizes },
  }
}

function updateEditor(values) {
  draft.value = { ...draft.value, ...values }
}

function commitRecipients(validate = false) {
  for (const [field, visible] of [[recipient, null], [ccRecipient, showCc], [bccRecipient, showBcc]]) {
    if (field.value.commit({ validate })) continue
    if (visible) visible.value = true
    nextTick(() => field.value?.focus())
    return false
  }
  return true
}

const scheduleDialog = ref(null)
const sendTime = ref('')
function openSchedule() {
  const date = draft.value.sendAt ? new Date(draft.value.sendAt) : new Date(Date.now() + 3600000)
  sendTime.value = new Date(date - date.getTimezoneOffset() * 60000).toISOString().slice(0, 16)
  scheduleDialog.value.showModal()
}
function setSchedule(clear = false) {
  const time = new Date(sendTime.value)
  if (!clear && !(time.getTime() > Date.now())) return
  draft.value.sendAt = clear ? '' : time.toISOString()
  scheduleDialog.value.close()
}
function toggleComposePreview() {
  openMenu.value = ''
  if (!showComposePreview.value && !commitRecipients()) return
  showComposePreview.value = !showComposePreview.value
  if (!showComposePreview.value) nextTick(() => editor.value?.focus())
}

function holdDraft(id) {
  if (JSON.stringify(draft.value) !== draftBaseline) {
    storeMessage('drafts', id)
    announce(mailboxStored.value ? '草稿已自动保存' : '浏览器存储不可用，草稿仅在本次访问保留')
  }
  writeComposeBuffer(null)
}

function storeMessage(folder, id, contents = draft.value) {
  const current = messages.value.find(mail => mail.folder === 'drafts' && mail.id === id)
  const to = contents.to.trim()
  const addresses = folder === 'sent' && contents.separate ? [...new Set(to.split(',').map(address => address.trim()).filter(Boolean))] : [to]
  const entry = {
    id: current?.id || crypto.randomUUID(), folder, sender: '我', from: demoAddress,
    cc: contents.cc.trim(), bcc: contents.bcc.trim(), subject: contents.subject.trim(), body: contents.body, separate: contents.separate,
    bodyFormat: contents.bodyFormat,
    summary: contents.body.trim().split('\n')[0], tone: 'lavender', group: '今天',
    time: new Intl.DateTimeFormat('zh-CN', { hour: '2-digit', minute: '2-digit', hour12: false }).format(new Date()),
    attachments: [...contents.attachments], attachmentSizes: { ...contents.attachmentSizes }, unread: false, starred: current?.starred || false,
  }
  const outgoing = addresses.map((address, index) => ({ ...entry, to: address, id: index === 0 ? entry.id : crypto.randomUUID() }))
  messages.value = [...outgoing, ...messages.value.filter(mail => mail.id !== entry.id)]
  if (contents === draft.value) draftBaseline = JSON.stringify(contents)
  return outgoing.length
}

async function commitCompose(folder) {
  if (liveWriting.value) return
  if (!commitRecipients(folder === 'sent')) return
  if (folder === 'sent' && draft.value.sendAt && !(Date.parse(draft.value.sendAt) > Date.now())) {
    openSchedule()
    return
  }
  if (live) {
    sending.value = folder === 'sent'
    try {
      if (!await recovery.sync({ send: sending.value, manual: true })) return
    } finally { sending.value = false }
    const target = navigationFolders.value.find(item => item.icon === (folder === 'drafts' ? 'file' : 'send'))
    navigate({ folder: target?.id || route.value.folder, query: '', id: '', mode: '' }, true)
    return
  }
  const count = storeMessage(folder, route.value.id)
  navigate({ folder, query: '', id: '', mode: '' }, true)
  if (!mailboxStored.value) announce('浏览器存储不可用，邮件仅在本次访问保留')
  else announce(folder === 'sent' ? count > 1 ? `已分别模拟发送 ${count} 封邮件` : '邮件已模拟发送' : '草稿已保存')
}

function addAttachments(event) {
  const files = Array.from(event.target.files)
  if (live) {
    for (const file of files) {
      composeFiles.set(file.name, file)
      attachmentSources.delete(file.name)
    }
  }
  draft.value.attachments = [...new Set([...draft.value.attachments, ...files.map(file => file.name)])]
  draft.value.attachmentSizes = {
    ...draft.value.attachmentSizes,
    ...Object.fromEntries(files.map(file => [file.name, file.size])),
  }
  event.target.value = ''
  openMenu.value = ''
}

function removeAttachment(index) {
  const [file] = draft.value.attachments.splice(index, 1)
  delete draft.value.attachmentSizes[file]
  composeFiles.delete(file)
  attachmentSources.delete(file)
}

function attachmentSize(file) {
  const size = draft.value.attachmentSizes[file]
  if (!Number.isFinite(size)) return ''
  if (size >= 1024 ** 2) return `${(size / 1024 ** 2).toFixed(1)} MB`
  if (size >= 1024) return `${Math.round(size / 1024)} KB`
  return `${size} B`
}

function attachmentType(file) {
  const ext = file.split('.').pop().toLowerCase()
  if (['doc', 'docx'].includes(ext)) return 'word'
  if (['ppt', 'pptx'].includes(ext)) return 'slides'
  if (['jpg', 'jpeg', 'png', 'gif', 'webp', 'bmp'].includes(ext)) return 'image'
  return ext === 'pdf' ? 'pdf' : 'file'
}

function moveMessage(message, folder) {
  if (live) return updateLiveMessages([message], folder === 'spam' ? 'junk' : folder, true)
  if (folder === 'trash' || folder === 'spam') message.previousFolder = message.folder
  message.folder = folder === 'restore' ? message.previousFolder || 'inbox' : folder
  closeMessage()
  announce(folder === 'trash' ? '邮件已移到已删除' : folder === 'spam' ? '邮件已移到垃圾箱' : '邮件已恢复')
}

function markListRead() {
  if (live) return updateLiveMessages(visible.value.filter(message => message.unread), 'read')
  const targets = visible.value
  for (const mail of targets) mail.unread = false
  openMenu.value = ''
  announce('当前列表已全部标为已读')
}

function markUnread(message) {
  if (live) return updateLiveMessages([message], 'unread')
  closeMessage()
  message.unread = true
  announce('已标为未读')
}

function openRawMessage(message) {
  if (live) {
    window.open('/api/webmail/mail/' + encodeURIComponent(message.id) + '/raw', '_blank', 'noopener,noreferrer')
    openMenu.value = ''
    return
  }
  const header = value => String(value || '').replace(/[\r\n]+/g, ' ')
  const headers = [
    'From: ' + header(message.from),
    'To: ' + header(message.to),
    ...(message.cc ? ['Cc: ' + header(message.cc)] : []),
    'Subject: ' + header(message.subject),
    'MIME-Version: 1.0',
    'Content-Type: text/plain; charset=UTF-8',
    'Content-Transfer-Encoding: 8bit',
  ]
  const source = headers.join('\r\n') + '\r\n\r\n' + message.body.replace(/\r?\n/g, '\r\n')
  const url = URL.createObjectURL(new Blob([source], { type: 'text/plain;charset=utf-8' }))
  window.open(url, '_blank', 'noopener,noreferrer')
  window.setTimeout(() => URL.revokeObjectURL(url), 60_000)
  openMenu.value = ''
}

async function copyLetter(message) {
  try {
    await navigator.clipboard.writeText(`${message.subject || '无主题'}\n${message.sender} <${message.from}>\n\n${message.body}`)
    announce('已复制邮件')
  } catch {
    announce('当前浏览器无法复制邮件')
  }
}

function printLetter() {
  window.print()
}

function revealAttachments() {
  const panel = document.getElementById('reader-attachments')
  panel?.scrollIntoView({ block: 'nearest' })
  panel?.focus({ preventScroll: true })
}

function selectAdjacent(message) {
  if (!message) return
  if (!live && message.folder === 'drafts') {
    compose(message)
    return
  }
  navigate({ id: message.id })
  nextTick(() => reader.value?.focus({ preventScroll: true }))
}

const addresses = value => (value || '').match(/[A-Z0-9.!#$%&'*+/=?^_`{|}~-]+@[A-Z0-9.-]+/gi) || []
const purgeDialog = ref(null)
const purgeTargets = ref([])
function askPurge(targets) {
  purgeTargets.value = [...targets]
  purgeDialog.value.showModal()
}
async function confirmPurge() {
  const targets = purgeTargets.value
  const close = targets.some(m => m.id === route.value.id)
  purgeDialog.value.close()
  if (live) return updateLiveMessages(targets, 'purge', close)
  messages.value = messages.value.filter(m => !targets.includes(m))
  checked.value = []
  if (close) closeMessage()
}
const messageMenu = ref(null)
let menuSequence = 0
let menuOpener
function openMessageMenu(message, event, colorOnly = false) {
  if (liveWriting.value || liveBusy.value) return
  openMenu.value = ''
  const multiple = !colorOnly && checked.value.includes(message.id) && checkedMessages.value.length > 1
  const atPointer = !colorOnly && event.type === 'contextmenu' && (event.clientX || event.clientY)
  menuOpener = event.target.closest('button') || event.currentTarget.querySelector('button')
  const rect = (menuOpener || event.currentTarget).getBoundingClientRect()
  messageMenu.value = {
    colorOnly, contextActions: event.type === 'contextmenu' || event.type === 'keydown',
    folders: live && !multiple && message.mailboxAddress === accountAddress.value ? mailbox.value.folders : [],
    address: multiple ? '' : addresses(message.folder === 'sent' ? message.to : message.from)[0],
    url: !multiple && live ? message.url || '/mail/' + message.id : '',
    key: ++menuSequence, targets: multiple ? checkedMessages.value : [message],
    x: atPointer ? event.clientX : rect.left, y: atPointer ? event.clientY : rect.bottom + 4,
  }
}
function closeMessageMenu(restore = false) {
  messageMenu.value = null
  if (restore) menuOpener?.focus({ preventScroll: true })
}
watch(route, () => closeMessageMenu())

async function applyMessageMenu(action, value) {
  const { targets: all, url, address } = messageMenu.value
  const targets = action === 'unstar' ? all.filter(m => m.flagColor) : all
  closeMessageMenu(true)
  if (action === 'purge') return askPurge(targets)
  if (action === 'move' || action === 'archive') return moveToFolder(action, value, targets[0].id)
  if (action === 'search') return navigate({ query: address, id: '' })
  if (action === 'tab' || action === 'window') {
    window.open(url, '_blank', action === 'window' ? 'popup,width=1100,height=800,noopener' : 'noopener')
    return
  }
  if (['reply', 'replyAll', 'forward'].includes(action)) {
    const message = live ? await readLiveDetail(targets[0]) : targets[0]
    if (message) await compose(message, action)
    return
  }
  if (!live && action === 'trash' && targets.every(m => m.folder === 'drafts')) {
    messages.value = messages.value.filter(m => !targets.includes(m))
    checked.value = []
    return
  }
  const moving = ['restore', 'trash', 'junk'].includes(action)
  const close = moving && targets.some(m => m.id === route.value.id)
  if (live) return updateLiveMessages(targets, action, close, false, value)
  for (const message of targets) {
    if (moving) {
      if (action !== 'restore') message.previousFolder = message.folder
      message.folder = action === 'restore' ? message.previousFolder || 'inbox' : action === 'junk' ? 'spam' : 'trash'
    } else if (action === 'read' || action === 'unread') message.unread = action === 'unread'
    else {
      message.starred = action === 'color'
      message.flagColor = value || ''
    }
  }
  checked.value = []
  if (close) closeMessage()
}

function toggleStar(message) {
  if (live) return updateLiveMessages([message], message.starred ? 'unstar' : 'star')
  message.starred = !message.starred
  message.flagColor = ''
}

function announce(text) {
  notice.value = text
  clearTimeout(noticeTimer)
  noticeTimer = setTimeout(() => { notice.value = '' }, 3000)
}

function closeDrawer(restoreFocus = false) {
  drawer.value = false
  if (restoreFocus) nextTick(() => mobileMenu.value?.focus())
}

const emit = defineEmits(['sign-out', 'session-expired'])
const accountButton = ref(null)

async function copyAccountAddress() {
  try {
    await navigator.clipboard.writeText(accountAddress.value)
    announce('邮箱地址已复制')
  } catch {
    announce('复制失败，请选中邮箱地址后复制')
  }
}

async function signOut() {
  if (live && isCompose.value && await recovery.flush() === false && !confirm('本机保存失败，仍要退出吗？')) return
  if (!live) navigate({ folder: 'inbox', query: '', id: '', mode: '' }, true)
  emit('sign-out')
}

function handleEscape(event) {
  if (document.querySelector('dialog[open]')) return
  if (event.key !== 'Escape') return
  if (openMenu.value === 'account') accountButton.value?.focus()
  openMenu.value = ''
  if (drawer.value) closeDrawer(true)
}

function dismissMenu(event) {
  if (!event.target.closest('.menu-anchor')) openMenu.value = ''
}

onMounted(() => {
  if (live && !accountPage.value && !location.pathname.startsWith('/mail')) {
    history.replaceState(null, '', mailbox.value.listUrl)
    route.value = readRoute()
  }
  const current = selected.value
  if (isCompose.value && !live) {
    loadCompose()
  } else if (live && isCompose.value && current?.folder === 'drafts') {
    compose(current)
  } else if (live && isCompose.value) {
    recovery.start()
  } else if (live && route.value.folder === 'starred') {
    loadMailbox()
  } else if (!live && current && !isCompose.value && current.folder !== 'drafts') {
    current.unread = false
  }
  window.addEventListener('popstate', onHistory)
  window.addEventListener('keydown', handleEscape)
  window.addEventListener('click', dismissMenu)
})

onUnmounted(() => {
  mailboxRequest?.abort()
  window.removeEventListener('popstate', onHistory)
  window.removeEventListener('keydown', handleEscape)
  window.removeEventListener('click', dismissMenu)
  clearTimeout(noticeTimer)
})
</script>

<template>
  <AccountPages v-if="accountPage && !inMeeting" :key="accountPage" :page="accountPage" :mailbox="mailbox"
    @deleted="folderDeleted" @navigate="showPage" @back="leavePage" @reload="loadMailbox()" />
  <div v-show="!accountPage || inMeeting" class="workspace" :class="{ 'drawer-open': drawer }">
    <header class="topbar">
      <button ref="mobileMenu" type="button" class="icon-button mobile-menu" aria-label="打开文件夹菜单" :aria-expanded="drawer" aria-controls="folder-nav" @click="drawer = !drawer"><Icon name="menu" /></button>
      <div class="wordmark"><img :src="$assetBase + 'webmail-logo.svg'" alt="Webmail"></div>
      <form class="search" role="search" @submit.prevent="submitSearch">
        <Icon name="search" />
        <input v-model="query" ref="searchInput" type="search" aria-label="搜索邮件" placeholder="搜索" />
        <button v-if="query || isSearch" type="button" class="icon-button clear-search" aria-label="清除搜索" @click="query = ''; submitSearch()"><Icon name="close" /></button>
      </form>
      <button v-if="live && recoverable.length" class="text-button recover-button" @click="chooseRecovery">恢复草稿 ({{ recoverable.length }})</button>
      <div class="account-menu menu-anchor">
        <button ref="accountButton" class="profile" type="button" aria-label="账户菜单" aria-controls="account-panel" :aria-expanded="openMenu === 'account'" @click="toggleMenu('account')">
          <span class="avatar lavender" aria-hidden="true">我</span><span class="profile-text">{{ accountAddress }}</span><Icon name="chevron" />
        </button>
        <section v-if="openMenu === 'account'" id="account-panel" class="account-panel" aria-label="当前账户">
          <div class="account-address"><span>{{ accountAddress }}</span><button class="icon-button" type="button" aria-label="复制邮箱地址" title="复制邮箱地址" @click="copyAccountAddress"><Icon name="copy" /></button></div>
          <nav v-if="live" aria-label="邮箱管理" class="account-links">
            <button v-for="item in accountPages" :key="item.id" class="folder" type="button" @click="showPage(item.id)">
              <Icon :name="item.icon" />{{ item.label }}
            </button>
          </nav>
          <footer><button class="button" type="button" aria-label="退出登录" @click="signOut"><Icon name="logout" />退出</button></footer>
        </section>
      </div>
    </header>

    <button v-if="drawer" class="drawer-backdrop" type="button" aria-label="关闭文件夹菜单" @click="closeDrawer(true)"></button>
    <aside id="folder-nav" class="sidebar" :class="{ open: drawer }">
      <button class="button primary compose-entry" type="button" @click="closeDrawer(); compose()"><Icon name="file" /> 写信</button>
      <div v-if="isCompose && !inMeeting" class="current-draft"><Icon name="file" /><strong>{{ draft.subject || '草稿' }}</strong><button type="button" aria-label="关闭当前草稿" @click="closeMessage"><Icon name="close" /></button></div>
      <nav aria-label="邮件文件夹">
        <template v-for="folder in navigationFolders" :key="folder.id">
        <button type="button" class="folder" :class="{ active: !inMeeting && !isCompose && !isSearch && route.folder === folder.id }" :aria-current="!inMeeting && !isCompose && !isSearch && route.folder === folder.id ? 'page' : undefined" @click="changeFolder(folder.id)">
          <Icon :name="folder.icon" /><span>{{ folder.name }}</span><span v-if="live ? folder.unreadCount : unread && folder.id === 'inbox'" class="folder-count">{{ live ? folder.unreadCount : unread }}</span>
        </button>
        </template>
      </nav>
      <div v-if="live" class="meeting-link">
        <a class="folder" :class="{ active: inMeeting }" :aria-current="inMeeting ? 'page' : undefined" href="/meetings/new" @click.exact.prevent="showPage('meeting')"><Icon name="calendar" />会议</a>
      </div>
    </aside>

    <dialog v-if="live" ref="recoveryDialog" class="mail-confirm local-drafts" aria-label="恢复本机草稿">
      <h2>恢复本机草稿</h2>
      <p>请选择需要恢复的版本。请先确认其他窗口已停止编辑。</p>
      <article v-for="row in recoverable" :key="row.editor">
        <button class="text-button" :disabled="liveWriting" @click="recovery.recover(row)">
          {{ row.contents.subject || '无主题' }} · {{ new Date(row.updated).toLocaleString() }}
        </button>
        <button class="button subtle" @click="recovery.recover(row, true)">删除</button>
      </article>
      <footer><button class="button" @click="recoveryDialog.close()">关闭</button></footer>
    </dialog>
    <dialog ref="purgeDialog" class="mail-confirm" aria-label="彻底删除邮件">
      <h2>彻底删除 {{ purgeTargets.length }} 封邮件？</h2>
      <p>删除后无法在邮箱中恢复。</p>
      <footer>
        <button type="button" class="button subtle" autofocus @click="purgeDialog.close()">取消</button>
        <button type="button" class="button primary danger" @click="confirmPurge">确认彻底删除</button>
      </footer>
    </dialog>
    <MessageMenu v-if="messageMenu" v-bind="messageMenu" @close="closeMessageMenu" @apply="applyMessageMenu" />
    <Overlay v-if="live" />
    <MeetingPage v-if="inMeeting" :mailbox="mailbox" @back="leavePage" />
    <main v-show="!inMeeting" class="main" :class="{ 'split-mail': !isCompose, 'has-reader': (selected || readerPending) && !isCompose, 'resizing-mail': splitPointer !== null }" :style="{ '--mail-list-share': listWidth + 'fr', '--mail-preview-share': (100 - listWidth) + 'fr' }" @click.self="openMenu = ''">
      <section v-if="!isCompose" id="mail-list-pane" class="list-pane" :aria-label="title">
        <div class="list-toolbar">
          <input class="mail-check" type="checkbox" aria-label="选择全部邮件" :checked="allChecked" :indeterminate.prop="checkedMessages.length > 0 && !allChecked" :disabled="!visible.length" @change="toggleAll" />
          <h1>{{ title }}</h1>
          <div v-if="(!isSearch || filter === 'unread') && (live ? activeFolder?.icon === 'inbox' : route.folder === 'inbox')" class="menu-anchor">
            <button class="icon-button filter-trigger" type="button" aria-label="筛选邮件" :aria-expanded="openMenu === 'filter'" :class="{ 'filter-active': filter === 'unread' }" @click="toggleMenu('filter')"><Icon name="filter" /></button>
            <div v-if="openMenu === 'filter'" class="popup-menu">
              <button type="button" :aria-pressed="filter === 'all'" @click="changeFilter('all')">全部</button>
              <button type="button" :aria-pressed="filter === 'unread'" @click="changeFilter('unread')">未读</button>
            </div>
          </div>
          <div class="batch-tools" :class="{ 'has-checked': checkedMessages.length }">
            <button v-if="(live ? activeFolder?.icon !== 'trash' : route.folder !== 'trash')" class="button subtle" type="button" :disabled="!checkedMessages.length" @click="updateBatch('trash')"><Icon name="trash" /> 删除</button>
            <button v-else class="button subtle" type="button" :disabled="!checkedMessages.length" @click="updateBatch('restore')"><Icon name="restore" /> 恢复</button>
            <button class="button subtle" type="button" :disabled="!checkedMessages.length" @click="updateBatch('forward')"><Icon name="forward" /> 转发</button>
            <div class="menu-anchor">
              <button class="button subtle" type="button" :disabled="!checkedMessages.length" :aria-expanded="openMenu === 'batch'" @click="toggleMenu('batch')"><Icon name="more" /> 更多</button>
              <div v-if="openMenu === 'batch' && checkedMessages.length" class="popup-menu">
                <button type="button" @click="updateBatch('read')">标为已读</button>
                <button type="button" @click="updateBatch('star')">添加星标</button>
              </div>
            </div>
          </div>
          <span class="result-count">{{ checkedMessages.length ? `已选 ${checkedMessages.length} 封` : `共 ${visible.length} 封` }}</span>
          <button class="button primary mobile-compose" type="button" aria-label="写信" @click="compose()"><Icon name="plus" /> <span>写信</span></button>
        </div>
        <p v-if="isSearch" class="search-term">{{ route.query }}</p>
        <div ref="list" class="list-scroll">
          <p v-if="liveError && !readerPending" class="gateway-status" role="alert">{{ liveError }} <button class="button subtle" type="button" @click="loadMailbox">重试</button></p>
          <p v-else-if="liveBusy && !route.id" class="gateway-status" role="status">正在加载…</p>
          <MailList v-if="(!liveError || readerPending) && (!liveBusy || route.id)" :groups="groups" :selected="route.id" :checked="checked" @open="openMessage" @check="toggleCheck" @menu="openMessageMenu" @star="toggleStar" />
        </div>
        <div v-if="live && route.folder !== 'starred' && (mailbox.firstUrl || mailbox.nextUrl)" class="gateway-pages">
          <button v-if="mailbox.firstUrl" class="button subtle" type="button" :disabled="liveBusy" @click="goLive(mailbox.firstUrl)">第一页</button>
          <button v-if="mailbox.nextUrl" class="button subtle" type="button" :disabled="liveBusy" @click="goLive(mailbox.nextUrl)">下一页</button>
        </div>
      </section>

      <div v-if="!isCompose" class="mail-splitter" role="separator" tabindex="0" aria-label="调整邮件列表宽度" aria-orientation="vertical" aria-controls="mail-list-pane" :aria-valuemin="minListWidth" :aria-valuemax="maxListWidth" :aria-valuenow="Math.round(listWidth)" @pointerdown="startSplit" @pointermove="moveSplit" @pointerup="stopSplit" @pointercancel="stopSplit" @lostpointercapture="stopSplit" @keydown="adjustSplit"></div>

      <section v-if="readerPending && !isCompose" class="reader" aria-label="阅读邮件">
        <div class="reader-tools">
          <button class="button subtle reader-back" type="button" aria-label="返回列表" @click="closeMessage"><Icon name="back" /><span>返回</span></button>
        </div>
        <div v-if="liveBusy" class="reader-placeholder" role="status">
          <span class="reader-spinner" aria-hidden="true"></span>
          <p>正在加载邮件...</p>
        </div>
        <div v-else class="reader-placeholder">
          <p role="alert">{{ liveError }}</p>
          <button class="button subtle" type="button" @click="loadMailbox">重试</button>
        </div>
      </section>

      <section v-else-if="!selected && !isCompose" class="reader reader-empty" aria-label="邮件预览">
        <div class="reader-tools">
          <div class="reader-actions">
            <button v-for="[icon, label] in [['trash', '删除'], ['reply', '回复'], ['forward', '转发']]" :key="icon" class="button subtle" type="button" disabled><Icon :name="icon" />{{ label }}</button>
          </div>
        </div>
        <div class="reader-placeholder"><Icon name="mail" /><p>未选中任何邮件</p></div>
      </section>

      <section v-if="selected && !isCompose" :key="selected.id" ref="reader" class="reader" tabindex="-1" aria-label="阅读邮件">
        <div class="reader-tools">
          <button class="button subtle reader-back" type="button" aria-label="返回列表" title="返回列表" @click="closeMessage"><Icon name="back" /><span>返回</span></button>
          <div class="reader-actions">
            <button v-if="selected.folder !== 'trash'" class="button subtle" type="button" aria-label="删除" @click="moveMessage(selected, 'trash')"><Icon name="trash" /> <span>删除</span></button>
            <button v-else class="button subtle" type="button" @click="moveMessage(selected, 'restore')"><Icon name="restore" /> 恢复</button>
            <button v-if="selected.folder !== 'trash'" class="button subtle" type="button" aria-label="回复" @click="compose(selected, 'reply')"><Icon name="reply" /> <span>回复</span></button>
            <button v-if="selected.folder !== 'trash'" class="button subtle reader-wide-action reader-reply-all" type="button" aria-label="回复全部" @click="compose(selected, 'replyAll')"><Icon name="replyAll" /> <span>回复全部</span></button>
            <button v-if="selected.folder !== 'trash'" class="button subtle" type="button" aria-label="转发" @click="compose(selected, 'forward')"><Icon name="forward" /> <span>转发</span></button>
            <button v-if="!['trash', 'spam'].includes(selected.folder)" class="button subtle reader-wide-action" type="button" aria-label="移到垃圾箱" @click="moveMessage(selected, 'spam')"><Icon name="warning" /> <span>移到垃圾箱</span></button>
            <button v-if="selected.folder === 'spam'" class="button subtle reader-wide-action" type="button" @click="moveMessage(selected, 'restore')"><Icon name="restore" /> <span>移出垃圾箱</span></button>
            <button class="button subtle reader-wide-action" type="button" aria-label="全部已读" @click="markListRead"><Icon name="read" /> <span>全部已读</span></button>
            <div class="menu-anchor">
              <button class="button subtle" type="button" aria-label="更多邮件操作" :aria-expanded="openMenu === 'reader'" @click="toggleMenu('reader')"><Icon name="more" /> <span>更多</span></button>
              <div v-if="openMenu === 'reader'" class="popup-menu reader-menu">
                <button v-if="selected.folder !== 'trash'" class="reader-overflow-action reader-overflow-reply-all" type="button" @click="compose(selected, 'replyAll')">回复全部</button>
                <button v-if="!['trash', 'spam'].includes(selected.folder)" class="reader-overflow-action" type="button" @click="moveMessage(selected, 'spam')">移到垃圾箱</button>
                <button v-if="selected.folder === 'spam'" class="reader-overflow-action" type="button" @click="moveMessage(selected, 'restore')">移出垃圾箱</button>
                <button class="reader-overflow-action" type="button" @click="markListRead">全部已读</button>
                <button class="reader-overflow-utility" type="button" @click="openMenu = ''; copyLetter(selected)">复制邮件</button>
                <button class="reader-overflow-utility" type="button" @click="openMenu = ''; printLetter()">打印邮件</button>
                <button type="button" @click="openRawMessage(selected)">查看原文</button>
                <button type="button" @click="markUnread(selected)">标为未读</button>
                <button type="button" @click="openMessageMenu(selected, $event, true)">标色</button>
                <button type="button" @click="toggleStar(selected); openMenu = ''">{{ selected.starred ? '取消星标' : '添加星标' }}</button>
              </div>
            </div>
          </div>
          <div class="reader-pagination" aria-label="邮件导航">
            <button class="button" type="button" :disabled="!previousLetter" aria-label="上一封" @click="selectAdjacent(previousLetter)"><Icon class="up-chevron" name="chevron" /><span>上一封</span></button>
            <button class="button" type="button" :disabled="!nextLetter" aria-label="下一封" @click="selectAdjacent(nextLetter)"><Icon name="chevron" /><span>下一封</span></button>
          </div>
        </div>
        <article class="letter">
          <div class="letter-subject"><h2>{{ selected.subject || '无主题' }}</h2><button class="icon-button" :class="{ 'starred-action': selected.starred && !selected.flagColor }" :aria-pressed="selected.starred" :aria-label="selected.starred ? '取消星标' : '添加星标'" type="button" @click="toggleStar(selected)" @contextmenu.prevent="openMessageMenu(selected, $event, true)"
            :title="selected.flagColor ? flagName(selected.flagColor) + ' · 右键换色' : (selected.starred ? '取消星标' : '添加星标') + ' · 右键标色'">
            <MailFlag v-if="selected.starred && selected.flagColor" :color="selected.flagColor" /><Icon v-else name="star" /></button></div>
          <div class="letter-envelope">
            <span class="avatar" :class="selected.tone" aria-hidden="true">{{ selected.sender.slice(0, 1) }}</span>
            <div class="letter-sender">
              <strong>{{ selected.sender }}</strong> <span class="letter-address">&lt;{{ selected.from }}&gt;</span>
              <p>收件人 <span>{{ selected.to === accountAddress ? '我' : '' }}</span> &lt;{{ selected.to || '—' }}&gt;</p>
              <div v-if="readerAttachments.length" class="letter-header-attachments"><span>附件</span><button v-for="(file, index) in readerAttachments" :key="file.id ?? index" class="text-button" type="button" @click="revealAttachments"><Icon name="clip" />{{ file.name }}</button></div>
            </div>
            <div class="letter-utilities">
              <div class="letter-utility-actions">
                <button class="icon-button" type="button" aria-label="复制邮件" title="复制邮件" @click="copyLetter(selected)"><Icon name="copy" /></button>
                <button class="icon-button" type="button" aria-label="打印邮件" title="打印邮件" @click="printLetter"><Icon name="print" /></button>
                <div class="menu-anchor">
                  <button class="button letter-more" type="button" :aria-expanded="openMenu === 'headers'" @click="toggleMenu('headers')"><Icon name="more" />更多操作</button>
                  <div v-if="openMenu === 'headers'" class="popup-menu reader-menu">
                    <button type="button" @click="openRawMessage(selected)">查看原文</button>
                    <button type="button" @click="markUnread(selected)">标为未读</button>
                    <button type="button" @click="openMessageMenu(selected, $event, true)">标色</button>
                <button type="button" @click="toggleStar(selected); openMenu = ''">{{ selected.starred ? '取消星标' : '添加星标' }}</button>
                  </div>
                </div>
              </div>
              <div class="letter-date"><time>{{ selected.date || selected.group }} {{ selected.time }}</time><button class="text-button" type="button" :aria-expanded="showHeaders" aria-controls="letter-headers" @click="showHeaders = !showHeaders">{{ showHeaders ? '收起详情' : '详细信息' }}</button></div>
            </div>
            <div v-if="live && selected.mailboxAddress === accountAddress" class="reader-move">
              <button type="button" class="text-button" @click="moveToFolder('archive')">归档</button>
              <select aria-label="移动到" @change="moveToFolder('move', $event.target.value)">
                <option value="" disabled selected>移动到…</option>
                <option v-for="item in mailbox.folders" :key="item.id" :value="item.id">{{ item.name }}</option>
              </select>
            </div>
            <dl v-if="showHeaders" id="letter-headers" class="letter-headers">
              <div><dt>发件人</dt><dd>{{ selected.sender }} &lt;{{ selected.from }}&gt;</dd></div>
              <div><dt>收件人</dt><dd>{{ selected.to || '—' }}</dd></div>
              <div v-if="selected.cc"><dt>抄送</dt><dd>{{ selected.cc }}</dd></div>
              <div><dt>时间</dt><dd>{{ selected.date || selected.group }} {{ selected.time }}</dd></div>
              <div><dt>主题</dt><dd>{{ selected.subject || '无主题' }}</dd></div>
            </dl>
          </div>
          <Cards v-if="live" />
          <ReaderContent :message="selected" :files="readerAttachments" :gateway="live" @compose="({ kind, body }) => compose(selected, kind, body)" @send-reply="(reply, finished) => sendQuickReply(selected, reply, finished)" />
        </article>
      </section>

      <section v-if="isCompose" class="compose-pane" :class="{ 'compose-expanded': composeExpanded }" aria-label="写邮件">
        <form class="compose-form" :inert="sending" @submit.prevent>
          <div class="compose-actions">
            <h1 class="sr-only">写邮件</h1>
            <button v-if="!showComposePreview" class="button primary compose-send" type="button" :title="live ? undefined : '模拟发送'" :disabled="liveWriting" @click="commitCompose('sent')"><svg viewBox="0 0 20 20" fill="currentColor" aria-hidden="true"><path d="m9.545 2.634-6.17 13.662a.5.5 0 0 0 .526.7l5.21-.744.891-7.127.891 7.128 5.207.743a.5.5 0 0 0 .526-.7l-6.17-13.662a.5.5 0 0 0-.91 0"/></svg>{{ draft.sendAt ? '确认定时发送' : '发送' }}</button>
            <button class="button subtle" type="button" @click="toggleComposePreview"><Icon :name="showComposePreview ? 'back' : 'file'" />{{ showComposePreview ? '返回编辑' : '预览' }}</button>
            <template v-if="!showComposePreview">
              <label class="button subtle add-attachment compose-local-attachment"><Icon name="clip" />附件<input type="file" multiple aria-label="添加附件" @change="addAttachments" /></label>
              <template v-if="live">
                <button type="button" class="button subtle send-option" :aria-pressed="!!draft.sendAt" aria-label="定时发送" @click="openSchedule"><Icon name="calendar"/>{{ draft.sendAt ? new Date(draft.sendAt).toLocaleString([], {month:'numeric',day:'numeric',hour:'2-digit',minute:'2-digit'}) : '定时发送' }}</button>
                <button type="button" class="button subtle send-option urgent" :aria-pressed="!!draft.urgent" @click="draft.urgent = !draft.urgent"><Icon name="warning"/>紧急邮件</button>
                <button type="button" class="button subtle send-option" :aria-pressed="!!draft.receipt" @click="draft.receipt = !draft.receipt"><Icon name="read"/>需要回执</button>
                <dialog ref="scheduleDialog" class="mail-confirm" aria-label="定时发送">
                  <h2>定时发送</h2>
                  <label>发送时间（本地时间）<input v-model="sendTime" type="datetime-local" step="1" aria-label="发送时间"/></label>
                  <p v-if="!(Date.parse(sendTime) > Date.now())" role="alert">请选择未来的发送时间。</p>
                  <footer>
                    <button type="button" class="button subtle" @click="scheduleDialog.close()">取消</button>
                    <button v-if="draft.sendAt" type="button" class="text-button" @click="setSchedule(true)">取消定时</button>
                    <button type="button" class="button primary" :disabled="!(Date.parse(sendTime) > Date.now())" @click="setSchedule()">设置时间</button>
                  </footer>
                </dialog>
              </template>
              <div class="menu-anchor">
                <button class="button subtle" type="button" :aria-expanded="openMenu === 'compose-more'" @click="toggleMenu('compose-more')"><Icon name="more" />更多</button>
                <div v-if="openMenu === 'compose-more'" class="popup-menu">
                  <button type="button" :disabled="liveWriting" @click="commitCompose('drafts')">存草稿</button>
                  <label class="button add-attachment compose-compact-action">添加附件<input type="file" multiple aria-label="添加附件" @change="addAttachments" /></label>
                  <button class="compose-mobile-action" type="button" @click="openMenu = ''; composeExpanded = !composeExpanded">{{ composeExpanded ? '还原窗口' : '展开窗口' }}</button>
                </div>
              </div>
            </template>
            <div class="compose-window-actions">
              <button class="icon-button compose-expand-toggle" type="button" :aria-label="composeExpanded ? '还原窗口' : '展开窗口'" :title="composeExpanded ? '还原窗口' : '展开窗口'" @click="composeExpanded = !composeExpanded"><Icon name="copy" /></button>
              <button type="button" class="icon-button" aria-label="关闭写邮件" title="关闭" @click="closeMessage"><Icon name="close" /></button>
            </div>
          </div>
          <div class="compose-fields">
            <div class="recipient-field">
              <ComposeRecipients id="compose-to" ref="recipient" v-model="draft.to" v-model:pending="pending.to" label="收件人" required :readonly="showComposePreview" />
              <template v-if="!showComposePreview">
                <div class="recipient-tools">
                  <button class="text-button cc-toggle" type="button" aria-controls="compose-cc-input-field" :aria-expanded="showCc" @click="showCc = !showCc">抄送</button>
                  <button class="text-button cc-toggle" type="button" aria-controls="compose-bcc-input-field" :aria-expanded="showBcc" @click="showBcc = !showBcc">密送</button>
                  <button class="text-button cc-toggle" type="button" :aria-pressed="draft.separate" @click="draft.separate = !draft.separate">分别发送</button>
                </div>
              </template>
            </div>
            <ComposeRecipients v-show="showCc || (showComposePreview && draft.cc)" id="compose-cc-input" ref="ccRecipient" v-model="draft.cc" v-model:pending="pending.cc" label="抄送" :readonly="showComposePreview" />
            <ComposeRecipients v-show="showBcc || (showComposePreview && draft.bcc)" id="compose-bcc-input" ref="bccRecipient" v-model="draft.bcc" v-model:pending="pending.bcc" label="密送" :readonly="showComposePreview" />
            <label class="field"><span>主题</span><input v-model="draft.subject" aria-label="主题" :readonly="showComposePreview" /></label>
            <RichEditor ref="editor" :class="{ 'editor-with-attachments': draft.attachments.length }" :body="draft.body" :format="draft.bodyFormat" :preview="showComposePreview" @update="updateEditor" />
            <section v-if="draft.attachments.length" class="compose-attachments" aria-label="附件">
              <h2><Icon name="clip" />{{ draft.attachments.length }} 个附件</h2>
              <ul>
                <li v-for="(file, index) in draft.attachments" :key="file">
                  <span class="compose-file-icon" :data-type="attachmentType(file)" aria-hidden="true">
                    <template v-if="attachmentType(file) === 'word'">W</template>
                    <template v-else-if="attachmentType(file) === 'slides'">P</template>
                    <template v-else-if="attachmentType(file) === 'pdf'">PDF</template>
                    <Icon v-else :name="attachmentType(file) === 'image' ? 'image' : 'file'" />
                  </span>
                  <span class="compose-file-name">{{ file }} <small v-if="attachmentSize(file)">({{ attachmentSize(file) }})</small></span>
                  <button v-if="!showComposePreview" class="icon-button" type="button" :aria-label="`移除 ${file}`" @click="removeAttachment(index)"><Icon name="close" /></button>
                </li>
              </ul>
            </section>
          </div>
          <footer class="compose-identity">
            <span v-if="live" class="draft-status" role="status">
              <button v-if="conflict" type="button" class="text-button" @click="recovery.copy">草稿已变更，另存副本</button>
              <template v-else>{{ draftStatus }}</template>
            </span>发件人：<select v-if="sharedAddresses.length" aria-label="发件人地址" :value="draft.from || accountAddress" @change="draft.from = $event.target.value">
            <option v-for="address in [accountAddress, ...sharedAddresses]" :key="address" :value="address">{{ address }}</option>
          </select><strong v-else>{{ live ? accountAddress : '演示账户' }}</strong><template v-if="!live"> &lt;{{ accountAddress }}&gt;</template></footer>
        </form>
      </section>
    </main>
    <p class="notice" role="status" :class="{ visible: notice }">{{ notice }}</p>
  </div>
</template>
