import { act } from 'react'
import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { byText, cleanup, click, flush, key, render, type, waitFor } from '../../test/render'
import { DialogSurface, Modal } from './DesignSystem'
import { useConfirmDialog, usePromptDialog } from './ConfirmDialog'
import { httpsUrlProblem } from '../safe-url'

// jsdom has no layout: every element reports offsetParent null. Give elements a parent so focus order can be checked.
const offsetParent = Object.getOwnPropertyDescriptor(HTMLElement.prototype, 'offsetParent')
beforeAll(() => { Object.defineProperty(HTMLElement.prototype, 'offsetParent', { configurable: true, get() { return this.parentNode } }) })
afterAll(() => { if (offsetParent) Object.defineProperty(HTMLElement.prototype, 'offsetParent', offsetParent) })
afterEach(cleanup)

const tab = (shift = false) => key(document, 'Tab', { shiftKey: shift })

describe('modal window', () => {
  it('moves focus in, keeps Tab inside and closes on Escape', async () => {
    const onClose = vi.fn()
    render(<><button type="button">Arka plan</button><Modal open title="Düzenle" onClose={onClose} footer={<button type="button">Kaydet</button>}><input aria-label="Ad" data-autofocus /></Modal></>)
    const name = await waitFor(() => document.activeElement?.getAttribute('aria-label') === 'Ad' && document.activeElement)
    expect(name).toBeTruthy()
    const save = byText(document.body, 'button', 'Kaydet')
    save.focus()
    tab()
    expect(document.activeElement?.getAttribute('aria-label')).toBe('Kapat')
    tab(true)
    expect(document.activeElement).toBe(save)
    key(document, 'Escape')
    expect(onClose).toHaveBeenCalledTimes(1)
  })

  // jsdom does not act on inert (it would focus such a control), so this checks the cycle's own filter: an inert control is
  // neither its first nor its last. In a browser focusing it does nothing, and Tab stayed put or fell to the page.
  it('leaves the controls of an inert part out of the Tab cycle', () => {
    const view = (busy: boolean) => <DialogSurface onClose={() => {}} aria-label="Pencere"><div inert={busy}><button type="button">Baş</button></div><button type="button">Bir</button><button type="button">İki</button><div inert={busy}><input aria-label="Son" /></div></DialogSurface>
    const { rerender } = render(view(true))
    const one = byText(document.body, 'button', 'Bir'); const two = byText(document.body, 'button', 'İki')
    one.focus()
    tab(true)
    expect(document.activeElement).toBe(two)
    tab()
    expect(document.activeElement).toBe(one)
    rerender(view(false))
    const head = byText(document.body, 'button', 'Baş')
    head.focus()
    tab(true)
    expect(document.activeElement?.getAttribute('aria-label')).toBe('Son')
    tab()
    expect(document.activeElement).toBe(head)
  })

  it('lets only the top window answer Escape', () => {
    const outer = vi.fn()
    const inner = vi.fn()
    // the confirmation opens over an edit window that is already open
    const { rerender } = render(<Modal open title="Dış" onClose={outer}><p>Form</p></Modal>)
    rerender(<Modal open title="Dış" onClose={outer}><DialogSurface onClose={inner} aria-label="İç"><button type="button">Tamam</button></DialogSurface></Modal>)
    key(document, 'Escape')
    expect(inner).toHaveBeenCalledTimes(1)
    expect(outer).not.toHaveBeenCalled()
  })

  it('gives a hand-built window the dialog role and modal state', () => {
    render(<DialogSurface onClose={() => {}} aria-labelledby="t" className="workspace-modal"><h2 id="t">Başlık</h2></DialogSurface>)
    const dialog = document.querySelector('.workspace-modal')!
    expect(dialog.getAttribute('role')).toBe('dialog')
    expect(dialog.getAttribute('aria-modal')).toBe('true')
    expect(dialog.getAttribute('tabindex')).toBe('-1')
  })
})

function ConfirmProbe({ onResult }: { onResult: (value: boolean) => void }) {
  const [confirm, dialog] = useConfirmDialog()
  return <>{dialog}<button type="button" onClick={() => void confirm({ title: 'Paket Açılsın mı?', message: 'Paket açılacak.', confirmLabel: 'Paketi Aç', destructive: true }).then(onResult)}>Sor</button></>
}

function PromptProbe({ onResult }: { onResult: (value: string | null) => void }) {
  const [prompt, dialog] = usePromptDialog()
  return <>{dialog}<button type="button" onClick={() => void prompt({ title: 'Bağlantı Ekle', label: 'Bağlantı adresi', initialValue: 'https://', validate: httpsUrlProblem, confirmLabel: 'Ekle' }).then(onResult)}>Sor</button></>
}

describe('panel confirmation and address windows', () => {
  it('answers yes only from the confirm button and no from Escape', async () => {
    const onResult = vi.fn()
    render(<ConfirmProbe onResult={onResult} />)
    click(byText(document.body, 'button', 'Sor'))
    expect(document.querySelector('[role="dialog"]')?.textContent).toContain('Paket açılacak.')
    key(document, 'Escape')
    await waitFor(() => onResult.mock.calls.length === 1)
    expect(onResult).toHaveBeenLastCalledWith(false)
    click(byText(document.body, 'button', 'Sor'))
    click(byText(document.body, 'button', 'Paketi Aç'))
    await waitFor(() => onResult.mock.calls.length === 2)
    expect(onResult).toHaveBeenLastCalledWith(true)
    expect(document.querySelector('[role="dialog"]')).toBeNull()
  })

  // A browser presses a focused button on Enter unless the key was stopped; jsdom leaves that out.
  const tap = (element: HTMLElement, x: number, y: number) => act(() => {
    if (element.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, cancelable: true, clientX: x, clientY: y }))) element.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, clientX: x, clientY: y }))
  })
  const enter = (element: HTMLElement, init: KeyboardEventInit = {}) => act(() => { if (element.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true, ...init }))) element.click() })
  const settleWindow = () => act(async () => { await new Promise(resolve => setTimeout(resolve, 520)) })

  it('does not take the second tap of a double tap, or a held or doubled Enter, as the answer', async () => {
    const onResult = vi.fn()
    render(<ConfirmProbe onResult={onResult} />)
    const answer = () => byText(document.body, 'button', 'Paketi Aç')
    tap(byText(document.body, 'button', 'Sor'), 297, 844)
    // the same spot on a phone, and a spot the closing keyboard moved
    tap(answer(), 297, 844); tap(answer(), 290, 560)
    // a double click of a mouse lands on the page behind the question: the question stays
    act(() => { document.querySelector('.rv-overlay')!.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, cancelable: true, clientX: 297, clientY: 844 })) })
    enter(answer()); enter(answer(), { key: ' ' })
    await settleWindow()
    enter(answer(), { repeat: true })
    await flush()
    expect(onResult).not.toHaveBeenCalled()
    expect(document.querySelector('.rv-confirm-dialog')).not.toBeNull()
    // one real answer is enough
    tap(answer(), 297, 844)
    await waitFor(() => onResult.mock.calls.length === 1)
    expect(onResult).toHaveBeenLastCalledWith(true)
  })

  it('takes one Enter after the question was there, and a screen reader press at once', async () => {
    const onResult = vi.fn()
    render(<ConfirmProbe onResult={onResult} />)
    click(byText(document.body, 'button', 'Sor'))
    await settleWindow()
    enter(byText(document.body, 'button', 'Paketi Aç'))
    await waitFor(() => onResult.mock.calls.length === 1)
    click(byText(document.body, 'button', 'Sor'))
    click(byText(document.body, 'button', 'Paketi Aç'))
    await waitFor(() => onResult.mock.calls.length === 2)
    expect(onResult.mock.calls).toEqual([[true], [true]])
  })

  it('drops in an ordinary window only the press on the spot of the one that opened it', () => {
    const save = vi.fn(); const pick = vi.fn()
    const view = (open: boolean) => <><button type="button">Aç</button><Modal open={open} title="Stok" onClose={() => {}}><button type="button" onClick={save}>Gönder</button><button type="button" onClick={pick}>Tümünü Seç</button></Modal></>
    const { rerender } = render(view(false))
    tap(byText(document.body, 'button', 'Aç'), 297, 844)
    rerender(view(true))
    tap(byText(document.body, 'button', 'Gönder'), 303, 840)
    tap(byText(document.body, 'button', 'Tümünü Seç'), 60, 200)
    expect(save).not.toHaveBeenCalled()
    expect(pick).toHaveBeenCalledTimes(1)
  })

  it('opens on the page body, over a window that is already open, not inside the page section', () => {
    // A page section is its own stacking layer (its motion) and the import window is portalled to the body: a
    // confirmation drawn inside the section stayed behind that window and the start button seemed to do nothing.
    render(<section className="rr-products" style={{ transform: 'translateY(0)' }}><ConfirmProbe onResult={() => {}} /></section>)
    click(byText(document.body, 'button', 'Sor'))
    const overlay = document.querySelector('.rv-confirm-dialog')!.parentElement!
    expect(overlay.parentElement).toBe(document.body)
    expect(overlay.closest('section.rr-products')).toBeNull()
  })

  it('refuses an address that is not https and returns a good one', async () => {
    const onResult = vi.fn()
    render(<PromptProbe onResult={onResult} />)
    click(byText(document.body, 'button', 'Sor'))
    const input = document.querySelector<HTMLInputElement>('[role="dialog"] input')!
    type(input, 'http://ornek.com/a.jpg')
    click(byText(document.body, 'button', 'Ekle'))
    expect(document.querySelector('[role="dialog"] [role="alert"]')?.textContent).toBe('Adres https:// ile başlamalı.')
    expect(onResult).not.toHaveBeenCalled()
    type(input, 'https://ornek.com/a.jpg')
    click(byText(document.body, 'button', 'Ekle'))
    await waitFor(() => onResult.mock.calls.length === 1)
    expect(onResult).toHaveBeenCalledWith('https://ornek.com/a.jpg')
  })

  it('keeps the page from using the browser prompt or confirm', () => {
    const pageSources = import.meta.glob<string>(['../../**/*.tsx', '!../../**/*.test.tsx'], { query: '?raw', import: 'default', eager: true })
    const offenders = Object.entries(pageSources).filter(([, text]) => /window\.(confirm|prompt|alert)\(/.test(text)).map(([file]) => file)
    expect(offenders).toEqual([])
  })
})
