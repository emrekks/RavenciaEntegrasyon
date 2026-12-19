// @vitest-environment node
import { readFileSync } from 'node:fs'
import { describe, expect, it } from 'vitest'
import { answered, coverage, gapsFile, moduleFor, panelGetCalls, readCoverage, reporterFor, templateFor } from './fixture-coverage.mjs'

const templates = ['/connections', '/connections/{connectionId}', '/connections/full-stock-reconcile', '/connections/{connectionId}/promotion-offers', '/orders/{id}/finance', '/questions/sync-state']
const fixtureList = [['GET /connections', []], ['^/connections/(?!full-stock-reconcile$)([^/]+)$', {}], ['POST /orders/x', {}]]

describe('the panel\'s GET calls', () => {
  it('reads hubApi calls whose path is a literal and whose method is GET, in source files only', () => {
    const calls = panelGetCalls({
      'src/a.ts': "hubApi('/connections'); hubApi(`/connections/${id}/promotion-offers?kind=${kind}`, { signal })",
      'src/b.ts': "hubApi('/orders/1/finance', { method: 'POST', body }); hubApi(path); hubApi(`/questions/sync-state`, backgroundPollInit({ signal }))",
      'src/c.ts': "hubApi('/connections/1', withInit({ method: 'DELETE' }))",
      'src/a.test.ts': "hubApi('/orders/1/finance')",
      'src/test/render.tsx': "hubApi('/orders/1/finance')",
    })
    expect(calls).toEqual([
      { file: 'src/a.ts', path: '/connections' },
      { file: 'src/a.ts', path: '/connections/{}/promotion-offers' },
      { file: 'src/b.ts', path: '/questions/sync-state' },
    ])
  })

  it('maps a path to the contract template with the most fixed segments', () => {
    expect(templateFor('/connections/full-stock-reconcile', templates)).toBe('/connections/full-stock-reconcile')
    expect(templateFor('/connections/c-ty', templates)).toBe('/connections/{connectionId}')
    expect(templateFor('/connections/{}', templates)).toBe('/connections/{connectionId}')
    expect(templateFor('/nowhere', templates)).toBeNull()
  })

  it('finds an answer as api-mock.mjs does: GET, the exact path or a regex, with sample ids', () => {
    expect(answered('/connections', fixtureList)).toBe(true)
    expect(answered('/connections/{connectionId}', fixtureList)).toBe(true)
    expect(answered('/connections/full-stock-reconcile', fixtureList)).toBe(false)
    expect(answered('/orders/{id}/finance', fixtureList)).toBe(false)
  })
})

describe('the coverage check', () => {
  const sources = { 'src/a.ts': "hubApi('/connections'); hubApi(`/connections/${id}/promotion-offers`)", 'src/b.ts': "hubApi(`/orders/${id}/finance`)" }

  it('fails on a new endpoint the panel calls without a fixture (the "fixture yok" of eight jobs), names it once', () => {
    const result = coverage({ sources, templates, fixtureList, gaps: [] })
    expect(result.missing).toEqual(['/connections/{connectionId}/promotion-offers', '/orders/{id}/finance'])
    expect(result.called.get('/orders/{id}/finance')).toEqual([{ file: 'src/b.ts', path: '/orders/{}/finance' }])
  })

  it('leaves a listed old gap alone and reports a listed gap that is answered or no longer called as removable', () => {
    const result = coverage({ sources, templates, fixtureList, gaps: ['/orders/{id}/finance', '/connections', '/questions/sync-state'] })
    expect(result.missing).toEqual(['/connections/{connectionId}/promotion-offers'])
    expect(result.stale).toEqual(['/connections', '/questions/sync-state'])
  })

  it('names the fixture module with the most answers under the same first segment', () => {
    const modules = [{ file: 'a.mjs', list: [['GET /orders/x', {}]] }, { file: 'b.mjs', list: [['GET /orders', {}], ['^/orders/([^/]+)$', {}]] }]
    expect(moduleFor('/orders/{id}/finance', modules)).toBe('b.mjs')
    expect(moduleFor('/shipments/{id}', modules)).toBeNull()
  })

  it('passes on this repository, and its list of old gaps only shrinks', async () => {
    const result = await readCoverage()
    expect(result.missing).toEqual([])
    expect(result.stale).toEqual([])
    expect(result.called.size).toBeGreaterThan(50)
    // 26 when the check started (20 Dec 2026); lower this number with the list, never raise it.
    expect(JSON.parse(readFileSync(gapsFile, 'utf8')).gaps.length).toBeLessThanOrEqual(26)
  }, 60_000)
})

describe('the browser runs', () => {
  it('leave an endpoint the check fails on to the check, and report any other missing fixture once per endpoint', () => {
    const reporter = reporterFor({ known: ['/orders/{id}/finance'], templates })
    expect(reporter.reports('GET /orders/1/finance')).toBe(false)
    expect(reporter.reports('GET /orders/2/finance')).toBe(false)
    expect(reporter.reports('GET /connections/c-ty/promotion-offers')).toBe(true)
    expect(reporter.reports('GET /connections/c-hb/promotion-offers')).toBe(false)
    expect(reporter.reports('GET /built/at/run-time')).toBe(true)
    expect(reporter.reports('GET /built/at/run-time')).toBe(false)
    expect(reporter.reports('POST /orders/1/finance')).toBe(false)
    expect(reporter.note()).toBe('Missing fixtures left to check:visual-fixtures, which fails on them: GET /orders/{id}/finance')
  })

  it('without the coverage still report every missing GET, once per endpoint', () => {
    const reporter = reporterFor({ known: [], templates: [] })
    expect(reporter.reports('GET /orders/1/finance')).toBe(true)
    expect(reporter.reports('GET /orders/1/finance')).toBe(false)
    expect(reporter.reports('GET /orders/2/finance')).toBe(true)
  })
})
