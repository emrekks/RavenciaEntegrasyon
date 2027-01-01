import { act } from 'react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render } from '../../test/render'
import type { ReportGroup, ReportSales } from './report-format'
import { SalesMap } from './SalesMap'
import { NoPreviousDataContext } from './reports-page/report-parts'
import { mapOutlineLoaders } from './sales-map-outlines'

afterEach(cleanup)

const group = (key: string, label: string, netRevenue: number, known = label !== 'Bilinmiyor'): ReportGroup => ({
  key, label, known, isTest: false, orders: 1, soldQuantity: 1, returnedQuantity: 0, returnClaims: 0, returnRate: 0, ordersWithAmount: 1,
  grossSales: netRevenue, netRevenue, estimatedCommission: 0, commissionCoveredRevenue: 0, children: [], split: []
})

const strip = (host: HTMLElement) => [...host.querySelectorAll<HTMLElement>('.reports-map-strip > div')].find(cell => cell.textContent?.includes('Önceki Döneme Göre'))!

// Scan C-8: the previous period kept the unknown province (and Turkey in the world view) that this period leaves out,
// so the same sales read as a fall ("−%95"). Both periods now pass the same filter.
describe('the sales map against the previous period', () => {
  it('compares the provinces with the same known provinces', async () => {
    const data = {
      cities: [group('İstanbul', 'İstanbul', 100), group('Bilinmiyor', 'Bilinmiyor', 900)],
      geography: { countries: [], previousCities: [group('İstanbul', 'İstanbul', 100), group('Bilinmiyor', 'Bilinmiyor', 1900)], previousCountries: [], abroadOrders: 0 }
    } as unknown as ReportSales
    const { host } = render(<SalesMap data={data} />)
    await act(async () => { await Promise.resolve() })
    const cell = strip(host)
    expect(cell.querySelector('dd')!.textContent).toBe('%0')
    expect(cell.querySelector('small')!.textContent).toMatch(/^Ciro: (.+) → \1$/u)
  })

  it('compares nothing when the previous period starts before the first order (L53-1)', async () => {
    const data = {
      cities: [group('İstanbul', 'İstanbul', 500)],
      geography: { countries: [], previousCities: [group('İstanbul', 'İstanbul', 100)], previousCountries: [], abroadOrders: 0 }
    } as unknown as ReportSales
    const { host } = render(<NoPreviousDataContext.Provider value><SalesMap data={data} /></NoPreviousDataContext.Provider>)
    await act(async () => { await Promise.resolve() })
    expect(strip(host).querySelector('dd')!.textContent).toBe('—')
    expect(strip(host).querySelector('small')!.textContent).toMatch(/^Ciro: — → /u)
    expect(host.querySelector('.reports-map-list li small')!.textContent).toBe('1 sipariş')
  })

  it('says that the map could not be loaded, for the map that failed only (L53-12)', async () => {
    const failing = vi.spyOn(mapOutlineLoaders, 'turkey').mockRejectedValue(new Error('404'))
    const data = { cities: [group('İstanbul', 'İstanbul', 500)], geography: { countries: [], previousCities: [], previousCountries: [], abroadOrders: 0 } } as unknown as ReportSales
    const { host } = render(<SalesMap data={data} />)
    await act(async () => { await Promise.resolve() })
    const canvas = host.querySelector('.reports-map-canvas')!
    expect(canvas.textContent).toContain('Harita Yüklenemedi')
    expect(canvas.textContent).not.toContain('Sipariş Yok')
    await act(async () => { [...host.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent?.includes('Dünya'))!.click() })
    expect(canvas.textContent).not.toContain('Harita Yüklenemedi')
    failing.mockRestore()
  })

  it('says under both maps how many orders have no readable country', async () => {
    const unknown = { ...group('XX', 'Bilinmiyor', 700), orders: 3 }
    const data = { cities: [], geography: { countries: [group('TR', 'Türkiye', 5000), unknown], previousCities: [], previousCountries: [], abroadOrders: 0 } } as unknown as ReportSales
    const { host } = render(<SalesMap data={data} />)
    await act(async () => { await Promise.resolve() })
    const foot = () => host.querySelector('.reports-map-foot')!.textContent
    expect(foot()).toContain('3 siparişin ülkesi okunamadı; haritada yok.')
    await act(async () => { [...host.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent?.includes('Dünya'))!.click() })
    expect(foot()).toContain('3 siparişin ülkesi okunamadı; haritada yok.')
  })

  it('leaves Turkey and unknown countries out of both periods on the world view', async () => {
    const data = {
      cities: [],
      geography: {
        countries: [group('TR', 'Türkiye', 5000), group('SA', 'Suudi Arabistan', 200)],
        previousCities: [],
        previousCountries: [group('TR', 'Türkiye', 4000), group('SA', 'Suudi Arabistan', 100), group('XX', 'Bilinmiyor', 700)],
        abroadOrders: 1
      }
    } as unknown as ReportSales
    const { host } = render(<SalesMap data={data} />)
    await act(async () => { [...host.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent?.includes('Dünya'))!.click() })
    expect(strip(host).querySelector('dd')!.textContent).toMatch(/100/u)
  })
})
