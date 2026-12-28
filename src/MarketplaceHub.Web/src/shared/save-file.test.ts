import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { saveCancelled, safeFileName, saveFailedMessage, saveFile, saveText } from './save-file'

// Node's file system and Buffer without @types/node, as no-middle-dot.test.ts reads files.
const node = globalThis as unknown as { process: { getBuiltinModule(name: string): unknown }; Buffer: { from(bytes: Uint8Array): { toString(encoding: 'base64'): string } } }
const fs = node.process.getBuiltinModule('node:fs') as { readFileSync(path: URL, encoding: 'utf8'): string; readdirSync(path: URL, options: { recursive: true }): string[] }

const createObjectURL = vi.fn((_blob: Blob) => 'blob:x')
const revokeObjectURL = vi.fn()
let clicked: Array<{ download: string; href: string; attached: boolean }>

beforeEach(() => {
  vi.useFakeTimers()
  clicked = []
  createObjectURL.mockClear(); revokeObjectURL.mockClear()
  Object.assign(URL, { createObjectURL, revokeObjectURL })
  vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) {
    clicked.push({ download: this.download, href: this.href, attached: this.isConnected })
  })
})
afterEach(() => { vi.useRealTimers(); vi.restoreAllMocks(); vi.unstubAllGlobals() })

describe('in a browser', () => {
  it('clicks one download link, removes it and frees the address after 10 s', async () => {
    const saved = saveFile(new Blob(['a']), 'x.csv')
    // Before any await: a browser only allows the download while the person's click is being handled.
    expect(clicked).toEqual([{ download: 'x.csv', href: 'blob:x', attached: true }])
    await saved
    expect(document.querySelector('a')).toBeNull()
    vi.advanceTimersByTime(9_999)
    expect(revokeObjectURL).not.toHaveBeenCalled()
    vi.advanceTimersByTime(1)
    expect(revokeObjectURL).toHaveBeenCalledExactlyOnceWith('blob:x')
  })
  it('saves text as a blob of the given type', async () => {
    await saveText('a;b', 'x.csv', 'text/csv;charset=utf-8')
    const blob = createObjectURL.mock.calls[0][0]
    expect(blob.type).toBe('text/csv;charset=utf-8')
    expect(blob.size).toBe(3)
    expect(clicked[0].download).toBe('x.csv')
  })
})

describe('in the app', () => {
  const uri = 'file:///var/mobile/Library/Caches/x.xlsx'
  const steps: string[] = []
  const writeFile = vi.fn(async (_options: { path: string; data: string; directory: string }) => { steps.push('write'); return { uri } })
  const share = vi.fn(async (_options: { files: string[] }) => { steps.push('share'); return { activityType: '' } })
  const deleteFile = vi.fn(async (_options: { path: string; directory: string }) => { steps.push('delete') })
  const rmdir = vi.fn(async (_options: { path: string; directory: string; recursive: boolean }) => { steps.push('rmdir') })
  beforeEach(() => {
    steps.length = 0
    writeFile.mockClear(); share.mockClear(); deleteFile.mockClear(); rmdir.mockClear()
    const plugins = { Filesystem: { writeFile, deleteFile, rmdir }, Share: { share } }
    vi.stubGlobal('Capacitor', { Plugins: plugins, isNativePlatform: () => true })
  })

  it.each([0, 1, 2, 3, 3 * 1024 * 1024 + 1])('writes %i bytes as base64 to the cache and shares the written file', async size => {
    const bytes = Uint8Array.from({ length: size }, (_, index) => (index * 31 + (index >> 8)) & 255)
    await saveFile(new Blob([bytes]), 'rapor/ek.xlsx')
    const written = writeFile.mock.calls[0][0]
    // Compared as a boolean: a failed comparison of megabytes would print them.
    expect(written.data === node.Buffer.from(bytes).toString('base64')).toBe(true)
    expect(written).toMatchObject({ path: expect.stringMatching(/^[^/]+\/rapor-ek\.xlsx$/), directory: 'CACHE', recursive: true })
    expect(written).not.toHaveProperty('encoding')
    expect(share).toHaveBeenCalledExactlyOnceWith({ files: [uri] })
    expect(clicked).toEqual([])
  })
  it('rejects in Turkish when the file cannot be written, and shares nothing', async () => {
    writeFile.mockRejectedValueOnce(new Error('disk full'))
    await expect(saveFile(new Blob(['a']), 'x.csv')).rejects.toThrow(saveFailedMessage)
    expect(share).not.toHaveBeenCalled()
  })
  it('leaves no part of the file behind when the write fails half-way', async () => {
    writeFile.mockRejectedValueOnce(new Error('disk full'))
    await saveFile(new Blob(['a']), 'x.csv').catch(() => undefined)
    const { path } = writeFile.mock.calls[0][0]
    expect(deleteFile).toHaveBeenCalledExactlyOnceWith({ path, directory: 'CACHE' })
    expect(rmdir).toHaveBeenCalledExactlyOnceWith({ path: path.split('/')[0], directory: 'CACHE', recursive: true })
  })
  it('removes the folder of the save, also when the file was already gone', async () => {
    deleteFile.mockRejectedValueOnce(new Error('no such file'))
    await saveFile(new Blob(['a']), 'x.csv')
    expect(rmdir).toHaveBeenCalledExactlyOnceWith({ path: writeFile.mock.calls[0][0].path.split('/')[0], directory: 'CACHE', recursive: true })
  })
  it('deletes the written file only once the share is over', async () => {
    await saveFile(new Blob(['a']), 'x.csv')
    expect(steps).toEqual(['write', 'share', 'delete', 'rmdir'])
    expect(deleteFile).toHaveBeenCalledExactlyOnceWith({ path: writeFile.mock.calls[0][0].path, directory: 'CACHE' })
  })
  it('rejects in Turkish with the error of the share when the sheet is dismissed, and still deletes the file', async () => {
    const canceled = new Error('Share canceled')
    share.mockRejectedValueOnce(canceled)
    deleteFile.mockRejectedValueOnce(new Error('no such file'))
    const failure = await saveFile(new Blob(['a']), 'x.csv').catch((reason: unknown) => reason)
    expect(failure).toMatchObject({ message: saveFailedMessage, cause: canceled })
    expect(deleteFile).toHaveBeenCalledExactlyOnceWith({ path: writeFile.mock.calls[0][0].path, directory: 'CACHE' })
  })
  it('is saved even when the file cannot be deleted afterwards', async () => {
    deleteFile.mockRejectedValueOnce(new Error('no such file'))
    await expect(saveFile(new Blob(['a']), 'x.csv')).resolves.toBeUndefined()
  })
  it('writes each save to a folder of its own, so a second tap never deletes the file still being shared', async () => {
    await Promise.all([saveFile(new Blob(['a']), 'x.csv'), saveFile(new Blob(['a']), 'x.csv')])
    const paths = writeFile.mock.calls.map(([options]) => options.path)
    expect(new Set(paths).size).toBe(2)
  })
  it('downloads as a browser does in an app build without the plugins', async () => {
    vi.stubGlobal('Capacitor', { Plugins: {}, isNativePlatform: () => true })
    await saveFile(new Blob(['a']), 'x.csv')
    expect(clicked).toHaveLength(1)
  })
})

describe('safeFileName', () => {
  it('replaces path separators and control characters, and keeps Turkish letters and spaces', () => {
    expect(safeFileName('rapor/ek: ğüş.xlsx')).toBe('rapor-ek- ğüş.xlsx')
    expect(safeFileName('a\\b\n\u007fc.csv')).toBe('a-b--c.csv')
  })
  it('cuts a long name to 120 characters and keeps the extension', () => {
    const name = safeFileName(`${'ş'.repeat(300)}.xlsx`)
    expect(name).toHaveLength(120)
    expect(name.endsWith('ş.xlsx')).toBe(true)
    expect(safeFileName('a'.repeat(300))).toHaveLength(120)
  })
  it('never cuts a two-part character in half', () => expect(safeFileName(`a${'😀'.repeat(100)}.csv`)).toBe(`a${'😀'.repeat(57)}.csv`))
  it('gives a name to what would be a folder or nothing', () => {
    for (const name of ['', '  ', '.', '..']) expect(safeFileName(name)).toBe('dosya')
  })
})

describe('every download goes through saveFile', () => {
  const parent = '../'
  const srcRoot = new URL(parent, import.meta.url)
  const sources = fs.readdirSync(srcRoot, { recursive: true }).map(path => path.replaceAll('\\', '/'))
    .filter(path => /\.tsx?$/.test(path) && !/\.test\.tsx?$/.test(path) && !path.startsWith('test/'))

  it('no other source file makes a download link', () => {
    expect(sources.length).toBeGreaterThan(300)
    const found = sources.filter(path => {
      const text = fs.readFileSync(new URL(path, srcRoot), 'utf8')
      return /\.download\s*=(?!=)/.test(text) || /\bdownload=/.test(text) && /href=\{?["'`]data:/.test(text)
    })
    expect(found).toEqual(['shared/save-file.ts'])
  })

  // The browser downloads these by itself; in the app installNativeLinkHandling saves every link under /api/. A new one is
  // added here only when its address starts with /api/.
  it('the only download links are the known ones to server files', () => {
    const found = sources.flatMap(path => (fs.readFileSync(new URL(path, srcRoot), 'utf8')
      .match(/<a\s(?:=>|[^>])*?\sdownload(?=[\s=/>])/g) ?? []).map(() => path))
    expect(found.sort()).toEqual([
      'features/catalog/products/ProductTransferDialog.tsx',
      'features/marketplace/orders/ShipmentPages.tsx',
      'features/marketplace/orders/orders-page/OrderReferenceRow.tsx',
      'features/platform/TenantWindow.tsx'
    ])
  })
})

it('tells a closed share sheet from a failure (F2-2)', () => {
  expect(saveCancelled(new Error(saveFailedMessage, { cause: new Error('Share canceled') }))).toBe(true)
  expect(saveCancelled(new Error(saveFailedMessage, { cause: new Error('disk full') }))).toBe(false)
  expect(saveCancelled(null)).toBe(false)
})
