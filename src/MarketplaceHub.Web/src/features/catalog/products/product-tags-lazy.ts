// Ürün etiketleri: the popovers load with their stylesheet the first time they open, not with the products list (its chunk
// budget). A popover anchored in the list is pinned to the screen when it opens (RrAnchor), so it must be there at that moment:
// the trigger loads the module first and opens after (whenOpen), every later open is at once.
import { isChunkLoadError, reloadIfBuildReplaced } from '../../../shared/lazy-page'
import type { ToastInput } from '../../../shared/toast-stack'

type AssignModule = typeof import('./TagAssignPopover')
type FilterModule = typeof import('./ProductTagFilterPop')

let assignModule: AssignModule | null = null
let filterModule: FilterModule | null = null

export const loadedAssign = () => assignModule
export const loadedFilter = () => filterModule
const loaders = {
  assign: () => import('./TagAssignPopover').then(module => (assignModule = module)),
  filter: () => import('./ProductTagFilterPop').then(module => (filterModule = module))
}

/** What the trigger shows when the popover's code could not be loaded (the press would otherwise do nothing). */
export const tagLoadFailedToast: ToastInput = {
  kind: 'error', title: 'Etiketler Açılamadı', message: 'Etiket penceresi yüklenemedi. Bağlantınızı kontrol edip yeniden deneyin.', key: 'product-tags-load', durationMs: 6000
}

/**
 * Opens a popover once its module is there: at once when it already is, else after it loaded. A load that fails is never
 * swallowed: a build a deploy replaced reloads the page once for the new one, as a screen's code does (lazy-page.ts); anything
 * else (the connection dropped) goes to `failed`, and the next press downloads again.
 */
export function whenOpen(kind: 'assign' | 'filter', open: () => void, failed: (error: unknown) => void, load: () => Promise<unknown> = loaders[kind]) {
  const loaded = kind === 'assign' ? assignModule : filterModule
  if (loaded) { open(); return }
  void load().then(open, async (error: unknown) => {
    if (isChunkLoadError(error) && await reloadIfBuildReplaced()) return
    failed(error)
  })
}
