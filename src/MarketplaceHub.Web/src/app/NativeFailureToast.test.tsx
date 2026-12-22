import { act } from 'react'
import { afterEach, expect, it } from 'vitest'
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
