// @vitest-environment jsdom
import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { EditorSubmitBar } from './EditorSubmitBar'
import type { EditorContext } from './editor-context'

;(globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true
let container: HTMLDivElement
let root: Root
beforeEach(() => { container = document.createElement('div'); document.body.appendChild(container) })
afterEach(() => { act(() => root.unmount()); container.remove() })

// The save bar's variant code reasons (owner, 17 Dec 2026: "yanlış yerde hata çıkıyor"): the codes are filled in on
// Ürün Varyantları, so the bar does not list red counts on the other steps; it says what waits and leads there.
const codeTitle = '60 varyantta barkod eksik, 60 varyantta stok kodu eksik'
function makeEditor(overrides: Record<string, unknown> = {}) {
  return {
    wizardStep: 1, editProductId: undefined, submitting: false, variantRows: new Array(60).fill({}), selectedChannelIds: [], setWizardStep: vi.fn(), pendingFamilyMediaRemovals: [],
    connections: { isLoading: false }, missingRequiredFields: [], draftSaveAvailable: true, editingDraftProduct: false, codeRuleSaveBlock: codeTitle, modelCodeCreateBlock: '',
    goToFirstVariantCodeIssue: vi.fn(), blockedByVariantCodeRules: vi.fn(() => true), undoPendingFamilyMediaRemovals: vi.fn(), openPlatformUpdateDialog: vi.fn(),
    startQuickPlatformUpdate: vi.fn(), blockedByRequiredFields: vi.fn(),
    ...overrides
  } as unknown as EditorContext
}

async function render(editor: EditorContext) {
  root = createRoot(container)
  await act(async () => { root.render(<><form id="product-creation-form" /><EditorSubmitBar editor={editor} /></>) })
}
const button = (label: RegExp | string) => Array.from(document.querySelectorAll('button')).find(item => (typeof label === 'string' ? item.textContent === label : label.test(item.textContent ?? '')))!
// Presses a submit button the way the browser does: its form gets a submit event unless the click was cancelled.
function press(target: HTMLElement) {
  const submitted = vi.fn()
  const form = document.getElementById('product-creation-form')!
  form.addEventListener('submit', event => { event.preventDefault(); submitted() })
  act(() => { target.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true })) })
  return submitted
}

describe('EditorSubmitBar variant code gaps', () => {
  it('on Ürün Bilgileri says what waits in words, with no red list of counts and no middle dot', async () => {
    await render(makeEditor())
    const text = document.body.textContent ?? ''
    expect(text).not.toContain('barkod eksik')
    expect(text).not.toContain('stok kodu eksik')
    expect(text).not.toContain('·')
    expect(text).not.toContain('Ürün bilgileri hazır')
    expect(text).toContain('Varyant kodları tamamlanınca hazır')
    expect(document.querySelector('.product-submit-code-block')?.textContent).toBe('Varyant Kodlarına Git')
  })

  it('leads from the bar to the first missing code on Ürün Bilgileri and Kategori Özellikleri, and is silent on Ürün Varyantları', async () => {
    const editor = makeEditor()
    await render(editor)
    act(() => { button('Varyant Kodlarına Git').click() })
    expect(editor.goToFirstVariantCodeIssue).toHaveBeenCalledTimes(1)
    act(() => root.unmount())
    root = createRoot(container)
    await act(async () => { root.render(<EditorSubmitBar editor={makeEditor({ wizardStep: 3 })} />) })
    expect(button('Varyant Kodlarına Git')).toBeUndefined()
    expect(document.querySelector('.product-submit-code-block')).toBeNull()
  })

  it('keeps Taslak Olarak Kaydet open while codes are missing', async () => {
    const editor = makeEditor()
    await render(editor)
    expect((button(/Taslak Olarak Kaydet/) as HTMLButtonElement).disabled).toBe(false)
    expect(press(button(/Taslak Olarak Kaydet/))).toHaveBeenCalledTimes(1)
    expect(editor.blockedByVariantCodeRules).not.toHaveBeenCalled()
  })

  it('stops Ürünü Oluştur on missing codes when every required field is filled, and leads to them', async () => {
    const editor = makeEditor()
    await render(editor)
    const submitted = press(button('Ürünü Oluştur'))
    expect(submitted).not.toHaveBeenCalled()
    expect(editor.blockedByVariantCodeRules).toHaveBeenCalledTimes(1)
  })

  it('lets Ürünü Oluştur through to the save when required fields are empty too: the save keeps the card as a draft, which may keep red codes', async () => {
    const editor = makeEditor({ missingRequiredFields: ['title', 'brandId'] })
    await render(editor)
    const submitted = press(button('Ürünü Oluştur'))
    expect(editor.blockedByVariantCodeRules).not.toHaveBeenCalled()
    expect(submitted).toHaveBeenCalledTimes(1)
    expect(button('Ürünü Oluştur').getAttribute('aria-disabled')).toBeNull()
  })

  it('still stops Kaydet on a saved, active card with missing codes and empty required fields (it cannot become a draft)', async () => {
    const editor = makeEditor({ editProductId: 'p1', missingRequiredFields: ['title'] })
    await render(editor)
    expect(press(button('Kaydet'))).not.toHaveBeenCalled()
    expect(editor.blockedByVariantCodeRules).toHaveBeenCalledTimes(1)
  })
})
