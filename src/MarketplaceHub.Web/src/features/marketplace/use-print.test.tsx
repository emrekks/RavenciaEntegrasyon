import { act } from 'react'
import { afterEach, expect, it, vi } from 'vitest'
import { cleanup, render } from '../../test/render'
import { usePrint } from './use-print'

afterEach(() => { cleanup(); vi.unstubAllGlobals() })

function mountPrint() {
  let current!: ReturnType<typeof usePrint>
  function Window() { current = usePrint(); return <div>{current.printNotice}</div> }
  const { host } = render(<Window />)
  return { host, print: (run: () => Promise<boolean>) => current.print(run) }
}

it('lets an error thrown while printing in a browser reach the console, and prints again afterwards', async () => {
  const { host, print } = mountPrint()
  const broken = new Error('popup.document is null')
  await act(async () => { await expect(print(async () => { throw broken })).rejects.toBe(broken) })
  expect(host.textContent).toBe('')
  await act(async () => { await expect(print(async () => true)).resolves.toBe(true) })
})

it('turns the same error into the notice in the app', async () => {
  vi.stubGlobal('Capacitor', { Plugins: {}, isNativePlatform: () => true })
  const { host, print } = mountPrint()
  await act(async () => { await expect(print(async () => { throw new Error('no printer') })).resolves.toBe(false) })
  expect(host.textContent).toContain('Yazdırma Başlatılamadı')
})
