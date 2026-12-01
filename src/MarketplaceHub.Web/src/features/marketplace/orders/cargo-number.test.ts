import { describe, expect, it } from 'vitest'
import { cargoNumber, labelCargoNumber } from './cargo-number'

describe('cargo number of an order row', () => {
  it('shows the cargo barcode Hepsiburada gave an Open package before any tracking number', () => {
    expect(cargoNumber({ cargoTrackingNumber: null, cargoBarcode: '62700000000002' })).toEqual({ value: '62700000000002', isBarcode: true })
  })

  it('lets the tracking number win once it comes, also when it differs from the barcode', () => {
    expect(cargoNumber({ cargoTrackingNumber: '6520000000001', cargoBarcode: '62200000000001' })).toEqual({ value: '6520000000001', isBarcode: false })
    expect(cargoNumber({ cargoTrackingNumber: null, cargoBarcode: '62200000000001' }, '6520000000001')).toEqual({ value: '6520000000001', isBarcode: false })
  })

  it('gives nothing when the marketplace gave neither, so the waiting text stays', () => {
    expect(cargoNumber({ cargoTrackingNumber: null, cargoBarcode: null })).toBeNull()
    expect(cargoNumber({ cargoTrackingNumber: ' ', cargoBarcode: '' })).toBeNull()
    expect(cargoNumber(undefined)).toBeNull()
  })
})

describe('cargo number the sticker scans', () => {
  it('scans the hepsiJET cargo barcode before the tracking number comes', () => {
    expect(labelCargoNumber({ cargoTrackingNumber: null, cargoBarcode: '6275429000000117', cargoProviderName: 'hepsiJET' })).toBe('6275429000000117')
    expect(labelCargoNumber({ cargoTrackingNumber: null, cargoBarcode: '6275429000000117', cargoProviderName: null }, null, 'HEPSIJET')).toBe('6275429000000117')
  })

  it('gives nothing for an Aras or unknown carrier package with a barcode only', () => {
    expect(labelCargoNumber({ cargoTrackingNumber: null, cargoBarcode: '62200000000001', cargoProviderName: 'Aras Kargo' })).toBeNull()
    expect(labelCargoNumber({ cargoTrackingNumber: null, cargoBarcode: '62200000000001', cargoProviderName: null })).toBeNull()
  })

  it('scans the tracking number for any carrier once it comes', () => {
    expect(labelCargoNumber({ cargoTrackingNumber: '6520000000001', cargoBarcode: '62200000000001', cargoProviderName: 'Aras Kargo' })).toBe('6520000000001')
    expect(labelCargoNumber({ cargoTrackingNumber: '7330000000001', cargoBarcode: null, cargoProviderName: 'Trendyol Express' })).toBe('7330000000001')
    expect(labelCargoNumber({ cargoTrackingNumber: null, cargoBarcode: '6275429000000117', cargoProviderName: 'hepsiJET' }, '6275429000000999')).toBe('6275429000000999')
  })
})
