import { nativeCall } from './native-app'

// The camera scanner of the iOS app: the official plugin @capacitor/barcode-scanner, called without its npm wrapper.
// The wrapper fills in the options left out; the Swift side refuses a call without them (OSBARCScanParameters+Decodable.swift).
const scanOptions = {
  // ALL. A hint names one format or all of them; the panel needs EAN-13, EAN-8, UPC, Code 128 and QR.
  hint: 17,
  scanInstructions: ' ',
  scanButton: false,
  // The back camera, held either way.
  cameraDirection: 1,
  scanOrientation: 3
}

// OSBarcodeError.swift.
const closedByPerson = 'OS-PLUG-BARC-0006'
const cameraRefused = 'OS-PLUG-BARC-0007'

/**
 * One scan. Resolves the scanned text exactly as read, or null when the user closed the scanner. Rejects with an Error whose
 * code is 'CAMERA_DENIED' when the camera permission is refused, and with a plain Error for any other failure.
 */
export async function scanBarcode(): Promise<string | null> {
  try {
    return (await nativeCall<{ ScanResult: string }>('CapacitorBarcodeScanner', 'scanBarcode', scanOptions)).ScanResult
  } catch (cause) {
    const code = (cause as { code?: unknown }).code
    if (code === closedByPerson) return null
    const failure = new Error('Barcode scan failed.', { cause })
    throw code === cameraRefused ? Object.assign(failure, { code: 'CAMERA_DENIED' }) : failure
  }
}
