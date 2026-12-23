// The save after "Ürünü Oluştur" uploads every new image once, on the product, and gives each variant the stored copy
// by reference: the same file used to be uploaded again for every variant that showed it (an 18-row Beden × Renk
// product sent 72 uploads of 18 files). The server already stores one file per content hash, so the saved media
// are the same either way.

import { uniqueMediaUrls } from '../product-media-editor'

export type ReconcileItem ={ url: string; sortOrder: number }
export type PendingVariantUpload = { fileId: string; sortOrder: number }

// The address the reconcile endpoint accepts for an image already stored on this tenant's products.
export function storedProductMediaUrl(fileAssetId: string) {
  return `/api/v1/files/product-media/${fileAssetId}/content`
}

// A variant's media refs ('url|…' and 'file|<pending id>') as one reconcile list: a link as it is, a pending file
// by the stored copy its product upload made. A file with no stored copy is left for an upload of its own.
export function variantMediaReconcilePlan(mediaRefs: readonly string[], storedUrlByFileId: ReadonlyMap<string, string>, knownFileIds: ReadonlySet<string>) {
  const items: ReconcileItem[] = []
  const uploads: PendingVariantUpload[] = []
  mediaRefs.forEach((mediaRef, sortOrder) => {
    if (mediaRef.startsWith('url|')) items.push({ url: mediaRef.slice(4), sortOrder })
    else if (mediaRef.startsWith('file|')) {
      const fileId = mediaRef.slice(5)
      const storedUrl = storedUrlByFileId.get(fileId)
      if (storedUrl) items.push({ url: storedUrl, sortOrder })
      else if (knownFileIds.has(fileId)) uploads.push({ fileId, sortOrder })
    }
  })
  return { items, uploads }
}

// The strip's refs ('url|…', 'file|<pending id>') as the URLs the save writes, in the order shown: a link as it is, a
// new file by the stored copy its upload made (a file without one is left out), each picture once.
export function savedMediaOrder(stripRefs: readonly string[], storedUrlByFileId: ReadonlyMap<string, string>): string[] {
  return uniqueMediaUrls(stripRefs.flatMap(ref => {
    if (ref.startsWith('url|')) return [ref.slice(4)]
    const storedUrl = ref.startsWith('file|') ? storedUrlByFileId.get(ref.slice(5)) : undefined
    return storedUrl ? [storedUrl] : []
  }))
}

// The colours this save adds (no saved variant of that colour yet) whose rows got no picture: a new colour becomes its
// own card, which gets the pictures assigned to its variants and those without a colour (family-gallery-save.ts), so
// without an assignment it has none of its own (owner, MZ051BYC Kahverengi and Mürdüm, 11.11.2026). Nothing is matched
// by name or look: the owner assigns the pictures, the save says which colour lacks one.
type ColourRow = { key: string; options: Readonly<Record<string, string>>; mediaRefs: readonly string[] }
function unpicturedColours(rows: ReadonlyArray<ColourRow>, savedVariantIds: ReadonlySet<string>, isColourOption: (name: string) => boolean) {
  const colours = new Map<string, { label: string; rowKey: string; saved: boolean; pictured: boolean }>()
  for (const row of rows) {
    const label = Object.entries(row.options).find(([name, value]) => isColourOption(name) && value.trim())?.[1].trim()
    if (!label) continue
    const key = label.toLocaleLowerCase('tr-TR')
    const colour = colours.get(key) ?? { label, rowKey: row.key, saved: false, pictured: false }
    colour.saved ||= savedVariantIds.has(row.key)
    colour.pictured ||= row.mediaRefs.length > 0
    colours.set(key, colour)
  }
  return [...colours.values()].filter(colour => !colour.saved && !colour.pictured)
}

// What the save says about those colours (a hint: the product was saved, nothing failed). The facts are the picture icon's
// (variantMediaHint): `outgoing` gives, for a colour's first row, the pictures its icon's hint counts and whether its card's
// gallery is shared by several colours (and "trimmed" by pictures assigned to other colours). A colour on a shared gallery
// has no picture of its own for the panel, which holds a send that takes pictures until some are assigned
// (blockedByVariantPictures), so its sentence says that and counts the gallery's pictures; a colour on a card of its own goes with the
// unassigned pictures only. Each colour's sentence is said once, the colours with the same one together;
// each reads right both after "Atamazsanız" and after the colours' names.
export function newColourPictureHint(
  rows: ReadonlyArray<ColourRow>,
  savedVariantIds: ReadonlySet<string>,
  isColourOption: (name: string) => boolean,
  outgoing: (rowKey: string) => { pictures: number; shared?: { trimmed: boolean } }
): string | null {
  const colours = unpicturedColours(rows, savedVariantIds, isColourOption)
  if (!colours.length) return null
  const waits = 'görsel isteyen gönderimler atamanızı bekler'
  const groups = new Map<string, { labels: string[]; each: boolean; shared: boolean }>()
  for (const colour of colours) {
    const { pictures, shared } = outgoing(colour.rowKey)
    const said = shared
      ? pictures === 0 ? { text: 'görselsiz kalır, galeridekilerin hepsi başka renklere atanmış', each: false, shared: false }
        : shared.trimmed ? { text: `görselsiz sayılır (başka renge atanmamış ${pictures} görsel var), ${waits}`, each: true, shared: true }
          : { text: `görselsiz sayılır (galerideki ${pictures === 1 ? '' : `${pictures} `}görsel ortak), ${waits}`, each: true, shared: true }
      : pictures === 0 ? { text: 'kendi görseli olmadan kalır', each: false, shared: false } : { text: `yalnız atanmamış ${pictures} görselle gider`, each: true, shared: false }
    const group = groups.get(said.text) ?? { labels: [], each: said.each, shared: said.shared }
    group.labels.push(colour.label)
    groups.set(said.text, group)
  }
  const goes = groups.size === 1
    ? [...groups].map(([text, group]) => `${group.each && colours.length > 1 ? 'her biri ' : ''}${text}`)
    : [...groups].map(([text, group]) => `${group.labels.join(', ')} ${text}`)
  const separable = [...groups.values()].every(group => group.shared)
  return `Görsel atanmayan ${colours.length > 1 ? 'renkler' : 'renk'}: ${colours.map(colour => colour.label).join(', ')}. Atamazsanız ${goes.join('; ')}. Seçeneklere Görsel Ata'dan ${separable ? 'ayırabilirsiniz' : 'atayabilirsiniz'}.`
}

// Runs the tasks at most `limit` at a time and keeps the results in input order; the first failure is thrown
// once the tasks already started have settled.
export async function mapWithConcurrency<T, R>(items: readonly T[], limit: number, run: (item: T, index: number) => Promise<R>): Promise<R[]> {
  const results = new Array<R>(items.length)
  let next = 0
  let failure: { reason: unknown } | undefined
  async function worker() {
    while (!failure && next < items.length) {
      const index = next++
      try { results[index] = await run(items[index], index) } catch (reason) { failure ??= { reason } }
    }
  }
  await Promise.all(Array.from({ length: Math.max(1, Math.min(limit, items.length)) }, () => worker()))
  if (failure) throw failure.reason
  return results
}

// "Görseller yükleniyor (5/18)…" while the save still has noticeable work left.
export function mediaSaveProgressMessage(step: 'upload' | 'variants' | 'prices', done: number, total: number) {
  const label = step === 'upload' ? 'Görseller yükleniyor' : step === 'variants' ? 'Varyant görselleri kaydediliyor' : 'Kanal fiyatları kaydediliyor'
  return `${label} (${done}/${total})…`
}

// The queued new files after a save that stopped part-way: the ones it uploaded are on the product now and leave the
// queue (sending them again would add them twice); the rest stay for the next try.
export function mediaFilesLeftAfterFailedSave<T extends { id: string }>(files: readonly T[], uploadedIds: ReadonlySet<string>): T[] {
  return files.filter(file => !uploadedIds.has(file.id))
}
