import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { InstantNotificationStatus } from '../instant-notification-status'
import { instantNotificationsQueryKey } from '../instant-notification-status'
import { InstantNotificationsPanel } from './InstantNotificationsPanel'

const copy = vi.hoisted(() => vi.fn<(text: string) => Promise<boolean>>())
vi.mock('../../../shared/copy-text', () => ({ copyText: copy }))
const hubApi = vi.hoisted(() => vi.fn())
vi.mock('../../../shared/api', async importOriginal => ({ ...await importOriginal<typeof import('../../../shared/api')>(), hubApi }))

// The confirm button of every webhook window is the panel's primary button (.rr-btn.rr-primary), apart from Vazgeç.
const status: InstantNotificationStatus = {
  state: 'OFF', endpoint: 'https://panel.example.invalid/hooks/c1', registeredAt: null, lastReceivedAt: null, receivedLast24Hours: 0, message: null, setup: null, lastRejectedAt: null, lastRejectedReason: null,
  previousPreparedAt: '2026-12-01T09:00:00Z', adoptableFrom: { connectionName: 'Test Mağazası', environment: 'Test', preparedAt: '2026-12-01T09:00:00Z' }, routeOnly: false,
  previousLastReceivedAt: null, previousLastRefusedAt: null, previousClosedByHandAt: null
}

describe('InstantNotificationsPanel', () => {
  let container: HTMLDivElement
  let root: Root
  beforeEach(() => {
    ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
    container = document.createElement('div')
    document.body.append(container)
    root = createRoot(container)
  })
  afterEach(() => { act(() => root.unmount()); container.remove(); vi.restoreAllMocks() })

  it.each([
    ['HEPSIBURADA', 'Webhook Bilgilerini Hazırla', 'Hazırla'],
    ['HEPSIBURADA', 'Önceki Tanımı Geri Yükle', 'Geri Yükle'],
    ['HEPSIBURADA', 'Test Mağazasının Tanımını Kullan', 'Taşı'],
    ['SHOPIFY', 'Webhook’u Aç', 'Webhook’u Aç'],
    ['TRENDYOL', 'Webhook’u Aç', 'Webhook’u Aç']
  ])('%s: %s asks with a primary button', (platformCode, opener, confirm) => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity } } })
    client.setQueryData(instantNotificationsQueryKey('c1'), status)
    act(() => root.render(<QueryClientProvider client={client}><InstantNotificationsPanel connectionId="c1" connectionActive platformCode={platformCode} /></QueryClientProvider>))
    act(() => { [...container.querySelectorAll('button')].find(button => button.textContent === opener)!.click() })
    const primary = document.querySelectorAll('.rr-m-foot .rr-btn.rr-primary')
    expect([...primary].map(button => button.textContent)).toEqual([confirm])
  })

  it.each([
    [true, 'Metin Kopyalandı'],
    [false, 'Metin KopyalanamadıYukarıdaki metni seçip elle kopyalayın.']
  ])('Metni Kopyala says whether the once-shown text was copied (%s)', async (copied, message) => {
    copy.mockReset().mockResolvedValue(copied)
    const setup = { environment: 'Canlı', baseUrl: 'https://panel.example.invalid/hooks/c1', username: 'magaza', password: 'ornek', paths: ['/orders'] }
    hubApi.mockResolvedValue({ ...status, setup })
    const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity } } })
    client.setQueryData(instantNotificationsQueryKey('c1'), { ...status, previousPreparedAt: null, adoptableFrom: null })
    act(() => root.render(<QueryClientProvider client={client}><InstantNotificationsPanel connectionId="c1" connectionActive platformCode="HEPSIBURADA" /></QueryClientProvider>))
    const press = (label: string) => act(async () => { [...document.querySelectorAll('button')].find(button => button.textContent === label)!.click() })
    await press('Webhook Bilgilerini Hazırla'); await press('Hazırla')
    await vi.waitFor(() => expect(container.querySelector('.instant-notifications-setup pre')?.textContent).toContain('Şifre: ornek'))
    await press('Metni Kopyala')
    expect(copy).toHaveBeenCalledWith(container.querySelector('.instant-notifications-setup pre')!.textContent)
    expect(document.querySelector('[class*=toast]')?.textContent).toBe(message)
  })
})
