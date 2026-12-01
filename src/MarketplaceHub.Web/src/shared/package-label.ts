// Orders without a real marketplace package (Pazarama, PttAVM) get a virtual package id `order:{orderNumber}`: an internal
// key, never shown. Its code is the order number the screen already shows, so a package number that is the virtual key
// counts as "no package number" (null) and its line is left out; a real number is shown as it is. The stored id and API
// payloads stay as they are.
const virtualPackagePrefix = /^order:/u

export function isVirtualPackage(value: string | null | undefined): boolean {
  return value != null && virtualPackagePrefix.test(value)
}

// The package number to show, or null when there is none to show (missing, blank or the virtual order key).
export function formatPackageLabel(value: string | null | undefined): string | null {
  if (value == null || isVirtualPackage(value)) return null
  return value.trim() === '' ? null : value
}
