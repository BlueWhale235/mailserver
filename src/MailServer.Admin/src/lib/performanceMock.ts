import type { DeliveryJob } from '../views/delivery/types'
import type { OperationDetail, PerformanceSettings, PerformanceSummary, Ranking, Stage } from './performance'

const profiles = [
  ['worker', 'delivery.attempt', 'delivery.load', 'delivery.connect', 2340],
  ['smtp', 'message.accept', 'routing.resolve-batch', 'mailbox.persist', 1360],
  ['imap', 'FETCH', 'mailbox.snapshot', 'mailbox.read', 910],
  ['api', 'GET /domains/search', 'cache.load', 'cache.populate', 620],
  ['smtp', 'DATA', 'mime.parse', 'storage.write', 1650],
  ['api', 'GET /operations/deliveries', 'cache.load', 'database.query', 830],
  ['worker', 'search.backfill', 'search.normalize', 'database.save-changes', 1080],
  ['imap', 'SELECT', 'mailbox.snapshot', 'mailbox.preferences', 850],
] as const
const templates = [
  'SELECT Id, MessageId, Attempts FROM DeliveryJobs WHERE Id = ?',
  'INSERT INTO Messages (Id, ReceivedAt, Size) VALUES (?, ?, ?)',
  'SELECT Uid, MessageId FROM MailboxMessages WHERE MailboxId = ? AND Uid >= ?',
  'SELECT Id, Name FROM Domains ORDER BY CreatedAt DESC LIMIT ?',
  'SELECT Id, Enabled FROM Domains WHERE Name = ?',
  'SELECT Id, Status FROM DeliveryJobs WHERE CreatedAt >= ? ORDER BY CreatedAt DESC LIMIT ?',
  'UPDATE Messages SET SearchText = ? WHERE Id = ?',
  'SELECT Id, UidValidity FROM Mailboxes WHERE Id = ?',
  'SELECT Id, Address FROM Accounts WHERE Id = ?',
].map((template, i) => ({ fingerprint: '6ae8450' + i + 'e937522c', template, provider: 'PostgreSQL' }))

let settings: PerformanceSettings = {
  enabled: true, sampleRate: .05, apiMilliseconds: 500, imapMilliseconds: 800, smtpMilliseconds: 1000,
  deliveryMilliseconds: 2000, stageMilliseconds: 300, sqlMilliseconds: 100, sqlTotalMilliseconds: 500,
  repeatedSqlCount: 10, detailDays: 7, aggregateDays: 30, detailBudgetBytes: 268435456, diagnosticUntil: null,
}

type Sample = Pick<OperationDetail, 'operation' | 'stages'> & { retained: boolean }
const trace = (index: number) => 'e09b5d7d47c64d72bf1403be' + index.toString(16).padStart(8, '0')
const failed = (status: string) => status === 'error' || status === 'timeout'
const round = (value: number) => Math.round(value * 100) / 100

// Seed once so applying a filter or paging never shifts timestamps or identifiers.
// Normal operations contribute to the histograms even when their details are not kept.
function seed(jobs: DeliveryJob[], now: number): Sample[] {
  const sent = jobs.filter(job => /^\d+$/.test(job.id) && job.traceId).reverse()
  const timeout = jobs.find(job => job.status === 'Processing' && job.traceId)
  return Array.from({ length: 7 * 480 }, (_, i) => {
    const slot = i % profiles.length
    const [module, name, first, second, base] = profiles[slot]
    const incoming = slot === 1, outgoing = slot === 0
    const pair = Math.floor(i / profiles.length)
    const job = outgoing || incoming ? (pair === 0 && timeout ? timeout : sent[pair]) : undefined
    const status = i % 47 === 0 ? 'timeout' : i % 31 === 0 ? 'error' : i % 61 === 0 ? 'rejected' : i % 83 === 0 ? 'cancelled' : 'ok'
    const long = i < 4 || i % 7 === 0 || failed(status)
    const processing = i === 0 ? 5001 : Math.round(base * (long ? .89 + i * 37 % 79 / 100 : .027 + i * 23 % 91 / 1000))
    const wait = slot === 4 || module === 'imap' ? 36 + i * 59 % 711 : 0
    const elapsed = processing + wait
    const pre = round(processing * .28), main = round(processing * .66)
    const stages: Stage[] = []
    function add(name: string, offset: number, length: number, extra: Partial<Stage> = {}) {
      const stage: Stage = { id: String(stages.length + 1), name, offsetMilliseconds: round(offset),
        durationMilliseconds: round(length), selfMilliseconds: round(length), category: 'processing', status: 'ok', ...extra }
      stages.push(stage)
      return stage.id
    }
    const start = round(processing * .02)
    const parent = add(first, start, pre)
    add('database.open', start + pre * .02, pre * .1, { parentId: parent })
    const db = add('database.query', start + pre * .15, pre * .8, { parentId: parent })
    const sql1 = round(pre * .38), sql2 = round(pre * .17)
    add('SQL', start + pre * .18, pre * .46, { parentId: db, category: 'sql', executionMilliseconds: sql1,
      sqlFingerprint: templates[slot].fingerprint, rows: 1 + i % 38 })
    add('SQL', start + pre * .68, pre * .23, { parentId: db, category: 'sql', executionMilliseconds: sql2,
      sqlFingerprint: templates[8].fingerprint, rows: 1 })
    if (wait) add(module === 'imap' ? 'imap.response' : 'smtp.upload', start + pre, wait, { category: 'wait' })
    add(second, start + pre + wait, main, { status,
      errorType: status === 'timeout' ? 'TimeoutException' : status === 'error' ? 'IOException' : undefined })
    for (const stage of stages) {
      for (const child of stages) {
        if (child.parentId === stage.id) stage.selfMilliseconds = round(stage.selfMilliseconds - child.durationMilliseconds)
      }
    }
    const slow = main >= 300 || sql1 >= 100
    return {
      retained: slow || failed(status) || i % 19 === 0,
      operation: {
        id: String(935280138240080000n - BigInt(i)), name, module, status,
        startedAt: new Date(now - (1 + i * 3) * 60_000).toISOString(),
        traceId: trace(i), sourceTraceId: outgoing ? trace(i + 1) : undefined,
        processId: module === 'worker' ? 'worker-02' : 'mail-01',
        durationMilliseconds: elapsed, processingMilliseconds: processing, sqlCount: 2, sqlMilliseconds: round(sql1 + sql2),
        messageId: job?.traceId, deliveryJobId: outgoing && job && /^\d+$/.test(job.id) ? job.id : undefined,
        attempt: outgoing ? 1 + (pair % 3) : undefined, queueWaitMilliseconds: outgoing ? 183 + (i * 137) % 5000 : undefined,
        retryBackoffMilliseconds: outgoing && pair % 3 ? 60000 * (pair % 3) : undefined,
        slow, truncated: false,
      },
      stages,
    }
  })
}

function summarize(rows: Sample[], kind: string): PerformanceSummary {
  const groups = new Map<string, { rank: Ranking; values: number[] }>()
  function observe(module: string, name: string, status: string, value: number, slow: boolean) {
    const key = module + '/' + name
    if (!groups.has(key)) groups.set(key, {
      rank: { module, name, count: 0, errors: 0, slow: 0, totalMilliseconds: 0, p50: null, p95: null, p99: null },
      values: [],
    })
    const { rank, values } = groups.get(key)!
    rank.count++
    rank.errors += Number(failed(status))
    rank.slow += Number(slow)
    rank.totalMilliseconds += value
    values.push(value)
  }
  for (const { operation: op, stages } of rows) {
    if (kind === 'operation') observe(op.module, op.name, op.status, op.processingMilliseconds, op.slow)
    else for (const stage of stages) {
      if (kind === 'sql' && stage.sqlFingerprint && stage.executionMilliseconds != null) {
        observe(op.module, stage.sqlFingerprint, stage.status, stage.executionMilliseconds, stage.executionMilliseconds >= 100)
      } else if (kind === 'stage' && !stage.sqlFingerprint) {
        observe(op.module, stage.name, stage.status, stage.durationMilliseconds,
          stage.category === 'processing' && stage.durationMilliseconds >= 300)
      }
    }
  }
  const rankings = [...groups.values()].map(({ rank, values }) => {
    values.sort((a, b) => a - b)
    const percentile = (p: number) => 2 ** Math.ceil(Math.log2(Math.max(1, values[Math.ceil(p * values.length) - 1])))
    return { ...rank, maximumMilliseconds: values.at(-1), p50: percentile(.5), p95: percentile(.95), p99: percentile(.99) }
  }).sort((a, b) => b.totalMilliseconds - a.totalMilliseconds).slice(0, 100)
  return {
    rankings, truncated: false, sql: templates.filter(t => rankings.some(r => r.name === t.fingerprint)),
    processes: ['mail-01', 'worker-02'].map((processId, i) => ({
      processId, lastSeenAt: new Date(Date.now() - (i + 1) * 2000).toISOString(), droppedOperations: 0, droppedAggregates: 0,
      truncatedOperations: 0, storageUnavailable: false, bufferBytes: i ? 830464 : 1753408, budgetBytes: 8388608,
    })),
  }
}

let samples: Sample[] | undefined
export function performanceData(path: string, query: URLSearchParams, init: RequestInit, jobs: DeliveryJob[]) {
  const method = (init.method ?? 'GET').toUpperCase()
  if (path === 'settings' && method === 'PUT') {
    settings = { ...settings, ...JSON.parse(String(init.body)), diagnosticUntil: settings.diagnosticUntil }
  }
  if (path === 'diagnostic' && method === 'POST') {
    settings.diagnosticUntil = JSON.parse(String(init.body)).enabled ? new Date(Date.now() + 900_000).toISOString() : null
  }
  if (path === 'settings' || path === 'diagnostic') return { ...settings }
  samples ??= seed(jobs, Date.now())
  const end = Date.parse(query.get('to') || new Date().toISOString())
  const start = Date.parse(query.get('from') || new Date(end - 86_400_000).toISOString())
  if (path === 'operations' || path === 'summary') {
    const rows = samples.filter(row => {
      const at = Date.parse(row.operation.startedAt)
      const instant = path === 'summary' ? Math.floor(at / 60_000) * 60_000 : at
      return instant >= start && instant < end
    })
    if (path === 'summary') return summarize(rows, query.get('kind') || 'operation')
    const matches = (key: string, value?: string | null) => !query.get(key) || query.get(key) === value
    const traceId = query.get('traceId')
    const filtered = rows.filter(({ operation: op, retained }) => retained
      && matches('module', op.module) && matches('operation', op.name) && matches('status', op.status)
      && matches('deliveryJobId', op.deliveryJobId) && matches('messageId', op.messageId)
      && (!traceId || traceId === op.traceId || traceId === op.sourceTraceId)
      && (query.get('slowOnly') !== 'true' || op.slow)
      && op.processingMilliseconds >= Number(query.get('minimumMilliseconds') || 0))
    const offset = Number(query.get('cursor') || 0)
    const items = filtered.slice(offset, offset + 50).map(row => row.operation)
    return { items, nextCursor: offset + 50 < filtered.length ? String(offset + 50) : null }
  }
  const sample = samples.find(row => row.retained && 'operations/' + row.operation.id === path)
  if (!sample) throw new Error('找不到对应的性能记录')
  const { operation, stages } = sample
  const related = samples.filter(row => row.retained).map(row => row.operation).filter(op => op.id !== operation.id &&
    (op.traceId === operation.sourceTraceId || op.sourceTraceId === operation.traceId || (!!op.messageId && op.messageId === operation.messageId)))
    .sort((a, b) => a.startedAt.localeCompare(b.startedAt))
  return {
    operation, stages, sql: templates.filter(t => stages.some(s => s.sqlFingerprint === t.fingerprint)), related,
    sourceAvailable: related.some(row => row.traceId === operation.sourceTraceId), relatedTruncated: false,
    unattributedMilliseconds: round(operation.durationMilliseconds - stages.reduce((sum, s) => sum + (s.parentId ? 0 : s.durationMilliseconds), 0)),
  } satisfies OperationDetail
}
