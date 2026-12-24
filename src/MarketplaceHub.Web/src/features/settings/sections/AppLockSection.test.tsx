import { act } from 'react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { AppLockSection } from './AppLockSection'
import { cleanup, click, flush, render } from '../../../test/render'

const lockStatus = vi.fn()
const setLock = vi.fn()
const enterApp = (methods: Record<string, unknown> = { lockStatus, setLock }) =>
  vi.stubGlobal('Capacitor', { Plugins: { RavenciaShell: methods }, isNativePlatform: () => true })

afterEach(() => { cleanup(); vi.unstubAllGlobals(); lockStatus.mockReset(); setLock.mockReset() })

const unavailableNote = 'Bu telefonda Face ID ya da parola ayarlı değil.'
const failure = 'Kilit Ayarı Değiştirilemedi'
async function open() {
  const { host } = render(<AppLockSection />)
  await flush()
  return host
}
const lockSwitch = (host: HTMLElement) => host.querySelector<HTMLInputElement>('input[role="switch"][aria-label="Face ID İle Kilitle"]')!
// The element's own click(): a disabled switch takes none, as under a finger.
async function press(host: HTMLElement) { act(() => lockSwitch(host).click()); await flush() }

describe('Uygulama Kilidi', () => {
  it('is not rendered in a browser or in an app build without the lock', async () => {
    expect((await open()).innerHTML).toBe('')
    enterApp({ print: vi.fn() })
    expect((await open()).innerHTML).toBe('')
  })

  it.each([true, false])('shows the lock of this phone (on: %s)', async enabled => {
    enterApp()
    lockStatus.mockResolvedValue({ available: true, enabled })
    const host = await open()
    expect(host.querySelector('h3')?.textContent).toBe('Uygulama Kilidi')
    expect(host.textContent).toContain('Uygulama açıldığında ve arka planda en az bir dakika kaldıktan sonra dönüldüğünde Face ID ya da telefon parolası sorulur.')
    expect(host.textContent).not.toContain(unavailableNote)
    expect(lockSwitch(host).checked).toBe(enabled)
    expect(lockSwitch(host).disabled).toBe(false)
  })

  it('switches the lock on and off', async () => {
    enterApp()
    lockStatus.mockResolvedValue({ available: true, enabled: false })
    setLock.mockImplementation(async ({ enabled }: { enabled: boolean }) => ({ available: true, enabled }))
    const host = await open()
    await press(host)
    expect(setLock).toHaveBeenLastCalledWith({ enabled: true })
    expect(lockSwitch(host).checked).toBe(true)
    await press(host)
    expect(setLock).toHaveBeenLastCalledWith({ enabled: false })
    expect(lockSwitch(host).checked).toBe(false)
  })

  it('asks the shell once while the Face ID prompt is open', async () => {
    enterApp()
    lockStatus.mockResolvedValue({ available: true, enabled: false })
    setLock.mockReturnValue(new Promise(() => undefined))
    const host = await open()
    await press(host)
    await press(host)
    expect(setLock).toHaveBeenCalledTimes(1)
  })

  it('stays off with no notice when the Face ID prompt is cancelled', async () => {
    enterApp()
    lockStatus.mockResolvedValue({ available: true, enabled: false })
    setLock.mockResolvedValue({ available: true, enabled: false })
    const host = await open()
    await press(host)
    expect(setLock).toHaveBeenCalledTimes(1)
    expect(lockSwitch(host).checked).toBe(false)
    expect(lockSwitch(host).disabled).toBe(false)
    expect(host.querySelector('.app-toast')).toBeNull()
  })

  it('is disabled with a note on a phone without Face ID and passcode', async () => {
    enterApp()
    lockStatus.mockResolvedValue({ available: false, enabled: false })
    const host = await open()
    expect(host.textContent).toContain(unavailableNote)
    expect(lockSwitch(host).disabled).toBe(true)
    expect(host.querySelector('.app-toast')).toBeNull()
  })

  it('says each time that the setting could not be changed, and keeps the state', async () => {
    enterApp()
    lockStatus.mockResolvedValue({ available: true, enabled: true })
    setLock.mockRejectedValue(new Error('keychain'))
    const host = await open()
    await press(host)
    expect(host.querySelector('.app-toast')?.textContent).toContain(failure)
    expect(lockSwitch(host).checked).toBe(true)
    click(host.querySelector<HTMLElement>('.app-toast-close')!)
    expect(host.querySelector('.app-toast')).toBeNull()
    await press(host)
    expect(host.querySelector('.app-toast')?.textContent).toContain(failure)
  })

  it('shows no switch when the shell does not tell the state', async () => {
    enterApp()
    lockStatus.mockRejectedValue(new Error('no answer'))
    const host = await open()
    expect(lockSwitch(host)).toBeNull()
    expect(host.querySelector('[role="alert"]')?.textContent).toBe('Kilit durumu alınamadı.')
  })
})
