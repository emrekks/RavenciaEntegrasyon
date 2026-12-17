// The server of the bulk publish window's tests: four colour cards of three models in two panel categories, on Trendyol and
// Hepsiburada. Trendyol has both categories and lacks the value XL in each; Hepsiburada has none, and a category saved there brings its
// fields, and with them its own XL. `material` gives both categories the required attribute Materyal, which no model has.
type ApiModule = typeof import('../shared/api')
type Attribute = { id: string; version: number; code: string; name: string; dataType: string; roles: string[]; values: Array<{ id: string; value: string }> }
type Card = { id: string; modelCode: string; description: string; attributes: Array<{ attributeId: string; valueId: string }>; [key: string]: unknown }
export type WorldFailure = { model: string; code: string; message: string; productIds: string[] }

const attribute = (id: string, name: string, values: string[], role = 'OPTION'): Attribute => ({
  id, version: 1, code: role === 'OPTION' ? `option-${id}` : id, name, dataType: role === 'OPTION' ? 'LIST' : 'SINGLE_SELECT', roles: [role], values: values.map(value => ({ id: `${id}-${value}`, value }))
})
const requirement = (item: Attribute, displayOrder: number, isWebColor = false) =>
  ({ attributeId: item.id, isRequired: true, allowsCustomValue: false, displayOrder, role: item.roles[0], isWebColor, attribute: item })
const variant = (id: string, code: string, size: string) => ({
  id: `${id}-${size}`, sku: `${code}-${size}`, barcode: `${id}${size}`, modelCode: code, optionSignature: '', options: { Renk: 'Siyah', Beden: size },
  desi: 0.5, listPrice: 120, salePrice: 100, mediaUrls: ['https://cdn.example/a.jpg'], attributes: []
})
const card = (id: string, code: string, categoryId: string): Card => ({
  id, title: `${code} ${id}`, description: 'Açıklama', brandId: 'b', categoryId, warrantyMonths: 0, modelCode: code, familyKey: code,
  variants: [variant(id, code, 'M'), variant(id, code, 'XL')], mediaUrls: ['https://cdn.example/a.jpg'], primaryImageUrl: null, attributes: []
})

const options = [requirement(attribute('renk', 'Renk', ['Siyah']), 1, true), requirement(attribute('beden', 'Beden', ['M', 'XL']), 2)]
const material = requirement(attribute('materyal', 'Materyal', ['Pamuk', 'Keten'], 'ATTRIBUTE'), 3)

const fresh = () => ({
  products: { a1: card('a1', 'MZ01', 'bluz'), a2: card('a2', 'MZ01', 'bluz'), b1: card('b1', 'MZ02', 'bluz'), c1: card('c1', 'MZ03', 'gomlek') } as Record<string, Card>,
  material: false,
  // "store:panel category" → the store's category; the stores whose XL is mapped.
  mapped: new Map([['ty:bluz', '10'], ['ty:gomlek', '20']]),
  values: new Set<string>(),
  // A panel category whose mapping is refused; models an attribute write leaves, with the reason.
  refuse: null as null | string,
  refusedModels: {} as Record<string, string>,
  posts: [] as Array<{ path: string; body: Record<string, unknown> }>,
  calls: [] as string[]
})
export const world = fresh()
export const resetWorld = (changes: Partial<ReturnType<typeof fresh>> = {}) => Object.assign(world, fresh(), changes)

// POST /products/bulk-attribute: every colour card of the named models takes the value, a refused model is named.
function writeAttribute(body: Record<string, unknown>) {
  const { attributeId, items } = body as { attributeId: string; items: Array<{ productIds: string[]; values: Array<{ valueId: string }> }> }
  const failures: WorldFailure[] = []
  for (const { productIds, values } of items) for (const code of new Set(productIds.map(id => world.products[id].modelCode))) {
    const message = world.refusedModels[code]
    if (message) { failures.push({ model: code, code: 'CHANGED_MEANWHILE', message, productIds: productIds.filter(id => world.products[id].modelCode === code) }); continue }
    for (const product of Object.values(world.products)) if (product.modelCode === code) world.products[product.id] = { ...product, attributes: [{ attributeId, valueId: values[0].valueId }] }
  }
  return { updated: 0, unchanged: 0, models: 0, failures }
}

const sizes = { snapshotId: 'sizes', items: [{ externalId: 's-m', name: 'M', isActive: true }, { externalId: 's-xl', name: 'XL', isActive: true }] }
const mappedSize = (localId: string, externalId: string) => ({ localId, externalId, snapshotId: 'sizes', status: 'VERIFIED' })
const categories = [
  { externalId: '10', name: 'Kadın Bluz', path: 'Giyim > Kadın Bluz', isActive: true, isLeaf: true }, { externalId: '20', name: 'Gömlek', path: 'Giyim > Gömlek', isActive: true, isLeaf: true }
]

function respond(original: ApiModule, path: string, init?: RequestInit) {
  const url = new URL(path, 'http://x')
  const method = init?.method ?? 'GET'
  const store = url.searchParams.get('connectionId') ?? ''
  const id = url.pathname.split('/').pop()!
  const body = init?.body ? JSON.parse(String(init.body)) as Record<string, unknown> : {}
  world.calls.push(`${method} ${path}`)
  if (method === 'POST') { world.posts.push({ path, body }); return writeAttribute(body) }
  if (/^\/products\/\w+$/.test(url.pathname)) return world.products[id]
  if (url.pathname.endsWith('/attribute-requirements')) return world.material ? [...options, material] : options
  if (url.pathname.includes('/publication-status/')) return { actualStatus: 'UNKNOWN', lastJobStatus: null }
  if (url.pathname.startsWith('/mappings/categories/')) {
    if (method === 'PUT') {
      if (world.refuse === id) throw new original.ApiRequestError('Kategori kapalı.', 422, 'ACTIVE_LEAF_CATEGORY_REQUIRED')
      world.mapped.set(`${String(body.connectionId)}:${id}`, String(body.externalId))
      return { version: 1 }
    }
    const externalId = world.mapped.get(`${store}:${id}`)
    return externalId ? { externalId, snapshotId: 'cats', status: 'VERIFIED', version: 1 } : null
  }
  if (url.pathname === '/reference-data/categories') return { snapshotId: 'cats', items: categories }
  if (/^\/reference-data\/categories\/\w+\/attributes$/.test(url.pathname)) return { snapshotId: 'attrs', items: [{ externalId: 'size', name: 'Beden', isActive: true, isRequired: true, allowsCustomValue: false }] }
  if (url.pathname === '/mappings/attributes') return [{ localId: 'beden', externalId: 'size', snapshotId: 'attrs', status: 'VERIFIED' }]
  if (url.pathname.startsWith('/reference-data/') && url.pathname.endsWith('/attribute-values')) return { size: sizes }
  if (url.pathname.endsWith('/values')) return sizes
  if (url.pathname === '/mappings/attribute-values/batch') return { size: [mappedSize('beden-M', 's-m'), ...(world.values.has(store) ? [mappedSize('beden-XL', 's-xl')] : [])] }
  if (url.pathname.startsWith('/mappings/attribute-values/') && method === 'PUT') { world.values.add(String(body.connectionId)); return { version: 1 } }
  return []
}

/** The api module with the world behind it: `vi.mock('…/shared/api', async original => (await import('…/test/publish-gaps-world')).worldApi(await original()))`. */
export function worldApi(original: ApiModule) {
  const answer = (path: string, init?: RequestInit) => Promise.resolve().then(() => respond(original, path, init))
  return { ...original, hubApi: answer, hubPoll: answer, loadAllPages: () => Promise.resolve({ items: [{ id: 'bluz', name: 'Bluz' }, { id: 'gomlek', name: 'Gömlek' }], nextCursor: null, hasMore: false }) }
}
