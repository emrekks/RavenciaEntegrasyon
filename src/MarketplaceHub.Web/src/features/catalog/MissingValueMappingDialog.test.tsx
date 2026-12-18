import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, describe, expect, it, vi } from 'vitest'

vi.mock('../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../shared/api')>()
  const respond = async (path: string) => path.endsWith('/values?connectionId=ty')
    ? { snapshotId: 's1', items: [
      { externalId: 'v3', name: 'Yıkamalı', isActive: true }, { externalId: 'v1', name: 'Bağcıklı', isActive: true },
      { externalId: 'v2', name: 'Cepli', isActive: true }, { externalId: 'v9', name: 'Kapalı', isActive: false }] }
    : null
  return { ...original, hubApi: vi.fn(respond) }
})

import { MissingValueMappingDialog } from './MissingValueMappingDialog'
import { cleanup, click, render, settleWhileBusy } from '../../test/render'

afterEach(cleanup)

const options = () => [...document.querySelectorAll<HTMLButtonElement>('.vp-list [role="option"]')]

describe('Eksik Değer Eşlemeleri', () => {
  // Owner, 18 Dec: "dropdown açılmalı burada, en azından değerleri bilmeden yazamam" (the window was a search box with no list).
  it('opens the store’s whole value list A–Z with nothing typed or chosen, and saves only what is picked', async () => {
    Element.prototype.scrollIntoView ??= () => undefined
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const fix = { externalAttributeId: 'detay', attributeName: 'Ürün Detayı', localValueId: 'local-yikamali', valueLabel: 'Yıkamalı Kumaş' }
    render(<QueryClientProvider client={client}><MissingValueMappingDialog connectionId="ty" platformName="Trendyol" categoryScope="10" fixes={[fix]} onClose={vi.fn()} onSaved={vi.fn()} /></QueryClientProvider>)
    await settleWhileBusy(client, 5, 10)
    const trigger = document.querySelector<HTMLButtonElement>('.missing-value-mapping .vp-trigger')!
    expect(trigger.textContent).toBe('Trendyol Değeri Seçin')
    click(trigger)
    // The closest value on top (not chosen), then every active value A–Z.
    expect(document.querySelector('.vp-group')!.textContent).toBe('Benzer Değerler')
    expect(options().map(item => item.textContent)).toEqual(['Yıkamalı', 'Bağcıklı', 'Cepli'])
    expect(options().some(item => item.getAttribute('aria-selected') === 'true')).toBe(false)
    expect(document.querySelector('.missing-value-mapping footer button:last-child')!.textContent).toBe('Eşlemeleri Kaydet (0)')
    click(options()[2])
    expect(trigger.textContent).toBe('Cepli')
    expect(document.querySelector('.missing-value-mapping footer button:last-child')!.textContent).toBe('Eşlemeleri Kaydet (1)')
  })
})
