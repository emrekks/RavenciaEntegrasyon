import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { code128Modules, defaultShippingLabelSettings, normalizeShippingLabelSettings, type ShippingLabelBlock } from './shipping-label'
import { shippingLabelLayoutIssues, shippingLabelBarHeightMm, shippingLabelMaximumBarHeightMm, shippingLabelMaximumModuleMm, shippingLabelMinimumModuleMm, shippingLabelModuleMm, shippingLabelQuietZoneModules } from './shipping-label-layout'
import { ShippingLabelFit, largestHoldingSize, shippingLabelFitMaximumPx, shippingLabelFitMinimumPx, shippingLabelFitRange, ShippingLabelBlockBody, ShippingLabelSurface, type ShippingLabelValues } from './ShippingLabelSurface'

// Sample values only: no real order's data.
const values: ShippingLabelValues = {
  trackingNumber: '73300000000000001',
  packageNumber: '4290000002',
  orderNumber: '11700000009',
  customerName: 'Örnek Alıcı',
  address: 'Örnek Mah. Deneme Sok. No:1\nMerkez / İzmir',
  cargoProvider: 'Trendyol Express',
  senderName: 'Ravencia',
  senderAddress: '',
  customerEmail: 'musteri@example.com'
}
const sender: ShippingLabelBlock = { id: 'sender', kind: 'sender', title: 'Gönderici', fields: ['cargoProvider', 'senderName'], align: 'left', text: '' }

let container: HTMLDivElement
let root: Root
beforeEach(() => { container = document.createElement('div'); document.body.append(container); root = createRoot(container) })
afterEach(() => { act(() => root.unmount()); container.remove() })

function draw(block: ShippingLabelBlock) {
  act(() => root.render(<div className="lbl-sheet"><ShippingLabelBlockBody block={block} values={values} showCustomerPhone /></div>))
  return container.querySelector<HTMLElement>('.lbl-body')!
}
const fieldTexts = (element: Element) => Array.from(element.querySelectorAll('.lbl-field')).map(field => Array.from(field.children).map(part => `${part.className}:${part.textContent}`))

describe('shipping label block layout', () => {
  it('draws a block saved before the layout options exactly as before: caption above value, one field a row', () => {
    const body = draw(sender)
    expect(body.className).toBe('lbl-body')
    expect(body.querySelector('.lbl-row')).toBeNull()
    expect(Array.from(body.children).every(child => child.classList.contains('lbl-field'))).toBe(true)
    expect(fieldTexts(body)).toEqual([['lbl-caption:Kargo Firması', 'lbl-value:Trendyol Express'], ['lbl-caption:Gönderici Adı', 'lbl-value:Ravencia']])
  })

  it('Başlık Yanında with two fields a row puts "Kargo Firması: …" and "Gönderici Adı: …" on one row', () => {
    const body = draw({ ...sender, captionStyle: 'beside', fieldsPerRow: 2 })
    expect(body.classList.contains('is-inline')).toBe(true)
    const rows = body.querySelectorAll<HTMLElement>('.lbl-row')
    expect(rows).toHaveLength(1)
    expect(rows[0].style.getPropertyValue('--lbl-cols')).toBe('2')
    expect(fieldTexts(rows[0])).toEqual([['lbl-caption:Kargo Firması', 'lbl-value:Trendyol Express'], ['lbl-caption:Gönderici Adı', 'lbl-value:Ravencia']])
  })

  it('an older Tek Satır block still draws its captions beside the values', () => {
    expect(draw({ ...sender, inline: true }).classList.contains('is-inline')).toBe(true)
    expect(draw({ ...sender, inline: true, captionStyle: 'above' }).classList.contains('is-inline')).toBe(false)
  })

  it('Başlıksız drops the captions and the block title; Büyük Harf writes the text in Turkish capitals; Çerçeve frames it', () => {
    const body = draw({ id: 'address', kind: 'address', title: 'Teslimat Adresi', fields: ['customerName', 'address'], align: 'left', text: '', captionStyle: 'none', boxed: true, uppercase: true })
    expect(body.querySelector('.lbl-title')).toBeNull()
    expect(body.querySelector('.lbl-caption')).toBeNull()
    expect(fieldTexts(body)).toEqual([['lbl-value:ÖRNEK ALICI']])
    expect(Array.from(body.querySelectorAll('.lbl-lines > span')).map(line => line.textContent)).toEqual(['ÖRNEK MAH. DENEME SOK. NO:1', 'MERKEZ / İZMİR'])
    // a framed block fits its text to the frame unless told otherwise
    expect(body.className).toBe('lbl-body is-boxed is-upper is-fit')
    expect(draw({ ...sender, boxed: true, fitText: false }).className).toBe('lbl-body is-boxed')
  })

  it('every barcode shows its number, upright or turned; only barcodeText false hides it', () => {
    const barcode: ShippingLabelBlock = { id: 'b', kind: 'trackingBarcode', title: 'Takip Barkodu', fields: ['trackingNumber'], align: 'center', text: '' }
    expect(draw(barcode).querySelector('.lbl-barcode-text')?.textContent).toBe(values.trackingNumber)
    expect(draw({ ...barcode, rotation: 90 }).querySelector('.lbl-barcode-text')?.textContent).toBe(values.trackingNumber)
    expect(draw({ ...barcode, rotation: 90, barcodeText: true }).querySelector('.lbl-barcode-text')).not.toBeNull()
    expect(draw({ ...barcode, barcodeText: false }).querySelector('.lbl-barcode-text')).toBeNull()
  })

  it('keeps a title and barcode out of the row grid; three a row groups the fields that follow each other', () => {
    const body = draw({ id: 'c', kind: 'custom', title: 'Bilgi', fields: ['orderNumber', 'cargoProvider', 'senderName', 'customerEmail'], align: 'left', text: '', fieldsPerRow: 3 })
    expect(Array.from(body.children).map(child => child.className)).toEqual(['lbl-title', 'lbl-row'])
    expect(body.querySelector('.lbl-row')!.children).toHaveLength(4)
  })

  it('the print draws the same layout as the designer: one renderer for both', () => {
    const settings = normalizeShippingLabelSettings({
      ...defaultShippingLabelSettings,
      layout: { a4: defaultShippingLabelSettings.layout.a4, sticker: [{ ...sender, captionStyle: 'beside', fieldsPerRow: 2, position: { x: 3, y: 3, width: 94, height: 10 } }] }
    })
    act(() => root.render(<ShippingLabelSurface settings={settings} format="sticker" values={values} />))
    const row = container.querySelector('.shipping-label-print-surface .lbl-body.is-inline .lbl-row')!
    expect(fieldTexts(row)).toEqual([['lbl-caption:Kargo Firması', 'lbl-value:Trendyol Express'], ['lbl-caption:Gönderici Adı', 'lbl-value:Ravencia']])
  })
})

describe('label scaled to the space', () => {
  it('scales with a transform on a box of the scaled size, never CSS zoom (zoom re-wraps the text the fit measured at 100%)', () => {
    act(() => root.render(<ShippingLabelFit widthMm={100} heightMm={100}><span>x</span></ShippingLabelFit>))
    const inner = container.querySelector<HTMLElement>('.lbl-fit-inner')!
    const scaled = container.querySelector<HTMLElement>('.lbl-fit-scaled')!
    expect(inner.style.zoom).toBe('')
    expect(scaled.style.zoom).toBe('')
    expect(inner.style.getPropertyValue('--lbl-fit-scale')).not.toBe('')
    expect(scaled.textContent).toBe('x')
  })
})

describe('text fitted to its frame', () => {
  it('finds the largest whole size that holds, the floor when none does, and the ceiling when all do', () => {
    expect(largestHoldingSize(size => size <= 15, 8, 18)).toBe(15)
    expect(largestHoldingSize(() => false, 8, 18)).toBe(8)
    expect(largestHoldingSize(() => true, 8, 18)).toBe(18)
  })

  it('a framed block shrinks to its frame even with Yazıyı Kutuya Sığdır off, never past the size set; an unframed one is left as set', () => {
    const framed: ShippingLabelBlock = { ...sender, boxed: true }
    expect(shippingLabelFitRange({ ...framed, fitText: false, fontSize: 17 })).toEqual({ min: shippingLabelFitMinimumPx, max: 17 })
    expect(shippingLabelFitRange({ ...framed, fitText: false, fontSize: 12 })).toEqual({ min: shippingLabelFitMinimumPx, max: 12 })
    expect(shippingLabelFitRange(framed)).toEqual({ min: shippingLabelFitMinimumPx, max: shippingLabelFitMaximumPx })
    expect(shippingLabelFitRange({ ...sender, fitText: false })).toBeNull()
    expect(shippingLabelFitRange({ ...sender, fitText: true })).toEqual({ min: shippingLabelFitMinimumPx, max: shippingLabelFitMaximumPx })
  })
})

describe('shipping label settings keep older designs', () => {
  it('stores the layout options only when set and drops unknown values', () => {
    const [
      plain,
      set,
      wrong
    ] = normalizeShippingLabelSettings({
      layout: { sticker: [sender, { ...sender, id: 's2', captionStyle: 'none', fieldsPerRow: 3, boxed: true, uppercase: true }, { ...sender, id: 's3', captionStyle: 'sideways', fieldsPerRow: 5, boxed: 'yes' }] }
    }).layout.sticker
    expect(['captionStyle', 'fieldsPerRow', 'boxed', 'uppercase'].some(key => key in plain)).toBe(false)
    expect(set).toMatchObject({ captionStyle: 'none', fieldsPerRow: 3, boxed: true, uppercase: true })
    expect(['captionStyle', 'fieldsPerRow', 'boxed', 'uppercase'].some(key => key in wrong)).toBe(false)
  })

  it('keeps an upright block on the paper as before, and lets a turned block’s own box start off it', () => {
    const [
      upright,
      turned
    ] = normalizeShippingLabelSettings({
      layout: { sticker: [{ ...sender, position: { x: -5, y: 90, width: 60, height: 30 } }, { ...sender, id: 't', rotation: 90, position: { x: -20, y: 36, width: 60, height: 19 } }] }
    }).layout.sticker
    expect(upright.position).toEqual({ x: 0, y: 90, width: 60, height: 10 })
    expect(turned.position).toEqual({ x: -20, y: 36, width: 60, height: 19 })
  })

  it('the sticker default is the Trendyol Express layout on a 100 x 100 mm sticker, with a turned side barcode', () => {
    expect(defaultShippingLabelSettings.stickerWidthMm).toBe(100)
    expect(defaultShippingLabelSettings.stickerHeightMm).toBe(100)
    const sticker = defaultShippingLabelSettings.layout.sticker
    expect(sticker.map(block => block.id)).toEqual(['trackingBarcode', 'address', 'recipient', 'orderInfo', 'trackingBarcodeSide'])
    expect(sticker.find(block => block.id === 'trackingBarcodeSide')).toMatchObject({ kind: 'trackingBarcode', rotation: 90 })
    expect(sticker.filter(block => block.boxed).map(block => block.id)).toEqual(['address', 'recipient'])
    // Both barcodes are wide enough to scan: the turned one's bars run along its own 49 mm width.
    expect(shippingLabelLayoutIssues(sticker, { width: 100, height: 100 }, { trackingNumber: values.trackingNumber })).toEqual([])
    // It survives the settings' own normalizing unchanged.
    expect(normalizeShippingLabelSettings(defaultShippingLabelSettings).layout.sticker).toEqual(sticker)
  })
})

describe('shipping label barcodes', () => {
  const sticker = defaultShippingLabelSettings
  const drawSticker = () => {
    act(() => root.render(<ShippingLabelSurface settings={sticker} format="sticker" values={values} />))
    return Array.from(container.querySelectorAll<HTMLElement>('.lbl-barcode'))
  }
  // The bars read back from the drawn path: runs of modules, the way a scanner sees the symbol.
  const readModules = (barcode: HTMLElement) => {
    const modules = Number(barcode.querySelector('svg')!.getAttribute('viewBox')!.split(' ')[2])
    const bars = Array<boolean>(modules).fill(false)
    for (const match of barcode.querySelector('path')!.getAttribute('d')!.matchAll(/M(\d+) 0h(\d+)/g)) for (let at = Number(match[1]); at < Number(match[1]) + Number(match[2]); at++) bars[at] = true
    return bars
  }

  it('the upright and the turned barcode both print their value, with the same module width and the quiet zones', () => {
    const [top, side] = drawSticker()
    expect(drawSticker()).toHaveLength(2)
    for (const barcode of [top, side]) {
      expect(barcode.querySelector('.lbl-barcode-text')?.textContent).toBe(values.trackingNumber)
      const bars = readModules(barcode)
      expect(bars).toEqual([...Array<boolean>(shippingLabelQuietZoneModules).fill(false), ...code128Modules(values.trackingNumber), ...Array<boolean>(shippingLabelQuietZoneModules).fill(false)])
      expect(barcode.querySelector('svg')!.style.width).toContain('var(--lbl-module')
    }
    const widths = [top, side].map(barcode => barcode.querySelector('svg')!.style.width)
    expect(widths[0]).toBe(widths[1])
    const moduleMm = parseFloat(container.querySelector<HTMLElement>('.lbl-sheet')!.style.getPropertyValue('--lbl-module'))
    // fits the tightest block (the turned one, 49 mm), scannable, never stretched past the cap
    expect(moduleMm).toBeGreaterThanOrEqual(shippingLabelMinimumModuleMm)
    expect(moduleMm).toBeLessThanOrEqual(shippingLabelMaximumModuleMm)
    expect(moduleMm * readModules(top).length).toBeLessThanOrEqual(49 - 3)
  })

  it('the two barcodes are twins: one bar height, one number line, the side one is the top one turned', () => {
    const [top, side] = drawSticker()
    expect(top.querySelector('svg')!.style.height).toBe(side.querySelector('svg')!.style.height)
    expect(top.querySelector('svg')!.getAttribute('viewBox')).toBe(side.querySelector('svg')!.getAttribute('viewBox'))
    expect(top.querySelector('.lbl-barcode-text')!.textContent).toBe(side.querySelector('.lbl-barcode-text')!.textContent)
    expect((top.closest('.lbl-block') as HTMLElement).style.transform).toBe('')
    expect((side.closest('.lbl-block') as HTMLElement).style.transform).toBe('rotate(90deg)')
    const blocks = sticker.layout.sticker.filter(block => block.kind === 'trackingBarcode')
    expect(blocks[0].position!.height).toBe(blocks[1].position!.height)
    const bar = parseFloat(container.querySelector<HTMLElement>('.lbl-sheet')!.style.getPropertyValue('--lbl-bar-height'))
    expect(bar).toBeGreaterThanOrEqual(12)
    expect(bar).toBe(shippingLabelBarHeightMm(sticker.layout.sticker, { width: 100, height: 100 }, () => values.trackingNumber))
    // the margins to the label's edge are equal: top block 2 mm from the top, turned block 2 mm from the right
    expect(blocks[0].position!.y).toBe(2)
    expect(100 - (blocks[1].position!.x + blocks[1].position!.width / 2 + blocks[1].position!.height / 2)).toBe(2)
    // a stored layout with a smaller block on one barcode: the smaller block decides, both stay equal and never above the cap
    const small = sticker.layout.sticker.map(block => block.id === 'trackingBarcodeSide' ? { ...block, position: { ...block.position!, height: 14 } } : block)
    expect(shippingLabelBarHeightMm(small, { width: 100, height: 100 }, () => values.trackingNumber)).toBeCloseTo(14 - 3 - 3.98, 5)
    expect(shippingLabelBarHeightMm(defaultShippingLabelSettings.layout.a4, { width: 194, height: 280 }, () => values.trackingNumber)).toBe(shippingLabelMaximumBarHeightMm)
  })

  it('a lone barcode is drawn at its natural width, not stretched to its block', () => {
    const block: ShippingLabelBlock = { id: 'b', kind: 'trackingBarcode', title: 'Takip Barkodu', fields: ['trackingNumber'], align: 'center', text: '', position: { x: 3, y: 2, width: 94, height: 17 } }
    expect(shippingLabelModuleMm([block], { width: 100, height: 100 }, () => values.trackingNumber)).toBe(shippingLabelMaximumModuleMm)
    expect(shippingLabelModuleMm([block], { width: 100, height: 100 }, () => undefined)).toBeNull()
    // a narrow block scales it down, uniformly, to what fits
    expect(shippingLabelModuleMm([{ ...block, position: { ...block.position!, width: 30 } }], { width: 100, height: 100 }, () => values.trackingNumber)).toBeCloseTo((30 - 3) / (code128Modules(values.trackingNumber).length + 20), 5)
  })
})
