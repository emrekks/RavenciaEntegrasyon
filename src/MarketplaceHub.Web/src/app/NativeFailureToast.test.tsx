import { act } from 'react'
import { afterEach, expect, it, vi } from 'vitest'
import { ToastStackProvider } from '../shared/components/ToastStack'
import { reportNativeFailure } from '../shared/native-windows'
import { cleanup, render } from '../test/render'
import { NativeFailureToast } from './NativeFailureToast'

afterEach(cleanup)

it('shows a document that did not open as an error toast', () => {
  render(<ToastStackProvider><NativeFailureToast /></ToastStackProvider>)
  expect(document.querySelector('[role="alert"]')).toBeNull()
  act(() => reportNativeFailure(new Error('x')))
  expect(document.querySelector('[role="alert"]')?.textContent).toContain('Belge Açılamadı')
})

it('tells that the sign-out did not reach the server when the page comes back signed in (39-7)', async () => {
  window.history.replaceState(null, '', '/?signOutFailed=1')
  vi.resetModules()
  const fresh = await import('./NativeFailureToast')
  const stack = await import('../shared/components/ToastStack')
  render(<stack.ToastStackProvider><fresh.NativeFailureToast /></stack.ToastStackProvider>)
  expect(document.querySelector('[role="alert"]')?.textContent).toContain('Çıkış Yapılamadı')
  expect(window.location.search).toBe('')
})
