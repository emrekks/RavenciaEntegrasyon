import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { WritePermissionView } from '../../../shared/api/generated/api-types'
import { WritePermissionCard } from './WritePermissionCard'
import { writePermissionDetail, writePermissionGlyph, writePermissionStateLabel } from './write-permission'

const view: WritePermissionView = {
  connectionId: 'c1',
  platformCode: 'N11',
  evaluatedAt: '2026-12-08T10:00:00Z',
  note: 'Satırlar bağlantı düzeyindeki kapıları gösterir.',
  lines: [
    { key: 'price-stock-change', label: 'Fiyat ve Stok · Anlık Gönderim', state: 'CHECKED_AT_SEND', reasons: [], sendTimeChecks: [{ code: 'ORDER_READ_FRESHNESS', message: 'Sipariş okuması beklenir.' }], delaySeconds: 60 },
    {
      key: 'price-stock-hourly',
      label: 'Fiyat ve Stok · Saatlik Kontrol',
      state: 'CLOSED',
      reasons: [{ code: 'HOURLY_CYCLE_SHADOW', message: 'Saatlik tur Gölge yönteminde.' }, { code: 'GLOBAL_WRITES_OFF', message: 'Sunucu anahtarı kapalı.' }],
      sendTimeChecks: [{ code: 'RUN_IN_PROGRESS', message: 'Tur sürüyor.' }],
      delaySeconds: 0
    },
    { key: 'publication', label: 'Ürün Yayını', state: 'OPEN', reasons: [], sendTimeChecks: [], delaySeconds: 0 }
  ]
}

afterEach(() => vi.unstubAllGlobals())

describe('write permission line', () => {
  it('says Açık only for an open line and never for one checked at send time', () => {
    expect(writePermissionStateLabel('OPEN')).toBe('Açık')
    expect(writePermissionStateLabel('CHECKED_AT_SEND')).toBe('Gönderim Anında Kontrol Edilir')
    expect(writePermissionStateLabel('CLOSED')).toBe('Kapalı')
    expect(writePermissionStateLabel('SOMETHING_NEW')).toBe('Kapalı')
    expect([writePermissionGlyph('OPEN'), writePermissionGlyph('CHECKED_AT_SEND'), writePermissionGlyph('CLOSED')]).toEqual(['done', 'waiting', 'none'])
  })

  it('names every reason of a closed line and what is checked at send time otherwise', () => {
    expect(writePermissionDetail(view.lines[1])).toBe('Saatlik tur Gölge yönteminde. Sunucu anahtarı kapalı.')
    expect(writePermissionDetail(view.lines[0])).toBe('Sipariş okuması beklenir. Gönderim 60 sn gecikmeyle kuyruğa alınır.')
    expect(writePermissionDetail(view.lines[2])).toBe('')
  })

  it('renders one line per write with its state', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify(view), { status: 200, headers: { 'Content-Type': 'application/json' } })))
    const container = document.createElement('div')
    document.body.appendChild(container)
    const root = createRoot(container)
    await act(async () => { root.render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}><WritePermissionCard connectionId="c1" /></QueryClientProvider>) })
    await vi.waitFor(() => expect(container.querySelectorAll('[data-write-line]')).toHaveLength(3))
    const titles = [...container.querySelectorAll('[data-write-line] b')].map(node => node.textContent)
    expect(titles).toEqual(['Fiyat ve Stok · Anlık Gönderim: Gönderim Anında Kontrol Edilir', 'Fiyat ve Stok · Saatlik Kontrol: Kapalı', 'Ürün Yayını: Açık'])
    expect(container.querySelector('[data-write-line="price-stock-hourly"] small')?.textContent).toBe('Saatlik tur Gölge yönteminde. Sunucu anahtarı kapalı.')
    expect(container.textContent).toContain(view.note)
    act(() => root.unmount())
    container.remove()
  })
})
