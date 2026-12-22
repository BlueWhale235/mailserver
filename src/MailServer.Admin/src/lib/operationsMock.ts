import type { DeliveryAttempt, DeliveryJob } from '../views/delivery/types'
import { performanceData } from './performanceMock'

type Job = DeliveryJob & { traceId: string; internetMessageId: string }
interface RecordRow {
  messageId: string
  internetMessageId: string
  sender: string
  recipient: string
  updatedAt: string
  receivedAt: string
  authenticatedAccount?: string
  jobId?: string
  status?: DeliveryJob['status']
  attempts: number
  nextAttemptAt?: string
  lastError?: string
  recycled?: boolean
}

const startedAt = Date.now()
const ago = (minutes: number) => new Date(startedAt - minutes * 60_000).toISOString()
const local: RecordRow[] = Array.from({ length: 18 }, (_, i) => {
  const messageId = '9152801382400001' + String(i).padStart(2, '0')
  const receivedAt = ago(13 + i * 72)
  return {
    messageId, internetMessageId: messageId + '@mail.example.org', receivedAt, updatedAt: receivedAt,
    sender: ['purchasing', 'partners', 'finance', 'events'][i % 4] + '@example.org',
    recipient: ['support', 'sales', 'billing'][i % 3] + '@northwind.cn',
    attempts: 0, recycled: i % 6 === 4,
  }
})

// The dashboard, history table and recipient inspector all refer to the same
// successful deliveries, including the per-attempt durations for P95.
export function seedHistory(jobs: Job[], attempts: Record<string, DeliveryAttempt[]>) {
  const senders = ['billing@northwind.cn', 'support@northwind.cn', 'ops@acme-mail.com', 'security@northwind.cn']
  const destinations = ['example.org', 'example.net', 'example.com']
  let serial = 0
  for (const [bucket, volume] of [32, 19, 48, 81, 37, 59].entries()) {
    for (let i = 0; i < volume; i++) {
      const suffix = String(++serial).padStart(3, '0')
      const sender = senders[serial % senders.length]
      const domain = destinations[serial % destinations.length]
      const id = '925280138240000' + suffix
      const traceId = '915280138240002' + suffix
      const age = (5 - bucket) * 240 + 38 + 200 * i / volume
      const updatedAt = ago(age)
      jobs.push({
        id, traceId, sender, recipient: 'contact' + suffix + '@' + domain,
        internetMessageId: traceId + '@' + sender.split('@')[1], status: 'Delivered',
        attempts: 1, createdAt: ago(age + 0.2), updatedAt, nextAttemptAt: updatedAt,
      })
      attempts[id] = [{
        id: 'attempt-' + suffix, attemptNumber: 1, succeeded: true, permanentFailure: false,
        stage: 'SMTP', mxHost: 'mx.' + domain, remoteAddress: '203.0.113.' + (serial % 240 + 1),
        smtpStatusCode: '250', enhancedStatusCode: '2.0.0', tlsProtocol: 'TLS 1.3',
        durationMilliseconds: 190 + (serial * 79 % 1430), response: '250 2.0.0 Message accepted for delivery',
        createdAt: updatedAt,
      }]
    }
  }
}

export function previewTraffic(days: number, jobs: Job[], attempts: Record<string, DeliveryAttempt[]>) {
  const end = Date.now()
  const interval = (days === 7 ? 24 : 4) * 3600000
  const history = jobs.flatMap(job => attempts[job.id] ?? [])
  const durations = history.filter(row => row.succeeded).map(row => row.durationMilliseconds).sort((a, b) => a - b)
  const buckets = Array.from({ length: days === 7 ? 7 : 6 }, (_, index) => {
    const from = end - days * 86400000 + interval * index
    const to = from + interval
    const range = { from: new Date(from).toISOString(), to: new Date(to).toISOString() }
    if (days === 7 && index < 6) {
      // Older days are retained as aggregate samples only.
      const delivered = [185, 292, 231, 198, 325, 206][index]
      return { ...range, storedMessages: Math.round(delivered * 1.21), delivered, temporaryFailures: 4 + index, permanentFailures: 3 - index % 3 }
    }
    const inRange = (date: string) => Date.parse(date) >= from && Date.parse(date) < to
    const recent = history.filter(row => inRange(row.createdAt))
    return { ...range, storedMessages: jobs.filter(job => inRange(job.createdAt)).length + local.filter(row => inRange(row.receivedAt)).length,
      delivered: recent.filter(row => row.succeeded).length,
      temporaryFailures: recent.filter(row => !row.succeeded && !row.permanentFailure).length,
      permanentFailures: recent.filter(row => row.permanentFailure).length }
  })
  return { days, generatedAt: new Date(end).toISOString(), p95DeliveryMilliseconds: durations[Math.ceil(durations.length * .95) - 1] ?? null, buckets }
}

// Read the live demo queue so retries and deletions are reflected in the trace.
function entries(jobs: Job[]) {
  const outbound = jobs.map<RecordRow>(job => ({
    messageId: job.traceId, internetMessageId: job.internetMessageId, jobId: job.id, status: job.status,
    sender: job.sender, recipient: job.recipient, authenticatedAccount: job.sender, attempts: job.attempts,
    nextAttemptAt: ['Deferred', 'Pending'].includes(job.status) ? job.nextAttemptAt : undefined,
    lastError: job.lastError, updatedAt: job.updatedAt, receivedAt: job.createdAt,
  }))
  return [...outbound, ...local].sort((a, b) => Date.parse(b.updatedAt) - Date.parse(a.updatedAt))
}

function paged<T>(values: T[], query: URLSearchParams) {
  const page = Math.max(1, Number(query.get('page')) || 1)
  const pageSize = Math.max(1, Number(query.get('pageSize')) || 20)
  return { items: values.slice((page - 1) * pageSize, page * pageSize), totalCount: values.length, page, pageSize }
}

function withinPeriod(at: string, query: URLSearchParams) {
  return (!query.get('from') || Date.parse(at) >= Date.parse(query.get('from')!))
    && (!query.get('to') || Date.parse(at) <= Date.parse(query.get('to')!))
}

function matches(row: RecordRow, query: URLSearchParams) {
  const exact = (name: string, value?: string) => !query.get(name) || query.get(name) === value
  const contains = (name: string, value?: string) => !query.get(name) || value?.toLowerCase().includes(query.get(name)!.toLowerCase())
  const header = query.get('messageId')?.replace(/^message-id:\s*/i, '').replace(/[<>]/g, '')
  return exact('id', row.messageId) && exact('jobId', row.jobId) && exact('deliveryStatus', row.status)
    && (!header || row.internetMessageId === header)
    && contains('sender', row.sender) && contains('recipient', row.recipient) && contains('error', row.lastError)
    && contains('authenticatedAccount', row.authenticatedAccount) && exact('recycled', row.recycled?.toString())
    && withinPeriod(row.receivedAt, query)
}

function messageContent(row: RecordRow) {
  const subject = row.jobId ? 'MailServer preview delivery message' : 'Northwind · 客户服务请求'
  const headers = [
    'From: ' + row.sender, 'To: ' + row.recipient, 'Date: ' + new Date(row.receivedAt).toUTCString(),
    'Message-ID: <' + row.internetMessageId + '>', 'Subject: ' + subject, 'MIME-Version: 1.0',
    'Content-Type: text/plain; charset=utf-8',
  ].join('\r\n')
  const text = row.jobId ? 'This is a redacted preview message body.' : '你好，请确认本周的订单已完成入库。感谢协助！\r\n\r\n这是一封演示邮件。'
  return { headers, text, fromHeader: row.sender, subject, attachments: [], truncated: false }
}

function getRow(jobs: Job[], id: string | undefined) {
  const row = entries(jobs).find(item => item.messageId === id)
  if (!row) throw new Error('邮件记录不存在')
  return row
}

export function previewMessageDownload(jobs: Job[], id: string) {
  const { headers, text } = messageContent(getRow(jobs, id))
  return { blob: new Blob([headers, '\r\n\r\n', text], { type: 'message/rfc822' }), fileName: 'message-' + id + '.eml' }
}

export function previewOperations(url: URL, init: RequestInit, jobs: Job[], attempts: Record<string, DeliveryAttempt[]>) {
  const query = url.searchParams
  const path = url.pathname.slice('/operations/'.length)
  if (path.startsWith('performance/')) return performanceData(path.slice('performance/'.length), query, init, jobs)
  if ((init.method ?? 'GET').toUpperCase() !== 'GET') throw new Error('演示邮件只支持读取')
  if (path === 'deliveries') return paged(entries(jobs).filter(row => matches(row, query)), query)
  const [group, id, section, jobId, sub] = path.split('/')
  if (group !== 'messages') throw new Error('未找到运维记录')
  const row = getRow(jobs, id)
  if (!section) return { message: {
    id, internetMessageId: row.internetMessageId, envelopeFrom: row.sender, receivedAt: row.receivedAt,
    sourceType: 'SMTP', sourceIp: row.jobId ? '192.0.2.24' : '198.51.100.17', size: 4823,
    authenticatedAccountName: row.authenticatedAccount, mailboxCopies: row.jobId ? 0 : 1,
    recycledCopies: row.recycled ? 1 : 0, deliveryJobs: row.jobId ? 1 : 0, quarantinedCopies: 0,
  } }
  if (section === 'content') return messageContent(row)
  if (section === 'headers') return { headers: messageContent(row).headers }
  const history = (row.jobId ? attempts[row.jobId] ?? [] : []).map(item => ({
    ...item, remoteHost: item.mxHost || item.remoteAddress,
  }))
  if (section === 'recipient-tracking') return paged([{
    address: row.recipient, originalRecipient: true, quarantine: [],
    mailboxCopies: row.jobId ? [] : [{
      id: row.messageId, accountAddress: row.recipient, mailboxName: 'INBOX', uid: Number(row.messageId.slice(-5)),
      deletedAt: row.recycled ? row.updatedAt : undefined,
    }],
    deliveries: row.jobId ? [{
      id: row.jobId, status: row.status, attempts: row.attempts, lastError: row.lastError,
      nextAttemptAt: row.nextAttemptAt, latestAttempt: history.at(-1),
    }] : [],
  }], query)
  if (section === 'deliveries' && jobId && row.jobId === jobId && sub === 'attempts') return paged(history, query)
  throw new Error('未找到邮件的投递记录')
}
