import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, describe, expect, it } from 'vitest'
import { cleanup, render } from '../../../../test/render'
import { defaultShippingLabelSettings } from '../../../shipping'
import type { Order } from '../../shared'
import type { OrderLabelDetail } from '../shipping-label-data'
import { ShippingLabelModal } from './OrderShippingModals'

afterEach(() => cleanup())

// A Hepsiburada hepsiJET package before hand-over, shaped as live (1 Dec 2026): a cargo barcode and no tracking number,
// and a delivery snapshot under Hepsiburada's own keys. Names and the address are made up.
const order = {
  id: 'o-hb', orderNumber: '4100000001', platformCode: 'HEPSIBURADA', customerName: 'Deniz Örnek', cargoProviderName: 'hepsiJET', cargoTrackingNumber: null,
  derivedStatus: 'READY_TO_SHIP', lines: [], shipmentAddress: null,
  packages: [{ id: 'p-hb', externalPackageId: '4290000001', status: 'ReadyToShip', cargoProviderName: 'hepsiJET', cargoTrackingNumber: null, cargoBarcode: '6275429000000117' }]
} as unknown as Order
const detail: OrderLabelDetail = {
  id: 'o-hb', customerName: 'Deniz Örnek', customerEmail: 'deniz@example.com',
  // What the detail's label address carries for Hepsiburada: no street, the mahalle as district.
  shipmentAddress: { fullName: 'Deniz Örnek', fullAddress: null, address1: null, address2: null, neighborhood: null, district: 'Çiçekli', city: 'Ankara', postalCode: '06000', countryCode: 'TR', isDeliveryPoint: false, deliveryPointType: null },
  shipmentAddressJson: JSON.stringify({
    name: 'Deniz Örnek',
    address: 'Lale Sok. No:5 D:2 Çiçekli Yenimahalle Ankara',
    district: 'Çiçekli',
    town: 'Yenimahalle',
    city: 'Ankara',
    postalCode: '06000',
    countryCode: 'TR',
    shippingAddressDetail: 'Lale Sok. No:5 D:2 Çiçekli Yenimahalle Ankara',
    shippingTown: 'Yenimahalle',
    shippingDistrict: 'Çiçekli',
    shippingCity: 'Ankara'
  })
}

describe('the sticker of a Hepsiburada package waiting for the courier', () => {
  it('scans the cargo barcode and prints the full delivery address', () => {
    const { host } = render(<QueryClientProvider client={new QueryClient()}><ShippingLabelModal item={order} settings={defaultShippingLabelSettings} format="sticker" onClose={() => undefined} inline detail={detail} /></QueryClientProvider>)
    const text = (host.textContent ?? '').toLocaleUpperCase('tr-TR')
    expect(text).not.toContain('Takip Numarası Bekleniyor'.toLocaleUpperCase('tr-TR'))
    expect(text).toContain('6275429000000117')
    expect(text).toContain('Lale Sok. No:5 D:2'.toLocaleUpperCase('tr-TR'))
    expect(text).toContain('Çiçekli'.toLocaleUpperCase('tr-TR'))
    expect(text).toContain('Yenimahalle / Ankara'.toLocaleUpperCase('tr-TR'))
  })

  it('keeps the waiting placeholder for an Aras package with a barcode only', () => {
    const aras = { ...order, cargoProviderName: 'Aras Kargo', packages: [{ ...order.packages![0], cargoProviderName: 'Aras Kargo', cargoBarcode: '62200000000001' }] } as Order
    const { host } = render(<QueryClientProvider client={new QueryClient()}><ShippingLabelModal item={aras} settings={defaultShippingLabelSettings} format="sticker" onClose={() => undefined} inline detail={detail} /></QueryClientProvider>)
    const text = (host.textContent ?? '').toLocaleUpperCase('tr-TR')
    expect(text).toContain('Takip Numarası Bekleniyor'.toLocaleUpperCase('tr-TR'))
    expect(text).not.toContain('62200000000001')
  })
})
