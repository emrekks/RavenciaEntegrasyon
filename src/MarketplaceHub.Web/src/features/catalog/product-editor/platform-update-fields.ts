// "Platformlarda Güncelle": which product and sales fields go to which marketplace. The fields are picked in groups;
// each marketplace takes them in the requests its API has, and a request always carries all of its fields. A card
// therefore lists what really goes, including a field that was not picked but rides in the same request.

import { hepsiburadaNarrowContentBulkEnabled, hepsiburadaNarrowFields } from './hepsiburada-narrow-content'

export type PlatformUpdateField = 'TITLE' | 'DESCRIPTION' | 'IMAGES' | 'ATTRIBUTES' | 'WARRANTY' | 'DESI' | 'DELIVERY' | 'PRICE' | 'STOCK' | 'VAT_RATE'
export type PlatformUpdateGroupKey = 'product' | 'shipping' | 'sales'

// linked: what a group shows that cannot be picked on its own; it goes whenever `with` goes.
export type PlatformUpdateLinkedField = { label: string; with: PlatformUpdateField }
export type PlatformUpdateGroup = { key: PlatformUpdateGroupKey; label: string; fields: { key: PlatformUpdateField; label: string }[]; linked?: PlatformUpdateLinkedField[] }

export const platformUpdateGroups: PlatformUpdateGroup[] = [
  {
    key: 'product',
    label: 'Ürün Bilgileri',
    fields: [
      { key: 'TITLE', label: 'Ürün Adı' },
      { key: 'DESCRIPTION', label: 'Açıklama' },
      { key: 'IMAGES', label: 'Görseller' },
      { key: 'ATTRIBUTES', label: 'Kategori Özellikleri' },
      { key: 'WARRANTY', label: 'Garanti Süresi' }
    ],
    linked: [
      { label: 'Renk / Beden', with: 'ATTRIBUTES' },
      { label: 'Menşei', with: 'ATTRIBUTES' }
    ]
  },
  {
    key: 'shipping',
    label: 'Kargo ve Teslimat',
    fields: [
      { key: 'DESI', label: 'Desi' },
      { key: 'DELIVERY', label: 'Teslimat Süresi' }
    ]
  },
  {
    key: 'sales',
    label: 'Satış Bilgileri',
    fields: [
      { key: 'PRICE', label: 'Fiyat' },
      { key: 'STOCK', label: 'Stok' },
      { key: 'VAT_RATE', label: 'KDV Oranı' }
    ]
  }
]

export const platformUpdateFieldKeys: PlatformUpdateField[] = platformUpdateGroups.flatMap(group => group.fields.map(field => field.key))
const salesPartKeys = new Set<PlatformUpdateField>(['PRICE', 'STOCK'])
const fieldLabel = new Map(platformUpdateGroups.flatMap(group => group.fields.map(field => [field.key, field.label] as const)))

// One request of a marketplace: its fields always go together. sends: the dialog's fields as the card names them (list
// and sale price apart); extra: what the request also carries that is not a pick of the dialog; carries: the sales parts
// (price, stock) it sends along although not picked (Hepsiburada's price takes the panel stock with it, PriceStockParts).
type PlatformUpdateRequest = { fields: PlatformUpdateField[]; sends: string[]; extra?: string[]; carries?: PlatformUpdateField[] }
// wholeCard: the marketplace takes the product in one request (price and stock included), so whatever is picked goes as the
// product request and nothing goes to the separate price and stock send.
// alone: the fields that go on their own in place of the request holding them when no other product field is picked (Hepsiburada: a
// narrow ticket-api item with the identity and the picked fields, no category needed); aloneFromList: those that do so from the
// Ürünler list's window too.
// unapprovedWholeCard: a card the marketplace has not approved yet takes any product field as the whole card, pictures included
// (Trendyol's unapproved-bulk-update, server ProductUpdateComposer); price and stock still go apart.
type PlatformUpdateProfile = { requests: PlatformUpdateRequest[]; note?: string; wholeCard?: boolean; alone?: PlatformUpdateField[]; aloneFromList?: PlatformUpdateField[]; unapprovedWholeCard?: boolean }

// From the adapters (TrendyolWriteComposers, HepsiburadaProductUpdateComposer, PriceInventoryComposer):
// - Trendyol, approved product: content-bulk-update carries only the picked content fields (title, description,
//   images, attributes: Trendyol takes a partial update there, the attributes always as the whole list with colour,
//   size and Menşei), variant-bulk-update per barcode with only the picked desi or VAT rate (a
//   partial update; no stock code or origin, a null would delete the field), delivery-info-bulk-update (the product card's Teslimat Süresi); price-and-inventory takes the price (list and sale
//   together) and the stock apart. Trendyol takes no warranty.
// - Hepsiburada: one product update per hbSku with name, description, barcode, attributes, VAT, warranty, desi and
//   images (Ürün Adı, Açıklama and Görseller alone, no other product field picked: a narrow item with hbSku, merchantSku and
//   these, which needs no category mapping; HepsiburadaProductUpdateComposer.NarrowItem); the listing shipping-info upload takes the dispatch time (DispatchTime, the card's Teslimat Süresi) alone;
//   inventory-uploads needs the stock beside the sale price, so a price pick sends the panel stock too, while stock-uploads
//   takes the stock alone (review of 18 Dec 2026, F3). (The update has a video slot, but the publication never fills it,
//   so no video goes.)
// - Shopify: the publication productSet again, under the handle the panel gave the product: title, description, images,
//   the colour/size options, the product type, price and stock of the whole model family in one request.
// - Pazarama: product/vatRate/bulk takes the VAT rate per barcode; it has no content update API. Price and stock go by
//   barcode in the price/stock send, which builds them together (each only when it differs from Pazarama's).
// - N11: one product-update task per stock code that carries only the picked fields (N11ProductUpdateComposer):
//   description, the category attributes (the whole list, brand and colour/size included, since N11 asks for every
//   mandatory one), the VAT rate and the preparing day with the connection's shipment template. Name, images, brand,
//   category, colour/size, barcode and desi cannot change through the N11 API. The price-stock task takes the list and
//   sale price and the stock together.
// - PttAVM: one UpdateProductsV3 request with the picked fields and every variant PttAVM holds (PttAvmProductUpdate).
// The API keeps the same table (ProductUpdateFields.SupportedBy).
const profiles: Record<string, PlatformUpdateProfile> = {
  TRENDYOL: {
    requests: [
      // One content-bulk-update, but with only the picked fields in it: each content field is a pick of its own.
      { fields: ['TITLE'], sends: ['Ürün Adı'] },
      { fields: ['DESCRIPTION'], sends: ['Açıklama'] },
      { fields: ['IMAGES'], sends: ['Görseller'] },
      { fields: ['ATTRIBUTES'], sends: ['Kategori Özellikleri'], extra: ['Renk / Beden', 'Menşei'] },
      // One variant-bulk-update with the barcode and only the picked field (Trendyol takes a partial update there and
      // deletes a field sent as null), so desi and VAT rate are picks of their own.
      { fields: ['DESI'], sends: ['Desi'] },
      { fields: ['VAT_RATE'], sends: ['KDV Oranı'] },
      { fields: ['DELIVERY'], sends: ['Teslimat Süresi'] },
      { fields: ['PRICE'], sends: ['Liste Fiyatı', 'Satış Fiyatı'] },
      { fields: ['STOCK'], sends: ['Stok'] }
    ],
    note: 'Trendyol’un henüz onaylamadığı üründe ürün bilgisi seçimi tüm ürün kartını gönderir: Marka, Kategori, Model Kodu, fiyat ve stok dahil.',
    unapprovedWholeCard: true
  },
  HEPSIBURADA: {
    requests: [
      {
        fields: ['TITLE', 'DESCRIPTION', 'IMAGES', 'ATTRIBUTES', 'WARRANTY', 'DESI', 'VAT_RATE'],
        sends: ['Ürün Adı', 'Açıklama', 'Görseller', 'Kategori Özellikleri', 'Garanti Süresi', 'Desi', 'KDV Oranı'],
        extra: ['Renk / Beden', 'Menşei', 'Barkod']
      },
      { fields: ['DELIVERY'], sends: ['Teslimat Süresi'] },
      { fields: ['PRICE'], sends: ['Satış Fiyatı'], extra: ['Stok'], carries: ['STOCK'] },
      { fields: ['STOCK'], sends: ['Stok'] }
    ],
    alone: hepsiburadaNarrowFields,
    aloneFromList: hepsiburadaNarrowContentBulkEnabled ? hepsiburadaNarrowFields : ['IMAGES'],
    note: 'Ürün düzenleme ekranında yalnız Ürün Adı, Açıklama ya da Görseller seçilirse yalnız seçilenler gider (kategori eşlemesi gerekmez); başka ürün bilgisi de seçilirse hepsi tek pakette gider. '
      + 'Ürünler listesinden yalnız Görseller tek başına gider. Teslimat süresi (kargoya veriliş süresi) ayrı istekle gider.'
  },
  PAZARAMA: {
    requests: [
      { fields: ['VAT_RATE'], sends: ['KDV Oranı'] },
      { fields: ['PRICE', 'STOCK'], sends: ['Liste Fiyatı', 'Satış Fiyatı', 'Stok'] }
    ],
    note: 'Pazarama API ile ürün içeriği güncellenmez: ürün adı, açıklama ve görseller yalnız Pazarama’nın kendi panelinden değişir. Fiyat ve stok birlikte seçilir.'
  },
  SHOPIFY: {
    requests: [
      { fields: ['TITLE', 'DESCRIPTION', 'IMAGES', 'PRICE', 'STOCK'], sends: ['Ürün Adı', 'Açıklama', 'Görseller', 'Liste Fiyatı', 'Satış Fiyatı', 'Stok'], extra: ['Renk / Beden', 'Ürün Tipi'] }
    ],
    note: 'Shopify ürünü tek istekte alır: hangi alan seçilirse seçilsin model ailesinin tüm kartı (ürün adı, açıklama, görseller, renk ve beden, fiyat ve stok) birlikte gider.',
    wholeCard: true
  },
  N11: {
    requests: [
      { fields: ['DESCRIPTION'], sends: ['Açıklama'] },
      { fields: ['ATTRIBUTES'], sends: ['Kategori Özellikleri'], extra: ['Marka', 'Renk / Beden'] },
      { fields: ['VAT_RATE'], sends: ['KDV Oranı'] },
      { fields: ['DELIVERY'], sends: ['Teslimat Süresi'], extra: ['Kargo Şablonu'] },
      { fields: ['PRICE', 'STOCK'], sends: ['Liste Fiyatı', 'Satış Fiyatı', 'Stok'] }
    ],
    note: 'N11 ürün adını, görselleri, markayı, kategoriyi, renk/bedeni, barkodu ve desiyi API ile güncellemez; bunlar N11 satıcı panelinden talep edilir. Kategori özellikleri marka ve renk/beden dahil tüm listeyle gider, N11 bunları değiştirmez. Fiyat ve stok birlikte gider.'
  },
  // PttAVM (PttAvmProductUpdate.cs): one UpdateProductsV3 request with only the picked fields (PttAVM keeps a field left
  // out), but always every variant PttAVM holds, or the upsert deletes the missing ones. No category attributes (the API
  // has none but colour and size). Price and stock go together in UpdateProductsStockPrice, for the whole model family.
  PTTAVM: {
    requests: [
      { fields: ['TITLE'], sends: ['Ürün Adı'], extra: ['Varyant Listesi'] },
      { fields: ['DESCRIPTION'], sends: ['Açıklama'], extra: ['Varyant Listesi'] },
      { fields: ['IMAGES'], sends: ['Görseller'], extra: ['Varyant Listesi'] },
      { fields: ['WARRANTY'], sends: ['Garanti Süresi'], extra: ['Varyant Listesi'] },
      { fields: ['DESI'], sends: ['Desi'], extra: ['Varyant Listesi'] },
      { fields: ['DELIVERY'], sends: ['Teslimat Süresi'], extra: ['Varyant Listesi'] },
      { fields: ['VAT_RATE'], sends: ['KDV Oranı'], extra: ['Varyant Listesi'] },
      { fields: ['PRICE', 'STOCK'], sends: ['Satış Fiyatı', 'Stok'] }
    ],
    note: 'PttAVM yalnız seçilen alanları alır; ürün varyantlıysa PttAVM’deki tüm varyantlar olduğu gibi (barkod, renk, beden, stok) isteğe eklenir, yoksa silinirdi. Kategori özellikleri gönderilmez; fiyat ve stok birlikte gider.'
  }
}

const profileOf = (platformCode: string) => profiles[platformCode.trim().toUpperCase()]

export function platformUpdateFieldLabel(field: PlatformUpdateField) { return fieldLabel.get(field) ?? field }

// The fields at least one of the marketplaces can take, in the dialog's order.
export function availablePlatformUpdateFields(platformCodes: string[]): PlatformUpdateField[] {
  const available = new Set(platformCodes.flatMap(code => profileOf(code)?.requests.flatMap(request => request.fields) ?? []))
  return platformUpdateFieldKeys.filter(field => available.has(field))
}

// The pick after the stores changed: a field no longer shown is dropped, a field shown only now comes in ticked, the
// rest stays as the user left it.
export function platformUpdateFieldsForStores(fields: PlatformUpdateField[], before: PlatformUpdateField[], after: PlatformUpdateField[]): PlatformUpdateField[] {
  const picked = new Set(fields.filter(field => after.includes(field)))
  for (const field of after) if (!before.includes(field)) picked.add(field)
  return platformUpdateFieldKeys.filter(field => picked.has(field))
}

export type PlatformUpdatePlan = {
  // Every picked or riding field of the dialog that goes, in the dialog's order (a picked field's whole request).
  fields: PlatformUpdateField[]
  // Fields that go only because they share a request with a picked one.
  bundled: PlatformUpdateField[]
  // The dialog's fields that go, as the card names them (request by request).
  sends: string[]
  // What the requests also carry that is not a pick of the dialog.
  extras: string[]
  // Picked fields this marketplace does not take: they stay out of its requests.
  skipped: PlatformUpdateField[]
  // Sent to the API: the picked product fields this marketplace takes, and the price/stock parts.
  productFields: PlatformUpdateField[]
  price: boolean
  stock: boolean
}

const notTakenLabel: Partial<Record<PlatformUpdateField, string>> = {
  TITLE: 'ürün adı', DESCRIPTION: 'açıklama', IMAGES: 'görseller', ATTRIBUTES: 'kategori özellikleri', WARRANTY: 'garanti süresi',
  DESI: 'desi', DELIVERY: 'teslimat süresi', VAT_RATE: 'KDV oranı'
}
const platformNames: Record<string, string> = { TRENDYOL: 'Trendyol', HEPSIBURADA: 'Hepsiburada', N11: 'N11', PAZARAMA: 'Pazarama', PTTAVM: 'PttAVM' }
const joinTurkish = (parts: string[]) => parts.length <= 1 ? parts.join('') : `${parts.slice(0, -1).join(', ')} ve ${parts[parts.length - 1]}`

/**
 * The sentence for picked product fields a marketplace's API does not take (plan.skipped without price and stock), with
 * what to do instead; the same words as the API's refusal (ProductUpdateFields.NotTakenMessage). Shopify takes the whole
 * card whatever is picked, so it never says this.
 */
export function notTakenSentence(platformCode: string | null | undefined, skipped: readonly PlatformUpdateField[]) {
  const code = platformCode?.trim().toUpperCase() ?? ''
  if (code === 'SHOPIFY') return undefined
  const what = joinTurkish(platformUpdateFieldKeys.filter(field => skipped.includes(field)).flatMap(field => notTakenLabel[field] ?? []))
  if (!what) return undefined
  if (code === 'N11') return `N11 API ile ${what} güncellenmiyor; bunları N11 satıcı panelinden değiştirin. N11'e API ile yalnız açıklama, kategori özellikleri, KDV oranı ve teslimat süresi gider.`
  if (code === 'PAZARAMA') return `Pazarama API ile ürün içeriği (${what}) güncellenmiyor; bunları Pazarama satıcı panelinden değiştirin. Pazarama'ya API ile yalnız KDV oranı gider.`
  const name = platformNames[code] ?? (platformCode?.trim() || 'Bu platform')
  return profileOf(code) ? `${name} API ile ${what} güncellenmiyor.` : `${name} için panelde ürün bilgisi güncellemesi yok.`
}

// fromList: the send is the Ürünler list's (many products at once), where fewer fields go on their own (aloneFromList).
export type PlatformUpdateScope = { fromList?: boolean }

const picksAlone = (alone: PlatformUpdateField[] | undefined, picks: PlatformUpdateField[]) => Boolean(alone) && picks.length > 0 && picks.every(field => alone!.includes(field))

export function platformUpdatePlan(platformCode: string, picked: Iterable<PlatformUpdateField>, { fromList = false }: PlatformUpdateScope = {}): PlatformUpdatePlan {
  const profile = profileOf(platformCode)
  const selection = new Set(picked)
  const productPicks = [...selection].filter(field => !salesPartKeys.has(field))
  const alone = picksAlone(fromList ? profile?.aloneFromList : profile?.alone, productPicks)
  const profileRequests = (profile?.requests ?? []).flatMap(request => alone && request.fields.some(field => productPicks.includes(field))
    ? request.fields.filter(field => productPicks.includes(field)).map((field): PlatformUpdateRequest => ({ fields: [field], sends: [platformUpdateFieldLabel(field)] }))
    : [request])
  const requests = profileRequests.filter(request => request.fields.some(field => selection.has(field)))
  const going = new Set(requests.flatMap(request => request.fields))
  const fields = platformUpdateFieldKeys.filter(field => going.has(field))
  const sends = [...new Set(requests.flatMap(request => request.sends))]
  return {
    fields,
    bundled: fields.filter(field => !selection.has(field)),
    sends,
    extras: [...new Set(requests.flatMap(request => request.extra ?? []))].filter(label => !sends.includes(label)),
    skipped: platformUpdateFieldKeys.filter(field => selection.has(field) && !going.has(field)),
    productFields: profile?.wholeCard ? fields : fields.filter(field => !salesPartKeys.has(field) && selection.has(field)),
    price: !profile?.wholeCard && going.has('PRICE'),
    stock: !profile?.wholeCard && (going.has('STOCK') || requests.some(request => request.carries?.includes('STOCK') ?? false))
  }
}

// Whether the pick waits for the whole package only because it is sent from the Ürünler list: from the product's editor it goes alone.
export function platformUpdateAloneOnlyInEditor(platformCode: string, picked: Iterable<PlatformUpdateField>) {
  const profile = profileOf(platformCode)
  const productPicks = [...new Set(picked)].filter(field => !salesPartKeys.has(field))
  return picksAlone(profile?.alone, productPicks) && !picksAlone(profile?.aloneFromList, productPicks)
}

// Whether the save before this send writes the marketplace's price offers: only when what was picked is held on the
// offer, the price, the stock (its safety stock) or the VAT rate, or the marketplace takes the whole card (Shopify). A send
// of pictures alone writes no price (live 10 Nov 2026, MZ052BOD: Görseller alone wrote 4 offers and warned of 5 unpriced
// variants); Hepsiburada's package carries the model's VAT rate, as every send does.
const offerFieldKeys = new Set<PlatformUpdateField>(['PRICE', 'STOCK', 'VAT_RATE'])
export function platformUpdateWritesOffers(platformCode: string, picked: Iterable<PlatformUpdateField>) {
  const selection = new Set(picked)
  const plan = platformUpdatePlan(platformCode, selection)
  const wholeCard = Boolean(profileOf(platformCode)?.wholeCard)
  return plan.price || plan.stock || plan.fields.some(field => offerFieldKeys.has(field) && (wholeCard || selection.has(field)))
}

// How the toast names the product information that goes: the one picked field by its name ("görseller"), else
// "ürün bilgisi".
export function productInformationLabel(productFields: readonly PlatformUpdateField[]) {
  return productFields.length === 1 ? platformUpdateFieldLabel(productFields[0]).toLocaleLowerCase('tr-TR') : 'ürün bilgisi'
}

export function platformUpdateSummary(plan: PlatformUpdatePlan) {
  if (!plan.sends.length) return 'Seçili alanlardan hiçbiri bu platforma gönderilmiyor'
  return [...plan.sends, ...plan.extras].join(', ')
}

// The old switch: on was every field, off was price and stock alone (also the quick update's pick).
export const defaultPlatformUpdateFields: PlatformUpdateField[] = [...platformUpdateFieldKeys]
export const priceStockPlatformUpdateFields: PlatformUpdateField[] = ['PRICE', 'STOCK']

// Whether the stores' requests carry the price or the stock: the field picked, or ridden along (Shopify's whole card).
export function platformUpdateSendsPriceOrStock(platformCode: string, picked: Iterable<PlatformUpdateField>) {
  const { fields } = platformUpdatePlan(platformCode, picked)
  return fields.includes('PRICE') || fields.includes('STOCK')
}

// The marketplaces that take the product in one request whatever is picked (Shopify): the pick does not narrow the send.
export function platformUpdateSendsWholeCard(platformCode: string) { return Boolean(profileOf(platformCode)?.wholeCard) }

// Whether the stores' requests carry the variants' pictures: Görseller picked, or riding in a picked field's request (Hepsiburada's
// package), or any product field to a card not approved yet where the marketplace then takes the whole card (unapprovedWholeCard:
// Trendyol; `trendyolUnapproved` from trendyolCardAwaitsApproval), pictures included. Price, stock, desi, VAT and delivery of an approved card go without them and the store keeps its
// pictures (Trendyol content-bulk-update keeps a field left out, PttAVM takes the picked fields alone; N11 and Pazarama take no
// pictures); price and stock alone never do (they go to the price and stock send, also on an unapproved Trendyol card). Shopify takes
// the whole card with the pictures on the product, where no colour needs its own (its publish check passes without variant pictures),
// so it never waits.
export function platformUpdateSendsPictures(platformCode: string, picked: Iterable<PlatformUpdateField>, options: { trendyolUnapproved?: boolean } & PlatformUpdateScope = {}) {
  if (platformUpdateSendsWholeCard(platformCode)) return false
  const plan = platformUpdatePlan(platformCode, picked, options)
  return plan.fields.includes('IMAGES') || (Boolean(options.trendyolUnapproved) && Boolean(profileOf(platformCode)?.unapprovedWholeCard) && plan.productFields.length > 0)
}

export type PlatformUpdatePreferences = { fields: PlatformUpdateField[]; openGroups: PlatformUpdateGroupKey[] }
const platformUpdateGroupKeys = platformUpdateGroups.map(group => group.key)
// With nothing saved yet, the window starts at what Hızlı Güncelle sends then: price and stock.
export const defaultPlatformUpdatePreferences: PlatformUpdatePreferences = { fields: priceStockPlatformUpdateFields, openGroups: platformUpdateGroupKeys }

// The choice the window keeps, per tenant on the server (GET/PUT /settings/platform-update): every device and browser
// sends the same. knownFields/knownGroups: what the window offered when it saved, so a field or group added since starts
// picked (open) instead of reading as switched off. connectionIds null: no stores saved, the product's stores go.
export type PlatformUpdateChoiceRecord = { fields: string[]; openGroups: string[]; knownFields?: string[]; knownGroups?: string[]; connectionIds: string[] | null }

// What the dialog offered before the stored record named what it knew (the first version). ORIGIN has left the dialog.
const firstFieldKeys = ['TITLE', 'DESCRIPTION', 'IMAGES', 'ATTRIBUTES', 'DESI', 'VAT_RATE', 'ORIGIN', 'DELIVERY', 'PRICE', 'STOCK']
const firstGroupKeys = ['product', 'sales']

export function platformUpdatePreferencesFrom(record: Partial<Record<'fields' | 'openGroups' | 'knownFields' | 'knownGroups', unknown>> | null | undefined): PlatformUpdatePreferences {
  if (!record || !Array.isArray(record.fields) || !Array.isArray(record.openGroups)) return defaultPlatformUpdatePreferences
  const known = (list: unknown, first: string[]) => Array.isArray(list) ? list as unknown[] : first
  const knownFields = known(record.knownFields, firstFieldKeys)
  const knownGroups = known(record.knownGroups, firstGroupKeys)
  // Unknown entries (a later version's fields, a retired one) are dropped; a field the record did not know yet starts
  // picked; the rest keep the dialog's order.
  const fields = platformUpdateFieldKeys.filter(field => (record.fields as unknown[]).includes(field) || !knownFields.includes(field))
  const openGroups = platformUpdateGroupKeys.filter(key => (record.openGroups as unknown[]).includes(key) || !knownGroups.includes(key))
  return { fields, openGroups }
}

// The stores picked last: a store no longer updateable is dropped, one added since is not picked; with none saved,
// `first` is used.
export function platformUpdateStoresFrom(record: Pick<PlatformUpdateChoiceRecord, 'connectionIds'> | null | undefined, updateableIds: string[], first: string[]): string[] {
  if (!record || !Array.isArray(record.connectionIds)) return first.filter(id => updateableIds.includes(id))
  const saved = record.connectionIds
  return updateableIds.filter(id => saved.includes(id))
}

export function platformUpdateChoiceRecord(preferences: PlatformUpdatePreferences, connectionIds: string[] | null): PlatformUpdateChoiceRecord {
  return { fields: [...preferences.fields], openGroups: [...preferences.openGroups], knownFields: [...platformUpdateFieldKeys], knownGroups: [...platformUpdateGroupKeys], connectionIds: connectionIds ? [...new Set(connectionIds)] : null }
}

// Owner, 9 Nov 2026: Hızlı Güncelle sends at once, with no window, what the settings window (the button on its right)
// last saved: those fields to those stores. With no saved choice it sends price and stock; with no saved stores, the
// stores picked for the product. Only updateable stores go.
export type QuickPlatformUpdateChoice = { connectionIds: string[]; fields: PlatformUpdateField[] }

export function readQuickPlatformUpdateChoice(record: PlatformUpdateChoiceRecord | null | undefined, updateableIds: string[], fallbackStoreIds: string[]): QuickPlatformUpdateChoice {
  const fields = record ? platformUpdatePreferencesFrom(record).fields : priceStockPlatformUpdateFields
  return { connectionIds: platformUpdateStoresFrom(record, updateableIds, [...new Set(fallbackStoreIds)]), fields }
}

// Until 12 Nov 2026 the choice was kept in the browser only, under these keys. A page with the server's record empty
// moves it there once and then removes it here (usePlatformUpdateChoice); until that succeeds it is still what Hızlı
// Güncelle sends from this browser.
export const legacyPlatformUpdatePreferencesKey = 'ravencia.platformUpdate.preferences.v1'
export const legacyPlatformUpdateStoresKey = 'ravencia.platformUpdate.stores.v1'

export function readLegacyPlatformUpdateChoice(storage: Pick<Storage, 'getItem'> | undefined = safeLocalStorage()): PlatformUpdateChoiceRecord | null {
  const read = (key: string): unknown => {
    try {
      const raw = storage?.getItem(key)
      return raw ? JSON.parse(raw) as unknown : undefined
    } catch {
      return undefined
    }
  }
  const preferences = read(legacyPlatformUpdatePreferencesKey) as Parameters<typeof platformUpdatePreferencesFrom>[0] | undefined
  const stores = read(legacyPlatformUpdateStoresKey) as { selected?: unknown } | undefined
  const savedPreferences = Boolean(preferences && Array.isArray(preferences.fields) && Array.isArray(preferences.openGroups))
  const savedStores = Boolean(stores && Array.isArray(stores.selected))
  if (!savedPreferences && !savedStores) return null
  const connectionIds = savedStores ? (stores!.selected as unknown[]).filter((id): id is string => typeof id === 'string') : null
  return platformUpdateChoiceRecord(savedPreferences ? platformUpdatePreferencesFrom(preferences) : defaultPlatformUpdatePreferences, connectionIds)
}

export function clearLegacyPlatformUpdateChoice(storage: Pick<Storage, 'removeItem'> | undefined = safeLocalStorage()) {
  try {
    storage?.removeItem(legacyPlatformUpdatePreferencesKey)
    storage?.removeItem(legacyPlatformUpdateStoresKey)
  } catch {
    // Blocked storage: nothing to remove.
  }
}

function safeLocalStorage(): Storage | undefined {
  try { return typeof window === 'undefined' ? undefined : window.localStorage } catch { return undefined }
}

// The reason a store price written by the editor carries (channel price history): Ürün Hareketleri names its source
// from it (server ProductActivityPolicy), Hızlı Güncelle and the window's Gönder apart, a publish's first price as the
// editor's.
export function editorOfferPriceReason(update: { quick?: boolean } | null) {
  if (!update) return 'İlk ürün fiyatı'
  return update.quick ? 'Hızlı Güncelle' : 'Platformlarda Güncelle'
}
