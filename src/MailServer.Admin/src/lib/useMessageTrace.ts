import { onScopeDispose, ref, type Ref } from 'vue'
import { api, apiDownload } from './api'
import type { DeliveryStatus } from '../views/delivery/types'

interface MailRow {
  id: string; internetMessageId?: string; envelopeFrom: string; receivedAt: string; size: number
  sourceType?: string; authenticatedAccountName?: string; sourceIp?: string
  mailboxCopies: number; recycledCopies: number; deliveryJobs: number; quarantinedCopies: number
}
interface Copy { id: string; accountAddress: string; mailboxName: string; uid: number; deletedAt?: string }
interface Detail { message: MailRow }
interface Content { fromHeader: string; subject: string; headers: string; text: string; truncated: boolean; attachments: string[] }
interface Delivery {
  id: string; status: DeliveryStatus; attempts: number; lastError?: string; nextAttemptAt?: string
  originRuleId?: string; latestAttempt?: Attempt; bouncePending?: boolean | null
}
interface Attempt { attemptNumber: number; succeeded: boolean; permanentFailure?: boolean; remoteHost?: string; smtpStatusCode?: string; response?: string; createdAt: string }
interface RecipientTracking {
  address: string; originalRecipient: boolean; quarantine: string[]; mailboxCopies: Copy[]; deliveries: Delivery[]
}
interface TrackingPage { items: RecipientTracking[]; totalCount: number; page: number; pageSize: number }

const quarantineStates: Record<string, string> = { PendingReview: '隔离待审核', Released: '隔离已放行', Deleted: '隔离已删除' }

// V1 dialog and V2 inspector share the tracking endpoints, paging, content
// permission checks and request ordering. Opening a trace never fetches a body.
export function useMessageTrace(canContent: Readonly<Ref<boolean>>) {
  const selectedMessage = ref('')
  const detail = ref<Detail | null>(null)
  const detailLoading = ref(false)
  const content = ref<Content | null>(null)
  const headers = ref<{ headers: string } | null>(null)
  const headersLoading = ref(false)
  const tracking = ref<TrackingPage | null>(null)
  const trackingLoading = ref(false)
  const trackingError = ref('')
  const attempts = ref<Attempt[]>([])
  const attemptTotal = ref(0)
  const attemptPage = ref(1)
  const selectedJob = ref('')
  const attemptsLoading = ref(false)
  const attemptsError = ref('')
  const detailError = ref('')
  let detailRequest = 0
  let attemptsRequest = 0
  const contentLoading = ref(false)
  const downloadBusy = ref(false)
  onScopeDispose(() => { ++detailRequest; ++attemptsRequest })

  function resetAttempts() {
    attemptsRequest++
    selectedJob.value = ''
    attempts.value = []
    attemptTotal.value = 0
    attemptPage.value = 1
    attemptsLoading.value = false
    attemptsError.value = ''
  }
  async function loadTracking(nextPage = 1) {
    if (!detail.value || trackingLoading.value) return
    const id = detail.value.message.id
    const request = detailRequest
    trackingLoading.value = true
    trackingError.value = ''
    resetAttempts()
    try {
      const result = await api<TrackingPage>(`/operations/messages/${id}/recipient-tracking?page=${nextPage}&pageSize=25`)
      if (request === detailRequest) tracking.value = result
    } catch (e) {
      if (request === detailRequest) trackingError.value = e instanceof Error ? e.message : '收件人投递记录不可用'
    } finally {
      if (request === detailRequest) trackingLoading.value = false
    }
  }
  async function openDetail(id: string) {
    const request = ++detailRequest
    selectedMessage.value = id
    detail.value = null; content.value = null; detailError.value = ''; detailLoading.value = true
    headers.value = null; headersLoading.value = false
    contentLoading.value = false; downloadBusy.value = false
    tracking.value = null; trackingLoading.value = false; trackingError.value = ''
    resetAttempts()
    try {
      const result = await api<Detail>(`/operations/messages/${id}`)
      if (request !== detailRequest) return
      detail.value = result
      void loadTracking()
    } catch (e) {
      if (request === detailRequest) detailError.value = e instanceof Error ? e.message : '无法加载邮件详情'
    } finally {
      if (request === detailRequest) detailLoading.value = false
    }
  }
  async function showAttempts(jobId: string, nextPage = 1) {
    if (!detail.value) return
    const id = detail.value.message.id
    const request = ++attemptsRequest
    selectedJob.value = jobId
    attempts.value = []
    attemptTotal.value = 0
    attemptsLoading.value = true
    attemptsError.value = ''
    try {
      const result = await api<{ items: Attempt[]; totalCount: number }>(`/operations/messages/${id}/deliveries/${jobId}/attempts?page=${nextPage}&pageSize=50`)
      if (request === attemptsRequest) {
        attempts.value = result.items; attemptTotal.value = result.totalCount; attemptPage.value = nextPage
      }
    } catch (e) {
      if (request === attemptsRequest) attemptsError.value = e instanceof Error ? e.message : '投递尝试记录不可用'
    } finally {
      if (request === attemptsRequest) attemptsLoading.value = false
    }
  }
  async function preview() {
    if (!detail.value || !canContent.value || contentLoading.value) return
    contentLoading.value = true
    const request = detailRequest
    detailError.value = ''
    try {
      const result = await api<Content>(`/operations/messages/${detail.value.message.id}/content`)
      if (request === detailRequest) content.value = result
    } catch (e) {
      if (request === detailRequest) detailError.value = e instanceof Error ? e.message : '原文不可用'
    } finally { if (request === detailRequest) contentLoading.value = false }
  }
  async function previewHeaders() {
    if (!detail.value || !canContent.value || headersLoading.value) return
    const request = detailRequest
    headersLoading.value = true
    detailError.value = ''
    try {
      const result = await api<{ headers: string }>(`/operations/messages/${detail.value.message.id}/headers`)
      if (request === detailRequest) headers.value = result
    } catch (e) {
      if (request === detailRequest) detailError.value = e instanceof Error ? e.message : '邮件头不可用'
    } finally {
      if (request === detailRequest) headersLoading.value = false
    }
  }
  async function downloadRaw() {
    if (!detail.value || !canContent.value || downloadBusy.value) return
    const request = detailRequest
    downloadBusy.value = true
    detailError.value = ''
    try {
      const file = await apiDownload(`/operations/messages/${detail.value.message.id}/raw`)
      if (request !== detailRequest || !canContent.value) return
      const url = URL.createObjectURL(file.blob)
      const link = document.createElement('a'); link.href = url; link.download = file.fileName; link.click()
      globalThis.setTimeout(() => URL.revokeObjectURL(url), 30_000)
    } catch (e) {
      if (request === detailRequest) detailError.value = e instanceof Error ? e.message : '原文不可用'
    } finally { if (request === detailRequest) downloadBusy.value = false }
  }
  function toggleDetail(open: boolean) {
    if (open) return
    detailRequest++
    selectedMessage.value = ''
    detail.value = null
    content.value = null; headers.value = null; tracking.value = null
    resetAttempts()
  }

  return {
    selectedMessage, detail, detailLoading, content, headers, headersLoading, tracking, trackingLoading, trackingError,
    attempts, attemptTotal, attemptPage, selectedJob, attemptsLoading, attemptsError, detailError, quarantineStates,
    resetAttempts, loadTracking, openDetail, showAttempts, preview, previewHeaders, downloadRaw, toggleDetail,
    contentLoading, downloadBusy,
  }
}
