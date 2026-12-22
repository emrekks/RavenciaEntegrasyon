import { afterEach, describe, expect, it, vi } from 'vitest'
import { scanBarcode } from './native-barcode'

const scan = vi.fn()
const enterApp = () => vi.stubGlobal('Capacitor', { Plugins: { CapacitorBarcodeScanner: { scanBarcode: scan } }, isNativePlatform: () => true })
// The plugin rejects with an Error that carries its own code (OSBarcodeError.swift).
const refuseWith = (code: string) => scan.mockRejectedValue(Object.assign(new Error('plugin message'), { code }))

afterEach(() => { vi.unstubAllGlobals(); scan.mockReset() })

describe('scanBarcode', () => {
  it.each(['0123456789012', 'AB 12'])('resolves %s exactly as read', async text => {
    enterApp()
    scan.mockResolvedValue({ ScanResult: text, format: 9 })
    await expect(scanBarcode()).resolves.toBe(text)
  })

  it('sends every option the plugin’s iOS side requires, for all formats', async () => {
    enterApp()
    scan.mockResolvedValue({ ScanResult: '1', format: 9 })
    await scanBarcode()
    // OSBARCScanParameters+Decodable.swift refuses a call without these five.
    expect(scan).toHaveBeenCalledExactlyOnceWith({ hint: 17, scanInstructions: ' ', scanButton: false, cameraDirection: 1, scanOrientation: 3 })
  })

  it('resolves null when the person closes the scanner', async () => {
    enterApp()
    refuseWith('OS-PLUG-BARC-0006')
    await expect(scanBarcode()).resolves.toBeNull()
  })

  it('rejects with CAMERA_DENIED when the camera permission is refused', async () => {
    enterApp()
    refuseWith('OS-PLUG-BARC-0007')
    await expect(scanBarcode()).rejects.toMatchObject({ code: 'CAMERA_DENIED' })
    await expect(scanBarcode()).rejects.toBeInstanceOf(Error)
  })

  it('rejects with a plain Error, without a code, for any other failure', async () => {
    enterApp()
    refuseWith('OS-PLUG-BARC-0004')
    const failure = await scanBarcode().catch((reason: unknown) => reason)
    expect(failure).toBeInstanceOf(Error)
    expect(failure).not.toHaveProperty('code')
  })

  it('rejects in a browser', () => expect(scanBarcode()).rejects.toBeInstanceOf(Error))
})
