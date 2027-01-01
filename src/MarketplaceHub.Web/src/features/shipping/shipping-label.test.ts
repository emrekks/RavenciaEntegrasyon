import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { setStorageScope } from '../../shared/storage-scope'
import { addressBlockFields, defaultShippingLabelSettings, loadPrintedShippingLabels, markShippingLabelPrinted, normalizeShippingLabelSettings, shippingLabelPageCss, unmarkShippingLabelPrinted } from './shipping-label'

describe('printed shipping labels (WEB-ALTYAPI-5)', () => {
  beforeEach(() => setStorageScope('tenant-a', 'user-1'))
  afterEach(() => { setStorageScope(null, null); localStorage.clear() })

  it('keeps the printed keys as a bounded recent list and still reads an old plain list', () => {
    localStorage.setItem('ravencia.printedShippingLabels', JSON.stringify(['old:a4']))
    expect(loadPrintedShippingLabels()).toEqual(['old:a4'])

    expect(markShippingLabelPrinted('o1', 'sticker')).toBe('o1:sticker')
    expect(markShippingLabelPrinted('o1', 'sticker')).toBe('o1:sticker')
    expect(loadPrintedShippingLabels()).toEqual(['old:a4', 'o1:sticker'])
    const stored = JSON.parse(localStorage.getItem('ravencia.printedShippingLabels@tenant-a') ?? '[]') as Array<{ key: string; at: number }>
    expect(stored.map(entry => entry.key)).toEqual(['o1:sticker'])
    expect(stored.every(entry => Number.isFinite(entry.at))).toBe(true)
    // A colleague at the same desk sees them.
    setStorageScope('tenant-a', 'user-2')
    expect(loadPrintedShippingLabels()).toEqual(['old:a4', 'o1:sticker'])
  })

  it('another account on the same browser sees none of them and removes none of them', () => {
    localStorage.setItem('ravencia.printedShippingLabels', JSON.stringify(['old:a4']))
    markShippingLabelPrinted('o1', 'sticker')
    setStorageScope('tenant-b', 'user-9')
    expect(loadPrintedShippingLabels()).toEqual([])
    unmarkShippingLabelPrinted('old', 'a4')
    unmarkShippingLabelPrinted('o1', 'sticker')

    setStorageScope('tenant-a', 'user-1')
    expect(loadPrintedShippingLabels()).toEqual(['old:a4', 'o1:sticker'])
    unmarkShippingLabelPrinted('old', 'a4')
    expect(loadPrintedShippingLabels()).toEqual(['o1:sticker'])
  })
})

describe('shipping label settings', () => {
  it('preserves multiple barcode blocks with distinct ids', () => {
    const trackingBarcode = defaultShippingLabelSettings.layout.sticker.find(block => block.kind === 'trackingBarcode')!
    const settings = normalizeShippingLabelSettings({
      layout: {
        a4: defaultShippingLabelSettings.layout.a4,
        sticker: [trackingBarcode, { ...trackingBarcode, id: 'trackingBarcode-2', position: { x: 8, y: 22, width: 84, height: 18 } }]
      }
    })

    expect(settings.layout.sticker.filter(block => block.kind === 'trackingBarcode')).toHaveLength(2)
    expect(settings.layout.sticker.map(block => block.id)).toEqual(['trackingBarcode', 'trackingBarcode-2'])
  })
})

// C4: the designer lets a short block stand at 95% of the height; saving pulled it back to 92%.
it.each([[94, 94], [500, 95]])('a block placed at %d of the label height (100) is kept at %d', (y, kept) => {
  const block = { ...defaultShippingLabelSettings.layout.a4[0], position: { x: 0, y, width: 90, height: 5 } }
  expect(normalizeShippingLabelSettings({ layout: { a4: [block], sticker: [] } }).layout.a4[0].position).toMatchObject({ y: kept })
})

describe('a turned block (L54-07)', () => {
  const block = defaultShippingLabelSettings.layout.a4[0]
  const saved = (rotation: number) => normalizeShippingLabelSettings({ layout: { a4: [{ ...block, rotation, position: { x: -20, y: 40, width: 90, height: 10 } }], sticker: [] } }).layout.a4[0]
  it('keeps the degrees it was turned to and its place, which its turned outline decides', () => {
    expect(saved(30)).toMatchObject({ rotation: 30, position: { x: -20, y: 40, width: 90, height: 10 } })
    expect(saved(90).rotation).toBe(90)
    expect(saved(-30).rotation).toBe(330)
    expect(saved(0)).toMatchObject({ rotation: 0, position: { x: 0 } })
  })
})

describe('shipping label address block', () => {
  it('prints the recipient name before the address', () => {
    expect(addressBlockFields(['address', 'customerName'])).toEqual(['customerName', 'address'])
    expect(addressBlockFields([])).toEqual(['customerName', 'address'])
    expect(addressBlockFields(['address'])).toEqual(['address'])
  })

  it('sizes the printed page to the sticker', () => {
    expect(shippingLabelPageCss('sticker', { stickerWidthMm: 100, stickerHeightMm: 150 })).toContain('size: 100mm 150mm')
    expect(shippingLabelPageCss('a4', { stickerWidthMm: 100, stickerHeightMm: 150 })).toContain('size: A4 portrait')
  })
})
