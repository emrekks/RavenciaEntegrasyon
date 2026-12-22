import { afterEach, describe, expect, it, vi } from 'vitest'
import { isNativeApp, nativeCall, nativeHas } from './native-app'

type Methods = Record<string, (options?: Record<string, unknown>) => unknown>

// The members the shell's injected bridge puts on the page (native-bridge.ts, JSExport.swift), nothing of @capacitor/core.
function stubShell(plugins: Record<string, Methods>, native = true) {
  vi.stubGlobal('Capacitor', {
    Plugins: plugins,
    isNativePlatform: () => native,
    isPluginAvailable: (name: string) => Object.prototype.hasOwnProperty.call(plugins, name)
  })
}

afterEach(() => vi.unstubAllGlobals())

describe('isNativeApp', () => {
  it('is false in a browser, where nothing injects window.Capacitor', () => expect(isNativeApp()).toBe(false))
  it('is false when the bridge reports a web platform', () => { stubShell({}, false); expect(isNativeApp()).toBe(false) })
  it('is true inside the shell', () => { stubShell({}); expect(isNativeApp()).toBe(true) })
})

describe('nativeHas', () => {
  it('needs every plugin of the feature', () => {
    stubShell({ Filesystem: {} })
    expect(nativeHas('saveFile')).toBe(false)
    stubShell({ Filesystem: {}, Share: {} })
    expect(nativeHas('saveFile')).toBe(true)
  })
  it('is false in a browser', () => {
    expect(nativeHas('print')).toBe(false)
    stubShell({ RavenciaShell: {} }, false)
    expect(nativeHas('print')).toBe(false)
  })
  it('has no barcode scanner while its plugin is not chosen', () => {
    stubShell({ Filesystem: {}, Share: {}, RavenciaShell: {} })
    expect(nativeHas('barcode')).toBe(false)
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
