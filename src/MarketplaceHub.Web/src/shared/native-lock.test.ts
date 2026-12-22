import { afterEach, describe, expect, it, vi } from 'vitest'
import { readAppLock, setAppLock } from './native-lock'

const lockStatus = vi.fn()
const setLock = vi.fn()
const enterApp = (methods: Record<string, unknown> = { lockStatus, setLock }, native = true) =>
  vi.stubGlobal('Capacitor', { Plugins: { RavenciaShell: methods }, isNativePlatform: () => native })

afterEach(() => { vi.unstubAllGlobals(); lockStatus.mockReset(); setLock.mockReset() })

describe('the app lock', () => {
  it('is not available in a browser, and asks no bridge', async () => {
    enterApp({ lockStatus, setLock }, false)
    await expect(readAppLock()).resolves.toEqual({ available: false, enabled: false })
    await expect(setAppLock(true)).resolves.toEqual({ available: false, enabled: false })
    expect(lockStatus).not.toHaveBeenCalled()
    expect(setLock).not.toHaveBeenCalled()
  })

  it('is not available in an app build without the lock', async () => {
    enterApp({ print: vi.fn() })
    await expect(readAppLock()).resolves.toEqual({ available: false, enabled: false })
  })

  it('is what the shell answers', async () => {
    enterApp()
    lockStatus.mockResolvedValue({ available: true, enabled: true })
    await expect(readAppLock()).resolves.toEqual({ available: true, enabled: true })
  })

  it('hands the choice to the shell and resolves with the state after it', async () => {
    enterApp()
    setLock.mockResolvedValue({ available: true, enabled: true })
    await expect(setAppLock(true)).resolves.toEqual({ available: true, enabled: true })
    expect(setLock).toHaveBeenCalledExactlyOnceWith({ enabled: true })
  })

  it('stays off without an error when the Face ID prompt is cancelled', async () => {
    enterApp()
    setLock.mockResolvedValue({ available: true, enabled: false })
    await expect(setAppLock(true)).resolves.toEqual({ available: true, enabled: false })
  })

  it('rejects when a call to the shell fails', async () => {
    enterApp()
    lockStatus.mockRejectedValue(new Error('no answer'))
    setLock.mockRejectedValue(new Error('keychain'))
    await expect(readAppLock()).rejects.toThrow('no answer')
    await expect(setAppLock(false)).rejects.toThrow('keychain')
  })
})
