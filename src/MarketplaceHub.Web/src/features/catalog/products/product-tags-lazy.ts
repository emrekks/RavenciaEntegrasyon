// Ürün etiketleri: the popovers load with their stylesheet the first time they open, not with the products list (its chunk
// budget). A popover anchored in the list is pinned to the screen when it opens (RrAnchor), so it must be there at that moment:
// the trigger loads the module first and opens after (whenOpen), every later open is at once.
type AssignModule = typeof import('./TagAssignPopover')
type FilterModule = typeof import('./ProductTagFilterPop')

let assignModule: AssignModule | null = null
let filterModule: FilterModule | null = null

export const loadedAssign = () => assignModule
export const loadedFilter = () => filterModule
const loadAssign = () => import('./TagAssignPopover').then(module => (assignModule = module))
const loadFilter = () => import('./ProductTagFilterPop').then(module => (filterModule = module))

/** Opens a popover once its module is there: at once when it already is, else after it loaded. */
export function whenOpen(kind: 'assign' | 'filter', open: () => void) {
  const loaded = kind === 'assign' ? assignModule : filterModule
  if (loaded) { open(); return }
  void (kind === 'assign' ? loadAssign() : loadFilter()).then(open, () => undefined)
}
