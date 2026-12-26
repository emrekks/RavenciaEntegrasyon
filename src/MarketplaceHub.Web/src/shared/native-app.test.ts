import { afterEach, describe, expect, it, vi } from 'vitest'
import { isNativeApp, nativeCall, nativeHas } from './native-app'

type Methods = Record<string, (options?: Record<string, unknown>) => unknown>

// The members the shell's injected bridge puts on the page (native-bridge.ts, JSExport.swift), nothing of @capacitor/core.
function stubShell(plugins: Record<string, Methods>, native = true) {
  vi.stubGlobal('Capacitor', {
    Plugins: plugins,
    isNativePlatform: () => native
  })
}

const method = () => undefined

afterEach(() => vi.unstubAllGlobals())

describe('isNativeApp', () => {
  it('is false in a browser, where nothing injects window.Capacitor', () => expect(isNativeApp()).toBe(false))
  it('is false when the bridge reports a web platform', () => { stubShell({}, false); expect(isNativeApp()).toBe(false) })
  it('is true inside the shell', () => { stubShell({}); expect(isNativeApp()).toBe(true) })
})

describe('nativeHas', () => {
  it('needs every method of every plugin of the feature', () => {
    const files = { writeFile: method, deleteFile: method, rmdir: method }
    stubShell({ Filesystem: files })
    expect(nativeHas('saveFile')).toBe(false)
    stubShell({ Filesystem: { writeFile: method }, Share: { share: method } })
    expect(nativeHas('saveFile')).toBe(false)
    stubShell({ Filesystem: files, Share: { share: method } })
    expect(nativeHas('saveFile')).toBe(true)
  })
  it('tells apart two features of one plugin by their methods', () => {
    stubShell({ RavenciaShell: { print: method, printHtml: method } })
    expect(nativeHas('print')).toBe(true)
    expect(nativeHas('biometric')).toBe(false)
    stubShell({ RavenciaShell: { print: method, lockStatus: method, setLock: method } })
    expect(nativeHas('print')).toBe(false)
    expect(nativeHas('biometric')).toBe(true)
    stubShell({ RavenciaShell: { lockStatus: method } })
    expect(nativeHas('biometric')).toBe(false)
  })
  it('offers no password to an app build without the method', () => {
    stubShell({ RavenciaShell: { print: method, printHtml: method, lockStatus: method, setLock: method } })
    expect(nativeHas('savePassword')).toBe(false)
    stubShell({ RavenciaShell: { savePassword: method } })
    expect(nativeHas('savePassword')).toBe(true)
  })
  it('is false in a browser', () => {
    expect(nativeHas('print')).toBe(false)
    stubShell({ RavenciaShell: { print: method, printHtml: method } }, false)
    expect(nativeHas('print')).toBe(false)
  })
  it('knows the scanner by the name and the method its plugin registers', () => {
    stubShell({ CapacitorBarcodeScanner: {} })
    expect(nativeHas('barcode')).toBe(false)
    stubShell({ CapacitorBarcodeScanner: { scanBarcode: method } })
    expect(nativeHas('barcode')).toBe(true)
  })
})

describe('nativeCall', () => {
  it('rejects in a browser', () => expect(nativeCall('Nope', 'x')).rejects.toBeInstanceOf(Error))
  it('rejects when the plugin or the method is missing', async () => {
    stubShell({ Share: {} })
    await expect(nativeCall('Nope', 'x')).rejects.toBeInstanceOf(Error)
    await expect(nativeCall('Share', 'share')).rejects.toBeInstanceOf(Error)
  })
  it('passes the options on and resolves with the answer of the plugin', async () => {
    const share = vi.fn(async () => ({ activityType: 'mail' }))
    stubShell({ Share: { share } })
    await expect(nativeCall('Share', 'share', { files: ['file:///a'] })).resolves.toEqual({ activityType: 'mail' })
    expect(share).toHaveBeenCalledWith({ files: ['file:///a'] })
  })
})
