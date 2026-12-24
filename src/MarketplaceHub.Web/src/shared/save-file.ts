import { nativeCall, nativeHas } from './native-app'

// The one way the panel hands a file to the person. A browser downloads it. The iOS app's web view has no downloads, so
// there the file is written to the app's cache, offered in the share sheet ("Dosyalara Kaydet", mail, print…) and deleted.

/** What the page says when saveFile rejects. */
export const saveFailedMessage = 'Dosya kaydedilemedi.'

/** Closing the share sheet without choosing is a choice, not a failure: saveFile rejects (nothing was saved), a screen stays quiet. */
export function saveCancelled(reason: unknown) {
  return /cancel/i.test(((reason as Error | null)?.cause as Error | undefined)?.message ?? '')
}

/** Saves bytes under a name: a download in a browser, the iOS share/save sheet in the app. Rejects when the app could not write or share. */
export async function saveFile(blob: Blob, fileName: string): Promise<void> {
  // Nothing is awaited before the click: a browser allows the download only while the person's own click is handled.
  if (!nativeHas('saveFile')) { downloadInBrowser(blob, fileName); return }
  try {
    const data = toBase64(new Uint8Array(await blob.arrayBuffer()))
    // No encoding: the Filesystem plugin then reads the data as base64 and writes the bytes.
    // A folder per save: a second tap on the same export must not delete the file the first one is still sharing.
    const folder = { path: crypto.randomUUID(), directory: 'CACHE' }
    const file = { ...folder, path: `${folder.path}/${safeFileName(fileName)}` }
    try {
      const { uri } = await nativeCall<{ uri: string }>('Filesystem', 'writeFile', { ...file, data, recursive: true })
      // Rejects too when the person closes the sheet without choosing anything.
      await nativeCall('Share', 'share', { files: [uri] })
    } finally {
      // Exports hold customer data and the backup key: none stays behind, nor the part of one that a failed write left.
      // A failed delete changes nothing about the save.
      await nativeCall('Filesystem', 'deleteFile', file).catch(() => undefined)
      await nativeCall('Filesystem', 'rmdir', { ...folder, recursive: true }).catch(() => undefined)
    }
  } catch (cause) {
    // The plugins' own messages are English.
    throw new Error(saveFailedMessage, { cause })
  }
}

/** saveFile for text a page built itself (CSV, JSON). */
export function saveText(content: string, fileName: string, type: string): Promise<void> {
  return saveFile(new Blob([content], { type }), fileName)
}

const maximumNameLength = 120

/** A name safe for a file system: path separators and control characters replaced by "-", the extension kept, at most 120 characters. */
export function safeFileName(name: string): string {
  const clean = name.replace(/[/\\:\p{Cc}]/gu, '-').trim()
  if (/^\.*$/.test(clean)) return 'dosya'
  if (clean.length <= maximumNameLength) return clean
  const extension = /\.[a-z0-9]{1,10}$/i.exec(clean)?.[0] ?? ''
  // The cut may fall inside a two-part character (an emoji): its left half goes too.
  return clean.slice(0, maximumNameLength - extension.length).replace(/[\uD800-\uDBFF]$/, '') + extension
}

function downloadInBrowser(blob: Blob, fileName: string) {
  const url = URL.createObjectURL(blob)
  const anchor = document.createElement('a')
  anchor.href = url; anchor.download = fileName
  document.body.append(anchor); anchor.click(); anchor.remove()
  window.setTimeout(() => URL.revokeObjectURL(url), 10_000)
}

// In pieces: String.fromCharCode takes only so many arguments. A multiple of three bytes, so no piece but the last is padded.
const base64PieceBytes = 3 * 8192
function toBase64(bytes: Uint8Array) {
  const pieces: string[] = []
  for (let start = 0; start < bytes.length; start += base64PieceBytes) pieces.push(btoa(String.fromCharCode(...bytes.subarray(start, start + base64PieceBytes))))
  return pieces.join('')
}
