import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// What the window downloads as it opens, in the editor's window and in the saved products' one. Each test loads the window
// afresh, with the downloads it watches or fails.
const actionModules = ['./quick-price-adjust', './quick-edit-applied', './quick-edit-report', './quick-edit-cost-write']

let container: HTMLDivElement
let root: Root
let stop: (() => void) | undefined

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  vi.resetModules()
  container = document.createElement('div')
  document.body.append(container)
})

afterEach(() => {
  act(() => root?.unmount())
  container.remove()
  stop?.()
  for (const path of [...actionModules, './quick-edit-draft-apply', '../../../shared/new-build']) vi.doUnmock(path)
})

const rows = [{ key: 'b-s', optionSignature: 'Renk:Bej|Beden:S', options: { Renk: 'Bej', Beden: 'S' }, sku: 'SKU-b-s', barcode: '', stock: 3, salePrice: 100, listPrice: 120, costPrice: null }]
const editorDraft = { title: 'Gömlek', modelCode: 'MZ070', rows, onApply: () => undefined }
type Modal = typeof import('./ProductQuickEditModal').ProductQuickEditModal
const windowOf = (ProductQuickEditModal: Modal, draft?: typeof editorDraft) => <QueryClientProvider client={new QueryClient()}><MemoryRouter><ProductQuickEditModal onClose={() => undefined} draft={draft} /></MemoryRouter></QueryClientProvider>
const editorWindow = (ProductQuickEditModal: Modal) => windowOf(ProductQuickEditModal, editorDraft)

async function open(inEditor: boolean) {
  const { ProductQuickEditModal } = await import('./ProductQuickEditModal')
  root = createRoot(container)
  await act(async () => { root.render(windowOf(ProductQuickEditModal, inEditor ? editorDraft : undefined)) })
}

/** The downloads asked for while the window opens. */
async function askedFor(inEditor: boolean) {
  const asked: string[] = []
  for (const path of [...actionModules, './quick-edit-draft-apply']) vi.doMock(path, () => { asked.push(path); return vi.importActual(path) })
  await open(inEditor)
  await vi.dynamicImportSettled()
  return asked.sort()
}

// The cost writer's file is gone, as after a new release: Vite announces it (vite:preloadError) before the import rejects,
// and the app then asks the server whether a new release is out (readServerEntry) to reload the page.
async function openWithAMissingFile(inEditor: boolean) {
  const readServerEntry = vi.fn(async () => '/assets/index-old.js')
  vi.doMock('../../../shared/new-build', () => ({ ownBuildEntry: '/assets/index-old.js', readServerEntry }))
  // Held until the apply code is in: its download holds every reload off while it is under way (loadWithoutReload).
  let answer!: () => void
  const held = new Promise<void>(resolve => { answer = resolve })
  vi.doMock('./quick-edit-cost-write', async () => {
    await held
    window.dispatchEvent(new Event('vite:preloadError', { cancelable: true }))
    throw new Error('Failed to fetch dynamically imported module')
  })
  const { listenForPreloadErrors } = await import('../../../shared/lazy-page')
  stop = listenForPreloadErrors()
  await open(inEditor)
  await (await import('./quick-edit-loaders')).loadDraftApply()
  answer()
  await vi.dynamicImportSettled()
  return readServerEntry
}

describe('the code the quick edit window downloads as it opens', () => {
  it('is only the apply code in the editor window', async () => {
    expect(await askedFor(true)).toEqual(['./quick-edit-draft-apply'])
  })

  it('is what Uygula and Kaydet need in the saved products window', async () => {
    expect(await askedFor(false)).toEqual([...actionModules].sort())
  })

  // No download has answered when the first draw ends (act without await): a row loaded on demand would still be its fallback.
  it('draws the apply row of the editor window with the window, waiting for no download', async () => {
    const { ProductQuickEditModal } = await import('./ProductQuickEditModal')
    root = createRoot(container)
    act(() => root.render(editorWindow(ProductQuickEditModal)))
    expect(document.body.querySelector('.rr-qe-bar')).not.toBeNull()
    await act(async () => { await vi.dynamicImportSettled() })
  })

  it('cannot reload the editor page when a file of theirs is gone', async () => {
    expect(await openWithAMissingFile(true)).not.toHaveBeenCalled()
  })

  it('still asks for the reload in the saved products window', async () => {
    expect(await openWithAMissingFile(false)).toHaveBeenCalled()
  })
})
