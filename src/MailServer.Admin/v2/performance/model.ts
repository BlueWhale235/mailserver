import type { Operation, Ranking, RankingKind, Stage, PerformanceSettings } from '../../src/lib/performance'
import { count } from '../lib/format'

export const endpoint = '/operations/performance'
export const rankingKinds = [
  { kind: 'operation', name: '操作', unit: '处理耗时' },
  { kind: 'stage', name: '阶段', unit: '阶段耗时' },
  { kind: 'sql', name: 'SQL', unit: '执行耗时' },
] as const
export const day = 86_400_000
export const presets = [
  { hours: 1, label: '1 小时' }, { hours: 6, label: '6 小时' },
  { hours: 24, label: '24 小时' }, { hours: 168, label: '7 天' },
]
export interface Range { from: string; to: string }

export function recent(hours: number, now = Date.now()): Range {
  return { from: new Date(now - hours * 3_600_000).toISOString(), to: new Date(now).toISOString() }
}

export function localInput(instant: string) {
  const date = new Date(instant)
  return new Date(date.getTime() - date.getTimezoneOffset() * 60_000).toISOString().slice(0, 16)
}

export function rangeError(range: Range) {
  const length = Date.parse(range.to) - Date.parse(range.from)
  if (!Number.isFinite(length)) return '请填写开始和结束时间。'
  if (length <= 0) return '结束时间需要晚于开始时间。'
  if (length > 90 * day) return '操作明细最多查询 90 天，请缩短时间范围。'
  return ''
}

export function canSummarize(range: Range) {
  return !rangeError(range) && Date.parse(range.to) - Date.parse(range.from) <= 30 * day
}

const modules: Record<string, { name: string; color: string; icon: string }> = {
  worker: { name: 'Worker', color: '#316be4', icon: 'mdi-send-outline' },
  smtp: { name: 'SMTP', color: '#0da890', icon: 'mdi-email-arrow-left-outline' },
  imap: { name: 'IMAP', color: '#8b67df', icon: 'mdi-inbox-arrow-down-outline' },
  api: { name: 'HTTP API', color: '#e79a24', icon: 'mdi-api' },
}
export function moduleInfo(key: string) {
  return modules[key] ?? { name: key, color: '#70859d', icon: 'mdi-server-outline' }
}
export const moduleOptions = [{ title: '全部模块', value: '' },
  ...Object.entries(modules).map(([value, item]) => ({ title: item.name, value }))]

const states: Record<string, { label: string; tone: 'danger' | 'success' | 'warning' | 'neutral' }> = {
  ok: { label: '成功', tone: 'success' },
  error: { label: '错误', tone: 'danger' },
  timeout: { label: '超时', tone: 'danger' },
  rejected: { label: '拒绝', tone: 'warning' },
  cancelled: { label: '取消', tone: 'neutral' },
}
export const statusOptions = [{ title: '全部状态', value: '' },
  ...Object.entries(states).map(([value, item]) => ({ title: item.label, value }))]
export function state(key: string) {
  return states[key] ?? { label: key, tone: 'neutral' as const }
}

export function emptyFilters() {
  return { module: '', status: '', slowOnly: true, operation: '', minimumMilliseconds: '', traceId: '', messageId: '', deliveryJobId: '' }
}
export type Filters = ReturnType<typeof emptyFilters>

export const advancedKeys = [
  { key: 'operation', title: '操作名称', hint: '按完整操作名精确匹配' },
  { key: 'minimumMilliseconds', title: '最小处理耗时', hint: '单位为毫秒，不含上传和下载等待' },
  { key: 'traceId', title: '追踪 ID', hint: '也会匹配来源追踪 ID' },
  { key: 'messageId', title: '邮件 ID', hint: '邮件的数字 ID' },
  { key: 'deliveryJobId', title: '投递任务 ID', hint: '外发队列中的任务 ID' },
] as const

export function filterError(filters: Filters) {
  const min = filters.minimumMilliseconds.trim()
  if (min && (!/^(?:\d+\.?\d*|\.\d+)$/.test(min) || !Number.isFinite(Number(min)))) return '最小处理耗时应当是非负数。'
  for (const [label, id] of [['邮件', filters.messageId], ['投递任务', filters.deliveryJobId]]) {
    if (id && (!/^\d{1,19}$/.test(id) || BigInt(id) > 9223372036854775807n)) return label + ' ID 应为有效的数字 ID。'
  }
  return ''
}

export function operationQuery(range: Range, filters: Filters, cursor?: string | null) {
  const params = new URLSearchParams({ from: range.from, to: range.to })
  for (const [key, value] of Object.entries(filters)) {
    if (value === false) continue
    const text = String(value).trim()
    if (text) params.set(key, text)
  }
  if (cursor) params.set('cursor', cursor)
  return endpoint + '/operations?' + params
}

export function summaryQuery(range: Range, kind: RankingKind) {
  return endpoint + '/summary?' + new URLSearchParams({ from: range.from, to: range.to, kind })
}

export function duration(ms: number | null | undefined) {
  if (ms == null || !Number.isFinite(ms)) return '—'
  if (ms >= 60_000) return +(ms / 60_000).toFixed(2) + ' min'
  if (ms >= 1000) return +(ms / 1000).toFixed(3) + ' s'
  if (ms > 0 && ms < .01) return '<0.01 ms'
  return +ms.toFixed(2) + ' ms'
}

export function precise(ms: number | null | undefined) {
  return ms == null ? '—' : ms.toLocaleString('zh-CN', { minimumFractionDigits: 2, maximumFractionDigits: 2 }) + ' ms'
}

export function percent(part: number, total: number) {
  return total ? (100 * part / total).toFixed(1) + '%' : '—'
}

export function portion(value: number, total: number) {
  return total > 0 ? Math.min(100, Math.max(0, value / total * 100)) : 0
}

export function totals(rows: Ranking[]) {
  const modules = new Map<string, { key: string; total: number; calls: number; slow: number; errors: number }>()
  let total = 0, calls = 0, slow = 0, errors = 0
  for (const row of rows) {
    const group = modules.get(row.module) ?? { key: row.module, total: 0, calls: 0, slow: 0, errors: 0 }
    group.total += row.totalMilliseconds
    group.calls += row.count
    group.slow += row.slow
    group.errors += row.errors
    modules.set(row.module, group)
    total += row.totalMilliseconds
    calls += row.count
    slow += row.slow
    errors += row.errors
  }
  let offset = 0
  const slices = [...modules.values()].sort((a,b) => b.total - a.total).map(group => {
    const share = portion(group.total, total)
    const slice = { ...group, ...moduleInfo(group.key), share, offset }
    offset += share
    return slice
  })
  return { slices, total, calls, slow, errors, average: calls ? total / calls : null }
}
export type Report = ReturnType<typeof totals>

export type SortField = 'totalMilliseconds' | 'count' | 'errors' | 'slow' | 'p50' | 'p95' | 'p99' | 'maximumMilliseconds'
export function sortRanks(rows: Ranking[], key: SortField, descending: boolean) {
  return rows.slice().sort((a,b) => {
    const left = a[key], right = b[key]
    if (left == null) return right == null ? 0 : 1
    if (right == null) return -1
    return (left - right) * (descending ? -1 : 1)
  })
}

// Queue wait and backoff occur outside the operation's measured duration.
// SQL calls can overlap or be nested, so they are never a third slice.
export function phases(row: Pick<Operation, 'durationMilliseconds' | 'processingMilliseconds'>) {
  const wait = Math.max(0, row.durationMilliseconds - row.processingMilliseconds)
  return { wait, processing: portion(row.processingMilliseconds, row.durationMilliseconds) }
}

export function timeline<T extends Pick<Stage, 'id' | 'parentId' | 'offsetMilliseconds' | 'durationMilliseconds'>>(stages: T[], durationMs: number) {
  const byId = new Map(stages.map(row => [row.id, row]))
  return stages.slice().sort((a, b) => a.offsetMilliseconds - b.offsetMilliseconds || b.durationMilliseconds - a.durationMilliseconds)
    .map(row => {
      let depth = 0, parent = row.parentId
      const seen = new Set([row.id])
      while (parent && byId.has(parent) && !seen.has(parent)) {
        seen.add(parent)
        depth++
        parent = byId.get(parent)?.parentId
      }
      const start = portion(row.offsetMilliseconds, durationMs)
      const end = portion(row.offsetMilliseconds + row.durationMilliseconds, durationMs)
      return { ...row, depth, start, width: Math.max(0, end - start) }
    })
}

type NumericSetting = Exclude<keyof PerformanceSettings, 'enabled' | 'diagnosticUntil'>
type Field = { key: NumericSetting; label: string; min: number; max: number; unit: string }
const threshold = (key: NumericSetting, label: string): Field => ({ key, label, unit: 'ms', min: 1, max: 3_600_000 })
export const settingGroups: { label: string; fields: Field[] }[] = [
  { label: '模块慢操作阈值', fields: [
    threshold('apiMilliseconds', 'HTTP API'), threshold('imapMilliseconds', 'IMAP'),
    threshold('smtpMilliseconds', 'SMTP'), threshold('deliveryMilliseconds', '外发投递'),
  ] },
  { label: '阶段与数据库阈值', fields: [
    threshold('stageMilliseconds', '处理阶段'), threshold('sqlMilliseconds', '单条 SQL'),
    threshold('sqlTotalMilliseconds', '累计 SQL'),
    { key: 'repeatedSqlCount', label: '重复 SQL', min: 2, max: 1000, unit: '次' },
  ] },
  { label: '采样与存储', fields: [
    { key: 'sampleRate', label: '正常操作采样率', min: 0, max: 1, unit: '' },
    { key: 'detailBudgetBytes', label: '详情存储预算', min: 1048576, max: 10737418240, unit: 'B' },
    { key: 'detailDays', label: '详情保留时间', min: 1, max: 90, unit: '天' },
    { key: 'aggregateDays', label: '聚合保留时间', min: 1, max: 365, unit: '天' },
  ] },
]
export function fieldError(field: Field, value: number) {
  const valid = field.key === 'sampleRate' ? Number.isFinite(value) : Number.isInteger(value)
  return valid && value >= field.min && value <= field.max ? '' :
    '请输入 ' + count(field.min) + ' 至 ' + count(field.max) + (field.key === 'sampleRate' ? ' 之间的数字' : ' 之间的整数')
}
