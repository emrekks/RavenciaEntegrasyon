import { act, useState } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  return { ...original, hubApi: vi.fn(async () => ({})) }
})

// The window's loaders are replaced: each call, the download at opening and the one of a press, gets the same promise, which
// the test settles by hand (no timers). So a press can be made while the download at opening is still on its way.
const gates = vi.hoisted(() => ({ draftApply: vi.fn<() => Promise<unknown>>(), applied: vi.fn<() => Promise<unknown>>() }))
vi.mock('./quick-edit-loaders', () => ({ loadDraftApply: gates.draftApply, loadApplied: gates.applied }))

import { hubApi } from '../../../shared/api'
import { testProduct, testVariant } from '../../../test/product'
import { ProductQuickEditModal } from './ProductQuickEditModal'
import type { QuickEditDraftRow } from './quick-edit-draft'
import * as draftApply from './quick-edit-draft-apply'
import * as appliedText from './quick-edit-applied'

function gate() {
  let open!: (value: unknown) => void
  const promise = new Promise<unknown>(resolve => { open = resolve })
  return { promise, open }
}

const rows: QuickEditDraftRow[] = [{ key: 'b-s', optionSignature: 'Renk:Bej|Beden:S', options: { Renk: 'Bej', Beden: 'S' }, sku: 'SKU-b-s', barcode: '', stock: 3, salePrice: 100, listPrice: 120, costPrice: null }]

let container: HTMLDivElement
let root: Root

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  vi.mocked(hubApi).mockClear()
  gates.draftApply.mockReset().mockResolvedValue(draftApply)
  gates.applied.mockReset().mockResolvedValue(appliedText)
  container = document.createElement('div')
  document.body.append(container)
})

afterEach(() => {
  act(() => root?.unmount())
  container.remove()
})

async function render(element: React.ReactNode) {
  root = createRoot(container)
  await act(async () => { root.render(<QueryClientProvider client={new QueryClient()}><MemoryRouter>{element}</MemoryRouter></QueryClientProvider>) })
}
const click = (element: HTMLElement) => act(async () => { element.click() })
const button = (label: string) => Array.from(document.body.querySelectorAll<HTMLButtonElement>('button')).find(item => item.textContent === label)!
const applyButton = () => document.body.querySelector<HTMLButtonElement>('button[type="submit"][form="product-quick-edit-form"]')!
// Each look is its own act, so what React has to draw is drawn before the next one.
const until = (check: () => void) => vi.waitFor(async () => { await act(async () => undefined); check() })

// Vazgeç or the cross of a window with unapplied work: it asks before closing.
async function askToClose(way: string) {
  await click(way === 'Vazgeç' ? button(way) : document.body.querySelector<HTMLButtonElement>(`button[aria-label="${way}"]`)!)
  await until(() => expect(button('Sil ve Kapat')).toBeTruthy())
}

// The editor's window; its parent takes it away when it closes, as the product editor does.
async function openEditorWindow() {
  const spies = { onApply: vi.fn(), onToggleCustom: vi.fn(), onClose: vi.fn() }
  const channels = [{ connectionId: 'c-ty', name: 'Trendyol', platformCode: 'TRENDYOL', takesListPrice: true, custom: false, onToggleCustom: spies.onToggleCustom }]
  function Editor() {
    const [open, setOpen] = useState(true)
    return open ? <ProductQuickEditModal onClose={() => { spies.onClose(); setOpen(false) }} draft={{ title: 'Gömlek', modelCode: 'MZ070', rows, onApply: spies.onApply, channels, channelPrice: () => ({ list: '180', sale: '150' }) }} /> : null
  }
  await render(<Editor />)
  await click(document.body.querySelector<HTMLButtonElement>('button[aria-label^="Düzenlenen Değer"]')!)
  await click(Array.from(document.body.querySelectorAll<HTMLElement>('[role="option"]')).find(item => item.textContent?.startsWith('Trendyol'))!)
  await click(document.body.querySelector<HTMLInputElement>('input[aria-label="Trendyol özel fiyat"]')!)
  return spies
}

describe('Varyantlara Uygula while its code is still downloading', () => {
  it('is downloaded when the window opens, before any press', async () => {
    await openEditorWindow()
    expect(gates.draftApply).toHaveBeenCalledTimes(1)
  })

  it('applies once however often it is pressed: the editor switch is flipped once', async () => {
    const download = gate()
    gates.draftApply.mockReturnValue(download.promise)
    const spies = await openEditorWindow()
    // Twice before anything is drawn (the button is still on), then once more on the drawn, busy button.
    await act(async () => { applyButton().click(); applyButton().click() })
    expect(applyButton().disabled).toBe(true)
    expect(applyButton().getAttribute('aria-busy')).toBe('true')
    await click(applyButton())
    expect(spies.onApply).not.toHaveBeenCalled()
    download.open(draftApply)
    await until(() => expect(spies.onClose).toHaveBeenCalled())
    expect(spies.onApply).toHaveBeenCalledTimes(1)
    expect(spies.onToggleCustom).toHaveBeenCalledTimes(1)
    expect(spies.onClose).toHaveBeenCalledTimes(1)
  })

  it.each(['Vazgeç', 'Pencereyi Kapat'])('can be closed with %s meanwhile, and the code arriving later applies nothing', async way => {
    const download = gate()
    gates.draftApply.mockReturnValue(download.promise)
    const spies = await openEditorWindow()
    await click(applyButton())
    await askToClose(way)
    await click(button('Sil ve Kapat'))
    expect(document.body.querySelector('.rr-qe-modal')).toBeNull()
    await act(async () => { download.open(draftApply); await download.promise })
    expect(spies.onApply).not.toHaveBeenCalled()
    expect(spies.onToggleCustom).not.toHaveBeenCalled()
    expect(spies.onClose).toHaveBeenCalledTimes(1)
  })

  it.each(['Vazgeç', 'Pencereyi Kapat'])('applies nothing when the code arrives while %s is still asking; a later press applies', async way => {
    const download = gate()
    gates.draftApply.mockReturnValue(download.promise)
    const spies = await openEditorWindow()
    await click(applyButton())
    await askToClose(way)
    await act(async () => { download.open(draftApply); await download.promise })
    expect(spies.onApply).not.toHaveBeenCalled()
    expect(spies.onToggleCustom).not.toHaveBeenCalled()
    expect(spies.onClose).not.toHaveBeenCalled()
    expect(button('Sil ve Kapat')).toBeTruthy()
    expect(applyButton().textContent).toBe('Varyantlara Uygula')
    expect(applyButton().disabled).toBe(false)
    await click(button('Düzenlemeye Dön'))
    expect(spies.onApply).not.toHaveBeenCalled()
    await click(applyButton())
    await until(() => expect(spies.onClose).toHaveBeenCalled())
    expect(spies.onApply).toHaveBeenCalledTimes(1)
    expect(spies.onToggleCustom).toHaveBeenCalledTimes(1)
  })

  it('still applies the press when Düzenlemeye Dön is chosen before the code arrives', async () => {
    const download = gate()
    gates.draftApply.mockReturnValue(download.promise)
    const spies = await openEditorWindow()
    await click(applyButton())
    await askToClose('Vazgeç')
    await click(button('Düzenlemeye Dön'))
    expect(applyButton().textContent).toBe('Uygulanıyor…')
    download.open(draftApply)
    await until(() => expect(spies.onClose).toHaveBeenCalled())
    expect(spies.onApply).toHaveBeenCalledTimes(1)
    expect(spies.onToggleCustom).toHaveBeenCalledTimes(1)
  })

  // jsdom does not act on inert, so this looks for the attribute over every control; the browser does the rest.
  it('takes no input in the table and the fields until the code arrives; closing stays possible', async () => {
    const download = gate()
    gates.draftApply.mockReturnValue(download.promise)
    await openEditorWindow()
    const controls = () => Array.from(document.body.querySelectorAll<HTMLElement>('#product-quick-edit-form :is(input, button), .rr-qe-bar :is(input, button)'))
    const locked = () => controls().filter(control => control.closest('[inert]')).length
    expect(document.body.querySelector('.rr-qe-bar input')).not.toBeNull()
    expect(locked()).toBe(0)
    await click(applyButton())
    expect(locked()).toBe(controls().length)
    expect(button('Vazgeç').closest('[inert]')).toBeNull()
    expect(document.body.querySelector('button[aria-label="Pencereyi Kapat"]')!.closest('[inert]')).toBeNull()
    await act(async () => { download.open(null); await download.promise })
    await until(() => expect(applyButton().disabled).toBe(false))
    expect(locked()).toBe(0)
  })

  it('says so when the download fails, and the next press applies', async () => {
    gates.draftApply.mockResolvedValue(null)
    const spies = await openEditorWindow()
    await click(applyButton())
    await until(() => expect(document.body.querySelector('.rr-m-foot .rr-qe-result')?.textContent).toContain('Hiçbir şey uygulanmadı. Yeniden deneyin; olmazsa pencereyi kapatıp ürünü kaydedin ve sayfayı yenileyin.'))
    expect(spies.onApply).not.toHaveBeenCalled()
    expect(spies.onToggleCustom).not.toHaveBeenCalled()
    expect(applyButton().disabled).toBe(false)
    gates.draftApply.mockResolvedValue(draftApply)
    await click(applyButton())
    await until(() => expect(spies.onClose).toHaveBeenCalled())
    expect(spies.onApply).toHaveBeenCalledTimes(1)
    expect(spies.onToggleCustom).toHaveBeenCalledTimes(1)
  })
})

describe('the loader of that code', () => {
  it('gives null, never a rejection, when the download fails', async () => {
    vi.resetModules()
    vi.doMock('./quick-edit-draft-apply', () => { throw new Error('Failed to fetch dynamically imported module') })
    const { loadDraftApply } = await vi.importActual<typeof import('./quick-edit-loaders')>('./quick-edit-loaders')
    await expect(loadDraftApply()).resolves.toBeNull()
    vi.doUnmock('./quick-edit-draft-apply')
  })

  // Vite announces a failed import() with vite:preloadError before it rejects; the app then asks the server whether a new
  // release is out and reloads. readServerEntry is that question's first step.
  it('never lets a failed download reload the page', async () => {
    vi.resetModules()
    const readServerEntry = vi.fn(async () => '/assets/index-new.js')
    vi.doMock('../../../shared/new-build', () => ({ ownBuildEntry: '/assets/index-old.js', readServerEntry }))
    vi.doMock('./quick-edit-draft-apply', () => {
      window.dispatchEvent(new Event('vite:preloadError', { cancelable: true }))
      throw new Error('Failed to fetch dynamically imported module')
    })
    const { listenForPreloadErrors } = await import('../../../shared/lazy-page')
    const { loadDraftApply } = await vi.importActual<typeof import('./quick-edit-loaders')>('./quick-edit-loaders')
    const stop = listenForPreloadErrors()
    await expect(loadDraftApply()).resolves.toBeNull()
    expect(readServerEntry).not.toHaveBeenCalled()
    stop()
    vi.doUnmock('./quick-edit-draft-apply')
    vi.doUnmock('../../../shared/new-build')
  })
})

describe('Kaydet after Uygula in the saved products window', () => {
  it('starts while the line under the fields is still downloading', async () => {
    const download = gate()
    gates.applied.mockReturnValue(download.promise)
    const variant = (id: string, size: string) => testVariant({ id, sku: `SKU-${id}`, modelCode: 'M1', optionSignature: `Renk:Bej|Beden:${size}`, options: { Renk: 'Bej', Beden: size }, onHand: 3, available: 3, inventoryVersion: 1, currency: 'TRY', platformStatuses: [], defaultListPrice: 500, defaultSalePrice: 450, version: 1 })
    const product = testProduct({ id: 'p1', title: 'Gömlek', modelCode: 'M1', activePlatforms: [], totalStock: 6, variants: [variant('v1', 'S'), variant('v2', 'XL')] })
    await render(<ProductQuickEditModal products={[product]} onClose={() => undefined} />)
    await click(document.body.querySelector<HTMLInputElement>('.rr-pc-chip-all input')!)
    await until(() => expect(document.body.querySelector('.rr-qe-bar')).not.toBeNull())
    const amount = document.body.querySelector<HTMLInputElement>('input[aria-label="Miktar (Adet)"]')!
    await act(async () => {
      Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(amount, '9')
      amount.dispatchEvent(new Event('input', { bubbles: true }))
    })
    await click(button('Uygula'))
    await click(button('Kaydet'))
    const confirm = () => Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="alertdialog"] button')).find(item => item.textContent === 'Kaydet')!
    await click(confirm())
    await until(() => expect(hubApi).toHaveBeenCalled())
    await act(async () => { download.open(appliedText); await download.promise })
  })
})
