// /api/v1/operations/performance. Snowflake identifiers are strings, including
// those nested in the operation detail and its related records.
export type RankingKind = 'operation' | 'stage' | 'sql'

export interface OperationRef {
  id: string
  traceId: string
  name: string
  module: string
  status: string
  startedAt: string
  attempt?: number | null
}

export interface Operation extends OperationRef {
  durationMilliseconds: number
  processingMilliseconds: number
  sqlMilliseconds: number
  sqlCount: number
  slow: boolean
  truncated: boolean
  messageId?: string | null
  deliveryJobId?: string | null
}

export interface OperationPage {
  items: Operation[]
  nextCursor: string | null
}

export interface Stage {
  id: string
  parentId?: string | null
  name: string
  category: string
  offsetMilliseconds: number
  durationMilliseconds: number
  selfMilliseconds: number
  status: string
  executionMilliseconds?: number | null
  sqlFingerprint?: string | null
  rows?: number | null
  errorType?: string | null
}

export interface SqlTemplate {
  fingerprint: string
  template: string
  provider?: string
}

export interface OperationDetail {
  operation: Operation & {
    processId?: string
    sourceTraceId?: string | null
    queueWaitMilliseconds?: number | null
    retryBackoffMilliseconds?: number | null
    clockAnomaly?: boolean
  }
  stages: Stage[]
  related: OperationRef[]
  sourceAvailable: boolean
  relatedTruncated: boolean
  unattributedMilliseconds?: number
  sql: SqlTemplate[]
}

export interface Ranking {
  module: string
  name: string
  count: number
  errors: number
  slow: number
  totalMilliseconds: number
  maximumMilliseconds?: number
  p50: number | null
  p95: number | null
  p99: number | null
}

export interface Collector {
  processId: string
  lastSeenAt?: string
  droppedOperations: number
  droppedAggregates: number
  truncatedOperations: number
  storageUnavailable: boolean
  bufferBytes: number
  budgetBytes: number
}

export interface PerformanceSummary {
  rankings: Ranking[]
  truncated: boolean
  sql: SqlTemplate[]
  processes: Collector[]
}

export interface PerformanceSettings {
  enabled: boolean
  sampleRate: number
  apiMilliseconds: number
  imapMilliseconds: number
  smtpMilliseconds: number
  deliveryMilliseconds: number
  stageMilliseconds: number
  sqlMilliseconds: number
  sqlTotalMilliseconds: number
  repeatedSqlCount: number
  detailDays: number
  aggregateDays: number
  detailBudgetBytes: number
  diagnosticUntil?: string | null
}
