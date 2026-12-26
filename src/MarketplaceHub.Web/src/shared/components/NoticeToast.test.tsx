import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { ErrorToast, NoticeToast } from './NoticeToast'
import { ApiRequestError, stillRunningMessage } from '../api/client'

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

let root: Root | undefined
let host: HTMLDivElement | undefined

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
})

describe('notice toast', () => {
  // Owner, 17 Dec 2026: a refusal leads to its fix; pressing Düzelt runs it and closes the toast.
  it('draws the way to the fix as a button that runs it and closes the toast', () => {
    const run = vi.fn()
    const close = vi.fn()
    const view = render(<NoticeToast kind="error" title="Yayın Başlatılamadı" message="Hepsiburada, Tunik kategorisi: alan çakışması." action={{ label: 'Düzelt', run }} onClose={close} />)
    const button = view.querySelector<HTMLButtonElement>('.app-toast-actions .app-toast-action')
    expect(button?.textContent).toBe('Düzelt')
    act(() => button?.click())
    expect(run).toHaveBeenCalledOnce()
    expect(close).toHaveBeenCalledOnce()
    expect(render(<NoticeToast kind="error" message="Mesaj" />).querySelector('.app-toast-action')).toBeNull()
  })

  it('uses capitalised titles per state and announces failures assertively', () => {
    const titles = (['success', 'pending', 'error', 'info'] as const).map(kind => {
      const view = render(<NoticeToast kind={kind} message="Mesaj" />)
      const title = view.querySelector('strong')?.textContent
      const role = view.querySelector('.app-toast')?.getAttribute('role')
      act(() => root?.unmount()); view.remove(); root = undefined; host = undefined
      return [title, role]
    })
    expect(titles).toEqual([['İşlem Tamamlandı', 'status'], ['İşlem Sürüyor', 'status'], ['İşlem Başarısız', 'alert'], ['Bilgi', 'status']])
  })

  it('shows a countdown bar for timed toasts, a running bar while pending and closes on request', () => {
    const onClose = vi.fn()
    const view = render(<NoticeToast kind="success" message="Tamam" durationMs={4000} onClose={onClose} />)
    expect(view.querySelector('.app-toast-progress')).not.toBeNull()
    expect((view.querySelector('.app-toast') as HTMLElement).style.getPropertyValue('--app-toast-duration')).toBe('4000ms')
    act(() => view.querySelector<HTMLButtonElement>('.app-toast-close')!.click())
    expect(onClose).toHaveBeenCalledTimes(1)
    act(() => root?.render(<NoticeToast kind="pending" message="Sürüyor" />))
    expect(view.querySelector('.app-toast-progress')).not.toBeNull()
    expect(view.querySelector('.app-toast')?.getAttribute('aria-busy')).toBe('true')
    expect(view.querySelector('.app-toast-close')).toBeNull()
  })

  it('shows the specific title an error toast is given instead of the generic one', () => {
    const view = render(<ErrorToast title="Kategori Kaydedilemedi" error={new Error('Ad zorunlu.')} />)
    expect(view.querySelector('strong')?.textContent).toBe('Kategori Kaydedilemedi')
    expect(view.querySelector('p')?.textContent).toBe('Ad zorunlu.')
  })

  it('tells a finished action whose answer was not kept as done, not as a failure', () => {
    const view = render(<ErrorToast title="Ürün Oluşturulamadı" error={new ApiRequestError('İşlem daha önce tamamlandı.', 409, 'IDEMPOTENCY_RESPONSE_NOT_KEPT')} />)
    expect(view.querySelector('.app-toast')?.className).toContain('app-toast-info')
    expect(view.querySelector('strong')?.textContent).toBe('İşlem Tamamlandı')
  })

  it('tells a still-running answer (409 IDEMPOTENCY_IN_PROGRESS) calmly, as information', () => {
    const view = render(<ErrorToast title="Ürün Oluşturulamadı" error={new ApiRequestError(stillRunningMessage, 409, 'IDEMPOTENCY_IN_PROGRESS')} />)
    expect(view.querySelector('.app-toast')?.className).toContain('app-toast-info')
    expect(view.querySelector('.app-toast')?.getAttribute('role')).toBe('status')
    expect(view.querySelector('strong')?.textContent).toBe('İşlem Sürüyor')
    expect(view.querySelector('p')?.textContent).toBe(stillRunningMessage)
  })
})

it('shows the same failure again when it happens a second time (L37-06)', () => {
  vi.useFakeTimers()
  const toast = (error: unknown) => <ErrorToast title="Görsel Yüklenemedi" error={error} />
  const view = render(toast(new Error('Dosya okunamadı.')))
  act(() => { vi.advanceTimersByTime(9000) })
  expect(view.textContent).not.toContain('Dosya okunamadı.')
  act(() => root!.render(toast(undefined)))
  act(() => root!.render(toast(new Error('Dosya okunamadı.'))))
  expect(view.textContent).toContain('Dosya okunamadı.')
  vi.useRealTimers()
})
