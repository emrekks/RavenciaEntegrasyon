import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { QuickEditDraftRow } from './quick-edit-draft'

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  return { ...original, hubApi: vi.fn(async (path: string) => { throw new Error(`Test API fixture does not handle ${path}`) }) }
})

// The code Varyantlara Uygula downloads, held back or failed by each test (no timers: the test lets it arrive).
const applyModule = './quick-edit-draft-apply'
const actualApply = () => vi.importActual<typeof import('./quick-edit-draft-apply')>(applyModule)

const rows: QuickEditDraftRow[] = [{ key: 'b-s', optionSignature: 'Renk:Bej|Beden:S', options: { Renk: 'Bej', Beden: 'S' }, sku: 'SKU-b-s', barcode: '', stock: 3, salePrice: 100, listPrice: 120, costPrice: null }]

let container: HTMLDivElement
let root: Root

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  vi.resetModules()
  container = document.createElement('div')
  document.body.append(container)
})

afterEach(() => {
  act(() => root?.unmount())
  container.remove()
  vi.doUnmock(applyModule)
})

async function mount() {
  const { ProductQuickEditModal } = await import('./ProductQuickEditModal')
  const spies = { onApply: vi.fn(), onToggleCustom: vi.fn(), onClose: vi.fn() }
  const channels = [{ connectionId: 'c-ty', name: 'Trendyol', platformCode: 'TRENDYOL', takesListPrice: true, custom: false, onToggleCustom: spies.onToggleCustom }]
  root = createRoot(container)
  await act(async () => {
    root.render(<QueryClientProvider client={new QueryClient()}><MemoryRouter><ProductQuickEditModal onClose={spies.onClose} draft={{ title: 'Gömlek', modelCode: 'MZ070', rows, onApply: spies.onApply, channels, channelPrice: () => ({ list: '180', sale: '150' }) }} /></MemoryRouter></QueryClientProvider>)
  })
  return spies
}

const click = (element: HTMLElement) => act(async () => { element.click() })
const applyButton = () => document.body.querySelector<HTMLButtonElement>('button[type="submit"][form="product-quick-edit-form"]')!
// Each look is its own act, so what React has to draw is drawn before the next one.
const until = (check: () => void) => vi.waitFor(async () => { await act(async () => undefined); check() })

async function flipTrendyolOwnPrice() {
  await click(document.body.querySelector<HTMLButtonElement>('button[aria-label^="Düzenlenen Değer"]')!)
  await click(Array.from(document.body.querySelectorAll<HTMLElement>('[role="option"]')).find(item => item.textContent?.startsWith('Trendyol'))!)
  await click(document.body.querySelector<HTMLInputElement>('input[aria-label="Trendyol özel fiyat"]')!)
}

describe('Varyantlara Uygula while its code is still downloading', () => {
  it('is downloaded when the window opens, before any press', async () => {
    let arrived = false
    vi.doMock(applyModule, async () => { const actual = await actualApply(); arrived = true; return actual })
    await mount()
    await until(() => expect(arrived).toBe(true))
  })

  it('applies once however often it is pressed: the editor switch is flipped once', async () => {
    let arrive!: () => void
    const held = new Promise<void>(resolve => { arrive = resolve })
    // The window's own early download fails here, so the press is the one that waits for the code.
    let downloads = 0
    vi.doMock(applyModule, async () => { if (++downloads === 1) throw new Error('Failed to fetch dynamically imported module'); await held; return actualApply() })
    const spies = await mount()
    await flipTrendyolOwnPrice()
    // Twice before anything is drawn (the button is still on), then once more on the drawn, busy button.
    await act(async () => { applyButton().click(); applyButton().click() })
    expect(applyButton().disabled).toBe(true)
    expect(applyButton().getAttribute('aria-busy')).toBe('true')
    await click(applyButton())
    expect(spies.onApply).not.toHaveBeenCalled()
    arrive()
    await until(() => expect(spies.onClose).toHaveBeenCalled())
    expect(spies.onApply).toHaveBeenCalledTimes(1)
    expect(spies.onToggleCustom).toHaveBeenCalledTimes(1)
    expect(spies.onClose).toHaveBeenCalledTimes(1)
  })

  it('says so when the download fails, and the next press applies', async () => {
    let offline = true
    vi.doMock(applyModule, () => { if (offline) throw new Error('Failed to fetch dynamically imported module'); return actualApply() })
    const spies = await mount()
    await flipTrendyolOwnPrice()
    await click(applyButton())
    await until(() => expect(document.body.querySelector('.rr-m-foot .rr-qe-result')?.textContent).toContain('Uygulanamadı'))
    expect(spies.onApply).not.toHaveBeenCalled()
    expect(spies.onToggleCustom).not.toHaveBeenCalled()
    expect(applyButton().disabled).toBe(false)
    offline = false
    await click(applyButton())
    await until(() => expect(spies.onClose).toHaveBeenCalled())
    expect(spies.onApply).toHaveBeenCalledTimes(1)
    expect(spies.onToggleCustom).toHaveBeenCalledTimes(1)
  })
})
