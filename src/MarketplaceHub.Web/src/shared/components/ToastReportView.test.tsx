import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { ToastReport } from '../toast-report'
import { NoticeToast } from './NoticeToast'
import { ToastStackProvider } from './ToastStack'
import { useToastStack, type ToastStackApi } from './toast-stack-context'

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

let root: Root | undefined
let host: HTMLDivElement | undefined
let stack: ToastStackApi | undefined

function Capture() {
  stack = useToastStack()
  return null
}

function render(element: React.ReactNode) {
  host = document.createElement('div')
  document.body.append(host)
  root = createRoot(host)
  act(() => root?.render(element))
  return host
}

afterEach(() => {
  if (root) act(() => root?.unmount())
  host?.remove()
  root = undefined
  host = undefined
  stack = undefined
  vi.useRealTimers()
})

const variants = ['2XL / Haki', '2XL / Kahverengi', '2XL / Lacivert']
const report: ToastReport = {
  notes: ['Ürün bilgileri kaydedildi.'],
  blocks: [
    {
      name: 'Hepsiburada',
      status: 'partial',
      rows: [
        { text: '19 varyant, görseller gönderiliyor' },
        { text: "3 varyant atlandı: Hepsiburada'da henüz yok", hint: 'Önce Yayınla ile gönderin', items: variants, itemsLabel: 'Varyantları', detail: "Hepsiburada'da henüz ürün olarak yok (HB kodu bağlantısı yok)." }
      ]
    },
    { name: 'PttAVM', status: 'not-sent', rows: [{ text: 'Gönderilmedi', detail: 'Bu ürünün PttAVM kategorisi eşleşmemiş.' }] },
    { name: 'N11', status: 'sending', rows: [{ text: 'Ürün bilgisi gönderiliyor' }] }
  ]
}

const toggle = (view: HTMLElement, name: string) => [...view.querySelectorAll<HTMLButtonElement>('.rv-toast-row-more')].find(button => button.textContent === name)!

describe('toast report', () => {
  it('draws one block per marketplace with its name, status badge and short rows, instead of a list of sentences', () => {
    const view = render(<NoticeToast kind="warning" title="Aktarım Kısmen Başladı" message="uzun metin" lines={['a', 'b']} report={report} />)
    expect(view.querySelector('.app-toast-lines')).toBeNull()
    expect(view.querySelector('.app-toast-report')).not.toBeNull()
    expect(view.querySelector('.rv-toast-report-note')?.textContent).toBe('Ürün bilgileri kaydedildi.')
    const blocks = [...view.querySelectorAll('.rv-toast-block')]
    expect(blocks.map(block => block.getAttribute('aria-label'))).toEqual(['Hepsiburada', 'PttAVM', 'N11'])
    expect(blocks.map(block => block.querySelector('.rv-badge')?.textContent)).toEqual(['Kısmen', 'Gönderilmedi', 'Gönderiliyor'])
    expect(blocks.map(block => block.querySelector('.rv-badge')?.className)).toEqual(['rv-badge rv-badge-warning', 'rv-badge rv-badge-danger', 'rv-badge rv-badge-info'])
    expect([...blocks[0].querySelectorAll('.rv-toast-row-text')].map(item => item.textContent)).toEqual(['19 varyant, görseller gönderiliyor', "3 varyant atlandı: Hepsiburada'da henüz yok"])
    expect(blocks[0].querySelector('.rv-toast-row-hint')?.textContent).toBe('Önce Yayınla ile gönderin')
  })

  it('draws no badge for a block without a status', () => {
    const view = render(<NoticeToast kind="info" message="m" report={{ notes: [], blocks: [{ name: 'N11', rows: [{ text: 'Fiyat ve stok zaten güncel' }] }] }} />)
    expect(view.querySelector('.rv-badge')).toBeNull()
  })

  it('opens and closes the variant names with a keyboard-reachable toggle that states its expanded state', () => {
    const view = render(<NoticeToast kind="warning" message="m" report={report} />)
    const button = toggle(view, 'Varyantları Göster')
    expect(button.tagName).toBe('BUTTON')
    expect(button.type).toBe('button')
    expect(button.getAttribute('aria-expanded')).toBe('false')
    const detail = view.querySelector<HTMLElement>(`#${CSS.escape(button.getAttribute('aria-controls')!)}`)!
    expect(detail.hidden).toBe(true)
    expect(detail.textContent).toBe(`${variants.join(', ')}Hepsiburada'da henüz ürün olarak yok (HB kodu bağlantısı yok).`)

    act(() => button.click())
    expect(button.getAttribute('aria-expanded')).toBe('true')
    expect(button.textContent).toBe('Varyantları Gizle')
    expect(detail.hidden).toBe(false)
    expect(detail.querySelector('p')?.textContent).toBe('2XL / Haki, 2XL / Kahverengi, 2XL / Lacivert')

    act(() => button.click())
    expect(button.getAttribute('aria-expanded')).toBe('false')
    expect(detail.hidden).toBe(true)
  })

  it('offers "Ayrıntıyı Göster" for a row with only a long sentence and no toggle for a row with nothing behind it', () => {
    const view = render(<NoticeToast kind="warning" message="m" report={report} />)
    expect([...view.querySelectorAll('.rv-toast-row-more')].map(button => button.textContent)).toEqual(['Varyantları Göster', 'Ayrıntıyı Göster'])
    const rows = [...view.querySelectorAll('.rv-toast-block')][2].querySelectorAll('.rv-toast-row')
    expect(rows[0].querySelector('button')).toBeNull()
  })

  it('keeps the plain lines when there is no report', () => {
    const view = render(<NoticeToast kind="warning" message="m" lines={['Trendyol: bir.', 'N11: iki.']} />)
    expect(view.querySelector('.app-toast-report')).toBeNull()
    expect([...view.querySelectorAll('.app-toast-lines li')].map(item => item.textContent)).toEqual(['Trendyol: bir.', 'N11: iki.'])
  })

  it('tells the toast when a row is open and when the last one closes', () => {
    const changes: boolean[] = []
    const view = render(<NoticeToast kind="warning" message="m" report={report} onExpandedChange={expanded => changes.push(expanded)} />)
    const first = toggle(view, 'Varyantları Göster')
    const second = toggle(view, 'Ayrıntıyı Göster')
    act(() => first.click())
    act(() => second.click())
    act(() => first.click())
    act(() => second.click())
    // Closed at the start, open with one row, still open with two, still open with one, closed when the last one closes.
    expect(changes).toEqual([false, true, true, true, false])
  })

  it('does not close a timed result while a row is open and counts down again after it is closed', () => {
    vi.useFakeTimers()
    host = document.createElement('div')
    document.body.append(host)
    root = createRoot(host)
    act(() => root?.render(<ToastStackProvider><Capture /></ToastStackProvider>))
    act(() => stack!.show({ kind: 'success', title: 'Aktarım Başladı', message: 'm', report, durationMs: 3000 }))
    const open = () => host!.querySelectorAll('.app-toast-stack > .app-toast').length
    const button = toggle(host, 'Varyantları Göster')
    act(() => button.click())
    expect(host.querySelector('.app-toast-track')).toBeNull()
    act(() => { vi.advanceTimersByTime(60_000) })
    expect(open()).toBe(1)

    act(() => toggle(host!, 'Varyantları Gizle').click())
    act(() => { vi.advanceTimersByTime(2900) })
    expect(open()).toBe(1)
    act(() => { vi.advanceTimersByTime(200) })
    expect(open()).toBe(0)
  })

  it('keeps the close button of the toast', () => {
    const onClose = vi.fn()
    const view = render(<NoticeToast kind="warning" message="m" report={report} onClose={onClose} />)
    act(() => view.querySelector<HTMLButtonElement>('.app-toast-close')!.click())
    expect(onClose).toHaveBeenCalledTimes(1)
  })
})
