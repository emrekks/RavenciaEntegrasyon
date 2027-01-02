const storedProductMediaPath = /^\/api\/v1\/files\/product-media\/[0-9a-f]{8}-[0-9a-f]{4}-[1-8][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}\/content$/iu

export function isStoredProductMediaUrl(value: string): boolean {
  return storedProductMediaPath.test(value.trim())
}

export function publicProductMediaUrls(urls: string[]): string[] {
  return urls.filter(url => !isStoredProductMediaUrl(url))
}

export function reorderItems<T>(items: T[], sourceIndex: number, targetIndex: number): T[] {
  if (sourceIndex < 0 || targetIndex < 0 || sourceIndex >= items.length || targetIndex >= items.length || sourceIndex === targetIndex) return items

  const next = [...items]
  const [moved] = next.splice(sourceIndex, 1)
  next.splice(targetIndex, 0, moved)
  return next
}

// The form compares every picture with every other on each render; an address is taken apart once (an opening form spent a quarter of
// a second here on a phone).
const keys = new Map<string, string>()

export function mediaImageKey(value: string): string {
  const known = keys.get(value)
  if (known !== undefined) return known
  let address = value.trim()
  try {
    const url = new URL(address)
    if (url.protocol === 'https:') address = url.origin + url.pathname
  } catch { /* Stored media uses a same-origin relative path. */ }
  const key = address.replace(/\/+$/u, '').toLocaleLowerCase('en-US')
  if (keys.size > 5000) keys.clear()
  keys.set(value, key)
  return key
}

export function uniqueMediaUrls(urls: string[]): string[] {
  const seen = new Set<string>()
  return urls.filter(url => {
    const key = mediaImageKey(url)
    if (!key || seen.has(key)) return false
    seen.add(key)
    return true
  })
}

export function mediaUrlsInPreferredOrder(currentUrls: string[], preferredUrls: string[]): string[] {
  const remaining = [...currentUrls]
  const ordered: string[] = []
  for (const preferred of preferredUrls) {
    const index = remaining.findIndex(url => mediaImageKey(url) === mediaImageKey(preferred))
    if (index < 0) continue
    ordered.push(remaining[index])
    remaining.splice(index, 1)
  }
  return [...ordered, ...remaining]
}

// The "Görseller" strip as one ordered list: saved pictures ('url|…') and new files not saved yet ('file|<id>'). `order`
// is the strip as the user last arranged it and keeps where the files stand among the pictures; the pictures' own order
// comes from `urls`. A picture it does not know goes after the last picture it places, a file it does not know at the end.
export function mediaStripRefs(urls: readonly string[], fileIds: readonly string[], order: readonly string[]): string[] {
  const urlQueue = urls.map(url => `url|${url}`)
  const fileQueue = fileIds.map(id => `file|${id}`)
  const urlKeys = new Set(urls.map(mediaImageKey))
  const knownFileIds = new Set(fileIds)
  const strip: string[] = []
  let lastUrlIndex = -1
  for (const ref of order) {
    const isFile = ref.startsWith('file|') && knownFileIds.has(ref.slice(5))
    const isUrl = ref.startsWith('url|') && urlKeys.has(mediaImageKey(ref.slice(4)))
    const next = isFile ? fileQueue.shift() : isUrl ? urlQueue.shift() : undefined
    if (!next) continue
    strip.push(next)
    if (isUrl) lastUrlIndex = strip.length - 1
  }
  strip.splice(lastUrlIndex + 1, 0, ...urlQueue)
  return [...strip, ...fileQueue]
}

// A strip tile's place among the card's own pictures, new files included (the family's other colours do not count):
// 0 is the main picture ("Ana görsel"), whatever its kind.
export function mediaStripOwnPosition(strip: readonly string[], index: number, ownUrlKeys: ReadonlySet<string>): number {
  return strip.slice(0, index).filter(ref => ref.startsWith('file|') || ownUrlKeys.has(mediaImageKey(ref.slice(4)))).length
}

export function mediaRefsEqual(current: string[], original: string[]): boolean {
  return current.length === original.length && current.every((reference, index) => reference === original[index])
}

export function modelCodeForExistingVariant(inputValue: string, initialValue: string, existingValue: string | null | undefined): string | null {
  const requested = inputValue.trim()
  if (requested === initialValue.trim()) return existingValue?.trim() || null
  return requested || null
}
