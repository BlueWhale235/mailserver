import { describe, expect, it } from 'vitest'
import { mount } from '@vue/test-utils'
import { mockApi } from '../../src/lib/mockApi'
import type { OperationDetail, OperationPage, PerformanceSettings, PerformanceSummary } from '../../src/lib/performance'
import { emptyFilters, endpoint, operationQuery, recent, summaryQuery, totals } from './model'
import RelatedOperations from './RelatedOperations.vue'
import StageTimeline from './StageTimeline.vue'

const stubs = { VIcon: true }
const window24 = recent(24)
const slow = async () => mockApi<OperationPage>(operationQuery(window24, emptyFilters()))
const detail = async () => mockApi<OperationDetail>(endpoint + '/operations/' + (await slow()).items[0].id)

describe('performance workbench', () => {
  it('retains the matching operation name and cursor and counts unsampled calls in rankings', async () => {
    const first = await slow()
    expect(first.nextCursor).toBeTruthy()
    const next = await mockApi<OperationPage>(operationQuery(window24, emptyFilters(), first.nextCursor))
    const rows = [...first.items, ...next.items]
    expect(new Set(rows.map(row => row.id)).size).toBe(rows.length)
    expect(rows.every(row => row.slow)).toBe(true)
    const summary = await mockApi<PerformanceSummary>(summaryQuery(window24, 'operation'))
    const report = totals(summary.rankings)
    expect(report.slow).toBe(rows.length)
    expect(report.calls).toBeGreaterThan(rows.length)
    const firstRank = summary.rankings[0]
    const filters = { ...emptyFilters(), slowOnly: false, module: firstRank.module, operation: firstRank.name }
    const exact = await mockApi<OperationPage>(operationQuery(window24, filters))
    expect(exact.items.length).toBeGreaterThan(0)
    expect(exact.items.every(row => row.name === firstRank.name && row.module === firstRank.module)).toBe(true)
  })

  it('links a delivery to its source, mail and SQL with stable string identifiers', async () => {
    const { operation, related, sourceAvailable, stages, sql } = await detail()
    expect(operation.id).toMatch(/^\d{18}$/)
    expect(sourceAvailable).toBe(true)
    expect(related[0].traceId).toBe(operation.sourceTraceId)
    const filters = { ...emptyFilters(), slowOnly: false, traceId: operation.sourceTraceId! }
    const linked = await mockApi<OperationPage>(operationQuery(window24, filters))
    expect(linked.items.map(row => row.id)).toEqual([operation.id, related[0].id])
    const mail = await mockApi<{ message: { id: string } }>('/operations/messages/' + operation.messageId)
    expect(mail.message.id).toBe(operation.messageId)
    const queries = stages.filter(stage => stage.sqlFingerprint)
    expect(queries.reduce((sum, query) => sum + query.executionMilliseconds!, 0)).toBeCloseTo(operation.sqlMilliseconds)
    expect(queries.every(query => sql.some(template => query.sqlFingerprint === template.fingerprint))).toBe(true)
    const ranked = await mockApi<PerformanceSummary>(summaryQuery(window24, 'sql'))
    expect(ranked.rankings.every(row => ranked.sql.some(template => template.fingerprint === row.name))).toBe(true)
  })

  it('keeps the current step visible inside a longer chronological list and emits only selected records', async () => {
    const sample = await detail()
    const related = Array.from({ length: 9 }, (_, index) => ({
      ...sample.related[0], id: 'linked-' + index,
      startedAt: new Date(Date.parse(sample.operation.startedAt) + (index - 4) * 1000).toISOString(),
    }))
    const wrapper = mount(RelatedOperations, { props: { detail: { ...sample, related } }, global: { stubs } })
    expect(wrapper.findAll('li')).toHaveLength(3)
    expect(wrapper.get('[aria-current="step"]').text()).toContain(sample.operation.name)
    await wrapper.get('header button').trigger('click')
    expect(wrapper.findAll('li')).toHaveLength(10)
    await wrapper.get('button.step').trigger('click')
    expect(wrapper.emitted('open')).toEqual([['linked-0']])
    wrapper.unmount()
  })

  it('keeps explanations out of the header and reveals query text on demand', async () => {
    const sample = await detail()
    const wrapper = mount(StageTimeline, { props: { detail: sample }, global: { stubs } })
    expect(wrapper.find('.guide').exists()).toBe(false)
    expect(wrapper.findAll('.stage')).toHaveLength(sample.stages.length)
    expect(wrapper.findAll('.problem')).toHaveLength(1)
    expect(wrapper.find('pre').exists()).toBe(false)
    await wrapper.findAll('.stage button')[3].trigger('click')
    expect(wrapper.get('pre').text()).toContain('SELECT')
    await wrapper.findAll('header button')[1].trigger('click')
    expect(wrapper.findAll('article')).toHaveLength(sample.operation.sqlCount)
    await wrapper.get('.help').trigger('click')
    expect(wrapper.get('.guide').text()).toContain('时间并集')
    wrapper.unmount()
  })

  it('leaves the server-managed diagnostic deadline unchanged when settings are saved', async () => {
    const saved = await mockApi<PerformanceSettings>(endpoint + '/settings')
    const diagnostic = async (enabled: boolean) => mockApi<PerformanceSettings>(endpoint + '/diagnostic', { method: 'POST', body: JSON.stringify({ enabled }) })
    const online = await diagnostic(true)
    try {
      expect(Date.parse(online.diagnosticUntil!)).toBeGreaterThan(Date.now())
      const result = await mockApi<PerformanceSettings>(endpoint + '/settings', { method: 'PUT', body: JSON.stringify(saved) })
      expect(result.diagnosticUntil).toBe(online.diagnosticUntil)
    } finally {
      expect((await diagnostic(false)).diagnosticUntil).toBeNull()
    }
  })
})
