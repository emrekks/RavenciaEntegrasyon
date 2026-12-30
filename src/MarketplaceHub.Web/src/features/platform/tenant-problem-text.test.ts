import { expect, it } from 'vitest'
import { listed, partOf, sinceLine, suffixed, whenText } from './tenant-problem-text'
import { problemText, solversText, type TenantProblem } from './tenant-problems'

// 09:30 in Istanbul.
const now = new Date('2026-10-20T06:30:00Z')

it('writes today as a time, yesterday with its word and an older day as a date', () => {
  expect(['2026-10-20T06:28:00Z', '2026-10-19T21:00:00Z', '2026-10-19T20:59:00Z', '2026-10-16T06:00:00Z', '2025-10-16T06:00:00Z'].map(at => whenText(at, now))).toEqual(['09:28', '00:00', 'dün 23:59', '16.10', '16.10.2025'])
})

it('puts the ending on a time as it is read', () => {
  expect(['02:14', '09:26', '08:40', '09:00', '10:00', '00:00', '08:30', 'dün 19:05', '16.10', '03.08', '16.10.2025'].map(when => suffixed(when, 'from')))
    .toEqual(['02:14’ten', '09:26’dan', '08:40’tan', '09:00’dan', '10:00’dan', '00:00’dan', '08:30’dan', 'dün 19:05’ten', '16 Ekim’den', '3 Ağustos’tan', '16 Ekim 2025’ten'])
  expect(suffixed('09:41', 'at')).toBe('09:41’de')
  expect([sinceLine('2026-10-20T05:40:00Z', now), sinceLine('2026-10-18T23:14:00Z', now)]).toEqual(['Bugün 08:40’tan beri', 'Dün 02:14’ten beri'])
})

it('counts a part of a number as it is read', () => {
  expect([1, 2, 3, 4, 6, 9, 10, 20, 40, 100, 1000].map(partOf)).toEqual(['1’i', '2’si', '3’ü', '4’ü', '6’sı', '9’u', '10’u', '20’si', '40’ı', '100’ü', '1.000’i'])
  expect([1, 2, 3, 6, 9].map(listed)).toEqual(['1’ini', '2’sini', '3’ünü', '6’sını', '9’unu'])
})

const problem = (kind: string, solver: string, extra: Partial<TenantProblem> = {}) => ({ kind, solver, count: 1, ...extra }) as TenantProblem

it('says who solves them', () => {
  const [mine, firm, software] = [problem('OWNER_MISSING', 'ADMIN'), problem('PRICE_REJECTED', 'FIRM'), problem('PANEL_FAULT', 'SOFTWARE')]
  expect([[mine, mine], [firm], [software], [mine, mine, mine, firm, firm], [firm, firm, software]].map(solversText))
    .toEqual(['Sen çözersin.', 'Firma çözer.', 'Yazılımın kendi hatası.', '3’ünü sen, 2’sini firma çözer.', '2’sini firma çözer. 1’i yazılımın kendi hatası.'])
})

it('names the read that stopped and the sort of its failure, and keeps an unknown kind readable', () => {
  const stopped = problem('READ_STOPPED', 'ADMIN', { connectionId: 'c1', platformCode: 'TRENDYOL', area: 'RETURNS', code: 'NO_ANSWER' })
  expect(problemText(stopped, [], now)).toMatchObject({ title: 'İade Okuması Durdu', why: 'İadeler Trendyol mağazasından okunamadı. Trendyol yanıt vermedi.' })
  expect(problemText(problem('OWNER_LOCKED', 'ADMIN', { until: '2026-10-20T06:41:00Z' }), [], now).todo).toBe('Kilidi aç ya da bekle, 09:41’de kendiliğinden açılır.')
  expect(problemText(problem('NEW_KIND', 'FIRM', { count: 3 }), [], now).title).toBe('NEW_KIND')
})
