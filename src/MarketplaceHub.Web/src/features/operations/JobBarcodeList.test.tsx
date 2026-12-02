// @vitest-environment jsdom
import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { JobBarcodeList } from './JobBarcodeList'
import { groupBarcodes } from './job-barcode-groups'

;(globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true
let container: HTMLDivElement
let root: Root
beforeEach(() => { container = document.createElement('div'); document.body.append(container); root = createRoot(container) })
afterEach(() => { act(() => root.unmount()); container.remove() })

const barcodes = Array.from({ length: 20 }, (_, index) => `869${String(index).padStart(4, '0')}`)
const models = barcodes.map((barcode, index) => ({ barcode, modelCode: index < 14 ? 'MZ1' : index < 19 ? 'MZ2' : null, productTitle: index < 14 ? 'Bluz' : null, optionSignature: index % 2 ? 'Renk: Siyah | Beden: M' : 'Renk: Beyaz | Beden: S' }))
const type = async (input: HTMLInputElement, value: string) => {
  await act(async () => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, value)
    input.dispatchEvent(new Event('input', { bubbles: true }))
  })
}

describe('JobBarcodeList', () => {
  it('groups a long list by the server-given model, closed by default, the unknown ones apart', () => {
    act(() => root.render(<JobBarcodeList barcodes={barcodes} models={models} />))
    expect(container.querySelector('.jobs-barcodes-bar b')?.textContent).toBe('20 barkod · 3 model')
    const rows = Array.from(container.querySelectorAll('.jobs-barcode-group > button'))
    expect(rows.map(row => row.querySelector('strong')?.textContent)).toEqual(['MZ1', 'MZ2', 'Model Bilinmiyor'])
    expect(rows.map(row => row.getAttribute('aria-expanded'))).toEqual(['false', 'false', 'false'])
    expect(rows[0].textContent).toContain('14 barkod')
    expect(container.querySelectorAll('code')).toHaveLength(0)
    act(() => (rows[0] as HTMLElement).click())
    expect(rows[0].getAttribute('aria-expanded')).toBe('true')
    expect(container.querySelectorAll('code')).toHaveLength(14)
    expect(Array.from(container.querySelectorAll('.jobs-barcode-body small')).map(label => label.textContent)).toEqual(['Beyaz', 'Siyah'])
  })

  it('searches by barcode or model code and opens what matches', async () => {
    act(() => root.render(<JobBarcodeList barcodes={barcodes} models={models} />))
    const input = container.querySelector<HTMLInputElement>('.jobs-barcodes-search')!
    await type(input, 'mz2')
    expect(container.querySelectorAll('.jobs-barcode-group')).toHaveLength(1)
    expect(container.querySelectorAll('code')).toHaveLength(5)
    await type(input, '8690003')
    expect(container.querySelectorAll('code')).toHaveLength(1)
    await type(input, 'yok')
    expect(container.textContent).toContain('Eşleşen barkod yok.')
  })

  it('shows twelve barcodes or fewer as chips with no grouping, search or copy', () => {
    act(() => root.render(<JobBarcodeList barcodes={barcodes.slice(0, 12)} models={models} />))
    expect(container.querySelectorAll('code')).toHaveLength(12)
    expect(container.querySelector('.jobs-barcode-group')).toBeNull()
    expect(container.querySelector('.jobs-barcodes-search')).toBeNull()
  })

  it('lists plain chips with search when the server knows no model, never guessing groups', () => {
    act(() => root.render(<JobBarcodeList barcodes={barcodes} models={null} />))
    expect(container.querySelector('.jobs-barcodes-bar b')?.textContent).toBe('20 barkod')
    expect(container.querySelector('.jobs-barcode-group')).toBeNull()
    expect(container.querySelectorAll('code')).toHaveLength(20)
    expect(groupBarcodes(barcodes, [])).toBeNull()
  })

  it('copies every barcode, one per line', async () => {
    const writeText = vi.fn(async () => undefined)
    Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true })
    act(() => root.render(<JobBarcodeList barcodes={barcodes} models={models} />))
    await act(async () => { container.querySelector<HTMLButtonElement>('.jobs-barcodes-copy')!.click() })
    expect(writeText).toHaveBeenCalledWith(barcodes.join('\n'))
    expect(container.querySelector('.jobs-barcodes-copy')?.textContent).toBe('Kopyalandı')
  })
})
