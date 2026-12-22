import { describe, expect, it } from 'vitest'
import type { Ranking } from '../../src/lib/performance'
import {
  canSummarize, day, duration, emptyFilters, fieldError, filterError, localInput, operationQuery, percent,
  phases, rangeError, recent, settingGroups, sortRanks, summaryQuery, timeline, totals,
} from './model'

const range = recent(24, Date.parse('2026-12-20T10:10:00Z'))
const params = (path: string) => new URL(path, 'https://test.invalid').searchParams
const rank = (module: string, count: number, totalMilliseconds: number, p95: number | null): Ranking => ({
  module, name: module + '.sample', count, totalMilliseconds, p95, p50: null, p99: null, errors: 1, slow: 2,
})

describe('performance query bounds and filters', () => {
  it('supports a wider window for samples than for minute aggregates', () => {
    expect(canSummarize(recent(30 * 24))).toBe(true)
    expect(canSummarize(recent(30 * 24 + 1))).toBe(false)
    expect(rangeError(recent(90 * 24))).toBe('')
    expect(rangeError(recent(90 * 24 + 1))).toContain('90')
    expect(rangeError({ from: range.to, to: range.to })).toBeTruthy()
    expect(rangeError({ from: 'invalid', to: range.to })).toBeTruthy()
    expect(new Date(localInput(range.from)).toISOString()).toBe(range.from)
    expect(Date.parse(range.to) - Date.parse(range.from)).toBe(day)
  })

  it('keeps exact identifiers, cursor and frozen times intact across pages', () => {
    const filters = { ...emptyFilters(), traceId: '  abcd  ', messageId: '915280138240000003', operation: 'GET /messages/{id}', minimumMilliseconds: '0' }
    const query = params(operationQuery(range, filters, 'x+a/b='))
    expect(Object.fromEntries(query)).toEqual({
      ...range, traceId: 'abcd', messageId: filters.messageId, operation: filters.operation,
      slowOnly: 'true', minimumMilliseconds: '0', cursor: 'x+a/b=',
    })
    expect(params(operationQuery(range, { ...filters, slowOnly: false })).has('slowOnly')).toBe(false)
    expect(Object.fromEntries(params(summaryQuery(range, 'sql')))).toEqual({ ...range, kind: 'sql' })
  })

  it('guards long integer IDs, numeric limits and invalid duration inputs', () => {
    expect(filterError({ ...emptyFilters(), messageId: '9223372036854775807', minimumMilliseconds: '.5' })).toBe('')
    expect(filterError({ ...emptyFilters(), messageId: '9223372036854775808' })).toContain('邮件 ID')
    expect(filterError({ ...emptyFilters(), deliveryJobId: '1e12' })).toContain('任务 ID')
    for (const input of ['-1', '0xff', 'Infinity', '1ms']) {
      expect(filterError({ ...emptyFilters(), minimumMilliseconds: input })).toBeTruthy()
    }
    for (const f of settingGroups.flatMap(group => group.fields)) {
      expect(fieldError(f, f.min)).toBe('')
      expect(fieldError(f, f.max)).toBe('')
      expect(fieldError(f, f.min - 1)).not.toBe('')
      expect(fieldError(f, f.max + 1)).not.toBe('')
      expect(fieldError(f, NaN)).not.toBe('')
      expect(!!fieldError(f, f.min + .1)).toBe(f.key !== 'sampleRate')
    }
  })
})

describe('aggregation and operation timing', () => {
  it('weights the mean by calls and keeps missing percentiles last in both directions', () => {
    const rows = [rank('worker', 10, 120, null), rank('api', 20, 100, 5), rank('worker', 10, 180, 50)]
    const summary = totals(rows)
    expect(summary).toMatchObject({ calls: 40, total: 400, errors: 3, slow: 6, average: 10 })
    expect(summary.slices).toMatchObject([{ key: 'worker', share: 75, offset: 0 }, { key: 'api', share: 25, offset: 75 }])
    expect(sortRanks(rows, 'p95', true).map(row => row.p95)).toEqual([50, 5, null])
    expect(sortRanks(rows, 'p95', false).map(row => row.p95)).toEqual([5, 50, null])
    expect(rows[0].p95).toBeNull()
    expect(totals([]).average).toBeNull()
    expect(percent(0, 0)).toBe('—')
  })

  it('measures stages on one time axis without adding nested SQL or queue time to processing', () => {
    const operation = { durationMilliseconds: 200, processingMilliseconds: 170, sqlMilliseconds: 40, queueWaitMilliseconds: 400 }
    expect(phases(operation)).toEqual({ wait: 30, processing: 85 })
    const stages = [
      { id: 'sql', parentId: 'main', offsetMilliseconds: 80, durationMilliseconds: 40 },
      { id: 'main', offsetMilliseconds: 20, durationMilliseconds: 120 },
      { id: 'end', parentId: 'lost', offsetMilliseconds: 190, durationMilliseconds: 20 },
    ]
    expect(timeline(stages, 200)).toMatchObject([
      { id: 'main', depth: 0, start: 10, width: 60 },
      { id: 'sql', depth: 1, start: 40, width: 20 },
      { id: 'end', depth: 0, start: 95, width: 5 },
    ])
    expect(timeline(stages, 0).every(stage => !stage.start && !stage.width)).toBe(true)
    expect(duration(5001)).toBe('5.001 s')
    expect(duration(null)).toBe('—')
    expect(duration(0)).toBe('0 ms')
  })
})
