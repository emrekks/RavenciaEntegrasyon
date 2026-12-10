import { describe, expect, it } from 'vitest'
import { shippingLabelAddressLines } from '../../shipping'
import { labelPersonalData, loadOrderLabelDetails, snapshotLabelAddress, type OrderLabelDetail } from './shipping-label-data'

const listAddress = { fullName: 'Liste Adı', fullAddress: 'Liste adresi', address1: null, address2: null, neighborhood: null, district: null, city: 'Ankara', postalCode: null, countryCode: 'TR', isDeliveryPoint: false, deliveryPointType: null }
const detailAddress = { ...listAddress, fullAddress: 'Detay adresi', city: 'İzmir' }

describe('shipping label personal data', () => {
  it('prints the e-mail, name and address from the order detail', () => {
    const detail: OrderLabelDetail = { id: 'o1', customerName: 'Ayşe Yılmaz', customerEmail: ' ayse@example.com ', shipmentAddress: detailAddress }

    expect(labelPersonalData({ customerName: 'Liste Adı', shipmentAddress: listAddress }, detail)).toEqual({ customerName: 'Ayşe Yılmaz', shipmentAddress: detailAddress, customerEmail: 'ayse@example.com' })
  })

  it('keeps the list name and address when the detail has none, and never invents an e-mail', () => {
    const detail: OrderLabelDetail = { id: 'o1', customerName: '—', customerEmail: null, shipmentAddress: null }

    expect(labelPersonalData({ customerName: 'Liste Adı', shipmentAddress: listAddress }, detail)).toEqual({ customerName: 'Liste Adı', shipmentAddress: listAddress, customerEmail: '—' })
    expect(labelPersonalData({ customerName: 'Liste Adı', shipmentAddress: null }, undefined).customerEmail).toBe('—')
  })

  it('reads each selected order once, a few at a time', async () => {
    let running = 0
    let peak = 0
    const requested: string[] = []
    const details = await loadOrderLabelDetails(['a', 'b', 'c', 'a', 'd', 'e', 'f'], async id => {
      requested.push(id)
      running++
      peak = Math.max(peak, running)
      await new Promise(resolve => setTimeout(resolve, 5))
      running--
      return { id, customerName: `Alıcı ${id}`, customerEmail: `${id}@example.com` }
    }, 3)

    expect(requested.sort()).toEqual(['a', 'b', 'c', 'd', 'e', 'f'])
    expect(peak).toBe(3)
    expect(details.get('e')?.customerEmail).toBe('e@example.com')
  })
})

describe('the label address from a Hepsiburada snapshot', () => {
  const standard = { fullName: 'Deniz Örnek', fullAddress: null, address1: null, address2: null, neighborhood: null, district: 'Çiçekli', city: 'Ankara', postalCode: '06000', countryCode: 'TR', isDeliveryPoint: false, deliveryPointType: null }
  const snapshot = JSON.stringify({ address: 'Lale Sok. No:5 D:2 Çiçekli Yenimahalle ANKARA', district: 'Çiçekli', town: 'Yenimahalle', city: 'Ankara', postalCode: '06000' })

  it('reads the street, the mahalle and the ilçe the standard keys miss', () => {
    const address = snapshotLabelAddress(standard, snapshot)
    expect(address).toMatchObject({ address1: 'Lale Sok. No:5 D:2', neighborhood: 'Çiçekli', district: 'Yenimahalle', city: 'Ankara' })
    expect(shippingLabelAddressLines(address)).toEqual(['Lale Sok. No:5 D:2', 'Çiçekli', 'Yenimahalle / Ankara'])
  })

  it('takes the snapshot through the detail and builds the address when the detail has none', () => {
    const detail: OrderLabelDetail = {
      id: 'o1',
      customerName: 'Deniz Örnek',
      customerEmail: null,
      shipmentAddress: null,
      shipmentAddressJson: JSON.stringify({ shippingAddressDetail: 'Gül Cad. 7/3, Merkez / Kadıköy / İstanbul', shippingDistrict: 'Merkez', shippingTown: 'Kadıköy', shippingCity: 'İstanbul', recipientName: 'Deniz Örnek' })
    }
    const address = labelPersonalData({ customerName: 'Liste Adı', shipmentAddress: null }, detail).shipmentAddress
    expect(shippingLabelAddressLines(address)).toEqual(['Gül Cad. 7/3', 'Merkez', 'Kadıköy / İstanbul'])
  })

  it('keeps the whole text when the place names are not at its end', () => {
    expect(snapshotLabelAddress(standard, JSON.stringify({ address: 'Yenimahalle Lale Sok. No:5', town: 'Yenimahalle', city: 'Ankara' }))?.address1).toBe('Yenimahalle Lale Sok. No:5')
  })

  it('leaves an address that has its street (Trendyol, n11, Pazarama, PTT AVM) and a bad snapshot alone', () => {
    const trendyol = { ...standard, fullAddress: 'Atatürk Cad. No:1   Çiçekli Ankara', address1: 'Atatürk Cad. No:1' }
    expect(snapshotLabelAddress(trendyol, JSON.stringify({ address: 'başka', town: 'Başka' }))).toBe(trendyol)
    expect(snapshotLabelAddress(standard, 'not json')).toBe(standard)
    expect(snapshotLabelAddress(standard, '{}')).toBe(standard)
    expect(snapshotLabelAddress(null, null)).toBeNull()
  })
})
