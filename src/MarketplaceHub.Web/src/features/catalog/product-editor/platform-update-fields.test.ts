import { describe, expect, it } from 'vitest'
import {
  availablePlatformUpdateFields,
  clearLegacyPlatformUpdateChoice,
  editorOfferPriceReason,
  defaultPlatformUpdateFields,
  defaultPlatformUpdatePreferences,
  legacyPlatformUpdatePreferencesKey,
  legacyPlatformUpdateStoresKey,
  platformUpdateChoiceRecord,
  platformUpdateFieldsForStores,
  platformUpdateGroups,
  notTakenSentence,
  platformUpdateAloneOnlyInEditor,
  platformUpdatePlan,
  platformUpdatePreferencesFrom,
  platformUpdateSendsPictures,
  platformUpdateSendsPriceOrStock,
  platformUpdateSendsWholeCard,
  platformUpdateStoresFrom,
  platformUpdateSummary,
  platformUpdateWritesOffers,
  priceStockPlatformUpdateFields,
  productInformationLabel,
  readLegacyPlatformUpdateChoice,
  readQuickPlatformUpdateChoice,
  type PlatformUpdateField
} from './platform-update-fields'

function memoryStorage(initial: Record<string, string> = {}) {
  const values = new Map(Object.entries(initial))
  return { getItem: (key: string) => values.get(key) ?? null, setItem: (key: string, value: string) => { values.set(key, value) }, removeItem: (key: string) => { values.delete(key) }, values }
}

describe('platform update fields', () => {
  it('groups every field that is really sent', () => {
    expect(platformUpdateGroups.map(group => [group.label, group.fields.map(field => field.label)])).toEqual([
      ['Ürün Bilgileri', ['Ürün Adı', 'Açıklama', 'Görseller', 'Kategori Özellikleri', 'Garanti Süresi']],
      ['Kargo ve Teslimat', ['Desi', 'Teslimat Süresi']],
      ['Satış Bilgileri', ['Fiyat', 'Stok', 'KDV Oranı']]
    ])
    expect(platformUpdateGroups[0].linked?.map(item => [item.label, item.with])).toEqual([['Renk / Beden', 'ATTRIBUTES'], ['Menşei', 'ATTRIBUTES']])
  })

  it('follows the stores: each shows what it takes, the rest none', () => {
    expect(availablePlatformUpdateFields(['TRENDYOL'])).toEqual(['TITLE', 'DESCRIPTION', 'IMAGES', 'ATTRIBUTES', 'DESI', 'DELIVERY', 'PRICE', 'STOCK', 'VAT_RATE'])
    expect(availablePlatformUpdateFields(['HEPSIBURADA'])).toEqual(['TITLE', 'DESCRIPTION', 'IMAGES', 'ATTRIBUTES', 'WARRANTY', 'DESI', 'DELIVERY', 'PRICE', 'STOCK', 'VAT_RATE'])
    expect(availablePlatformUpdateFields(['HEPSIBURADA', 'TRENDYOL'])).toContain('DELIVERY')
    expect(availablePlatformUpdateFields(['SHOPIFY'])).toEqual(['TITLE', 'DESCRIPTION', 'IMAGES', 'PRICE', 'STOCK'])
    expect(availablePlatformUpdateFields(['PAZARAMA'])).toEqual(['PRICE', 'STOCK', 'VAT_RATE'])
    expect(availablePlatformUpdateFields(['N11'])).toEqual(['DESCRIPTION', 'ATTRIBUTES', 'DELIVERY', 'PRICE', 'STOCK', 'VAT_RATE'])
    expect(availablePlatformUpdateFields(['PTTAVM'])).toEqual(['TITLE', 'DESCRIPTION', 'IMAGES', 'WARRANTY', 'DESI', 'DELIVERY', 'PRICE', 'STOCK', 'VAT_RATE'])
    expect(availablePlatformUpdateFields([])).toEqual([])
  })

  it('knows which stores take a field only some of them take', () => {
    const takes = (code: string, field: string) => availablePlatformUpdateFields([code]).includes(field as never)
    expect([takes('TRENDYOL', 'DELIVERY'), takes('SHOPIFY', 'DELIVERY')]).toEqual([true, false])
    expect([takes('TRENDYOL', 'WARRANTY'), takes('HEPSIBURADA', 'WARRANTY')]).toEqual([false, true])
    expect([takes('TRENDYOL', 'TITLE'), takes('HEPSIBURADA', 'TITLE'), takes('PAZARAMA', 'TITLE')]).toEqual([true, true, false])
    // Hepsiburada now takes the delivery time too.
    expect(takes('HEPSIBURADA', 'DELIVERY')).toBe(true)
    expect([takes('SHOPIFY', 'VAT_RATE'), takes('PAZARAMA', 'VAT_RATE')]).toEqual([false, true])
  })

  it('drops a field no longer shown and ticks one shown only now', () => {
    const hepsiburada = availablePlatformUpdateFields(['HEPSIBURADA'])
    const both = availablePlatformUpdateFields(['HEPSIBURADA', 'SHOPIFY'])
    const shopify = availablePlatformUpdateFields(['SHOPIFY'])
    expect(platformUpdateFieldsForStores(['TITLE', 'PRICE'], shopify, both)).toEqual(['TITLE', 'ATTRIBUTES', 'WARRANTY', 'DESI', 'DELIVERY', 'PRICE', 'VAT_RATE'])
    expect(platformUpdateFieldsForStores(['TITLE', 'DELIVERY', 'PRICE'], both, shopify)).toEqual(['TITLE', 'PRICE'])
    expect(platformUpdateFieldsForStores(['TITLE', 'DELIVERY'], both, hepsiburada)).toEqual(['TITLE', 'DELIVERY'])
    // A field the user unticked stays unticked while it stays shown.
    expect(platformUpdateFieldsForStores(['TITLE'], both, availablePlatformUpdateFields(['TRENDYOL']))).toEqual(['TITLE'])
    expect(platformUpdateFieldsForStores(['TITLE'], both, [])).toEqual([])
  })

  it('starts the window at price and stock with nothing saved (what Hızlı Güncelle then sends); every field is still a pick', () => {
    expect(defaultPlatformUpdatePreferences.fields).toEqual(priceStockPlatformUpdateFields)
    const all = platformUpdatePlan('TRENDYOL', defaultPlatformUpdateFields)
    expect(all.productFields).toEqual(['TITLE', 'DESCRIPTION', 'IMAGES', 'ATTRIBUTES', 'DESI', 'DELIVERY', 'VAT_RATE'])
    expect([all.price, all.stock]).toEqual([true, true])
    expect(platformUpdatePlan('HEPSIBURADA', defaultPlatformUpdateFields).productFields).toEqual(['TITLE', 'DESCRIPTION', 'IMAGES', 'ATTRIBUTES', 'WARRANTY', 'DESI', 'DELIVERY', 'VAT_RATE'])
    const quick = platformUpdatePlan('TRENDYOL', priceStockPlatformUpdateFields)
    expect(quick.productFields).toEqual([])
    expect([quick.price, quick.stock]).toEqual([true, true])
  })

  it('lists everything a Trendyol request carries, also what rides along', () => {
    // The approved content request carries only the picked content fields (Trendyol takes a partial update there).
    const plan = platformUpdatePlan('TRENDYOL', ['TITLE', 'PRICE'])
    expect(plan.fields).toEqual(['TITLE', 'PRICE'])
    expect(plan.bundled).toEqual([])
    expect(plan.productFields).toEqual(['TITLE'])
    expect([plan.price, plan.stock]).toEqual([true, false])
    expect(plan.sends).toEqual(['Ürün Adı', 'Liste Fiyatı', 'Satış Fiyatı'])
    expect(plan.extras).toEqual([])
    expect(platformUpdateSummary(plan)).toBe('Ürün Adı, Liste Fiyatı, Satış Fiyatı')
    // Owner, 6.11.2026: Görseller alone for RYP007 must not send the title, description and attributes too.
    const images = platformUpdatePlan('TRENDYOL', ['IMAGES'])
    expect(images.fields).toEqual(['IMAGES'])
    expect(images.bundled).toEqual([])
    expect(platformUpdateSummary(images)).toBe('Görseller')
    // The attributes go as the whole list, colour, size and Menşei included.
    const attributes = platformUpdatePlan('TRENDYOL', ['ATTRIBUTES'])
    expect(attributes.sends).toEqual(['Kategori Özellikleri'])
    expect(attributes.extras).toEqual(['Renk / Beden', 'Menşei'])
    // Audit Y1: the variant request is partial (barcode + the picked field); no stock code or origin rides along.
    const desi = platformUpdatePlan('TRENDYOL', ['DESI'])
    expect(desi.sends).toEqual(['Desi'])
    expect(desi.extras).toEqual([])
    expect(desi.bundled).toEqual([])
    expect(platformUpdateSummary(desi)).toBe('Desi')
    const vat = platformUpdatePlan('TRENDYOL', ['VAT_RATE'])
    expect(vat.sends).toEqual(['KDV Oranı'])
    expect(vat.extras).toEqual([])
    expect(vat.bundled).toEqual([])
    expect(vat.productFields).toEqual(['VAT_RATE'])
  })

  it('sends nothing to Trendyol for the warranty alone', () => {
    const warranty = platformUpdatePlan('TRENDYOL', ['WARRANTY'])
    expect(warranty.sends).toEqual([])
    expect(warranty.productFields).toEqual([])
  })

  it('sends the whole Hepsiburada product package for any product field, and the delivery time alone apart', () => {
    const desi = platformUpdatePlan('HEPSIBURADA', ['DESI'])
    expect(desi.fields).toEqual(['TITLE', 'DESCRIPTION', 'IMAGES', 'ATTRIBUTES', 'WARRANTY', 'DESI', 'VAT_RATE'])
    expect(desi.sends).toEqual(['Ürün Adı', 'Açıklama', 'Görseller', 'Kategori Özellikleri', 'Garanti Süresi', 'Desi', 'KDV Oranı'])
    expect(desi.extras).toEqual(['Renk / Beden', 'Menşei', 'Barkod'])
    expect(desi.productFields).toEqual(['DESI'])
    // Review of 18 Dec 2026 (F3): Hepsiburada's inventory-uploads needs the stock beside the price, so a price pick sends the
    // panel stock too and says so; the stock alone still goes alone (stock-uploads).
    const price = platformUpdatePlan('HEPSIBURADA', ['PRICE'])
    expect([price.sends, price.extras, price.price, price.stock]).toEqual([['Satış Fiyatı'], ['Stok'], true, true])
    const stock = platformUpdatePlan('HEPSIBURADA', ['STOCK'])
    expect([stock.sends, stock.extras, stock.price, stock.stock]).toEqual([['Stok'], [], false, true])
    expect([platformUpdatePlan('TRENDYOL', ['PRICE']).price, platformUpdatePlan('TRENDYOL', ['PRICE']).stock]).toEqual([true, false])
    const delivery = platformUpdatePlan('HEPSIBURADA', ['DELIVERY'])
    expect(delivery.fields).toEqual(['DELIVERY'])
    expect(delivery.sends).toEqual(['Teslimat Süresi'])
    expect(delivery.extras).toEqual([])
    expect(delivery.productFields).toEqual(['DELIVERY'])
    expect([delivery.price, delivery.stock]).toEqual([false, false])
    expect(platformUpdateSummary(delivery)).toBe('Teslimat Süresi')
    expect(platformUpdatePlan('HEPSIBURADA', ['DESI', 'DELIVERY']).productFields).toEqual(['DESI', 'DELIVERY'])
  })

  it('sends Pazarama the VAT rate alone as its product update, and price and stock together', () => {
    const vat = platformUpdatePlan('PAZARAMA', ['VAT_RATE'])
    expect(vat.sends).toEqual(['KDV Oranı'])
    expect(vat.productFields).toEqual(['VAT_RATE'])
    expect([vat.price, vat.stock]).toEqual([false, false])
    // Content picks have no Pazarama API: nothing of them goes.
    const content = platformUpdatePlan('PAZARAMA', ['TITLE', 'DESCRIPTION', 'IMAGES', 'DESI', 'DELIVERY'])
    expect(content.sends).toEqual([])
    expect(content.productFields).toEqual([])
    const price = platformUpdatePlan('PAZARAMA', ['PRICE'])
    expect(price.sends).toEqual(['Liste Fiyatı', 'Satış Fiyatı', 'Stok'])
    expect(price.bundled).toEqual(['STOCK'])
    expect(price.productFields).toEqual([])
    expect([price.price, price.stock]).toEqual([true, true])
    const all = platformUpdatePlan('PAZARAMA', defaultPlatformUpdateFields)
    expect(all.productFields).toEqual(['VAT_RATE'])
    expect([all.price, all.stock]).toEqual([true, true])
  })

  it('sends the whole Shopify card as the product update for any pick, price and stock included', () => {
    for (const picked of [defaultPlatformUpdateFields, priceStockPlatformUpdateFields, ['TITLE'] as const]) {
      const plan = platformUpdatePlan('SHOPIFY', picked)
      expect(plan.productFields).toEqual(['TITLE', 'DESCRIPTION', 'IMAGES', 'PRICE', 'STOCK'])
      expect(plan.sends).toEqual(['Ürün Adı', 'Açıklama', 'Görseller', 'Liste Fiyatı', 'Satış Fiyatı', 'Stok'])
      expect(plan.extras).toEqual(['Renk / Beden', 'Ürün Tipi'])
      expect([plan.price, plan.stock]).toEqual([false, false])
    }
    expect(platformUpdatePlan('SHOPIFY', ['DESI']).productFields).toEqual([])
  })

  it('sends PTT AVM only the picked product fields with its variant list, and price with stock', () => {
    const title = platformUpdatePlan('PTTAVM', ['TITLE'])
    expect(title.productFields).toEqual(['TITLE'])
    expect(title.bundled).toEqual([])
    expect(title.extras).toEqual(['Varyant Listesi'])
    expect([title.price, title.stock]).toEqual([false, false])
    // Category attributes never go to PTT AVM.
    expect(platformUpdatePlan('PTTAVM', ['ATTRIBUTES']).productFields).toEqual([])
    expect(platformUpdatePlan('PTTAVM', ['TITLE', 'ATTRIBUTES']).skipped).toEqual(['ATTRIBUTES'])
    expect(title.skipped).toEqual([])
    expect(platformUpdatePlan('PTTAVM', defaultPlatformUpdateFields).productFields).toEqual(['TITLE', 'DESCRIPTION', 'IMAGES', 'WARRANTY', 'DESI', 'DELIVERY', 'VAT_RATE'])
    // One request takes price and stock: a pick of one sends both.
    const price = platformUpdatePlan('PTTAVM', ['PRICE'])
    expect([price.price, price.stock]).toEqual([true, true])
    expect(price.bundled).toEqual(['STOCK'])
    expect(price.productFields).toEqual([])
  })

  it('sends nothing to a marketplace without a product update', () => {
    const plan = platformUpdatePlan('AMAZON', defaultPlatformUpdateFields)
    expect(plan.sends).toEqual([])
    expect([plan.price, plan.stock]).toEqual([false, false])
  })

  it('sends to n11 only the picked fields its product-update task takes, price and stock together', () => {
    const all = platformUpdatePlan('N11', defaultPlatformUpdateFields)
    expect(all.productFields).toEqual(['DESCRIPTION', 'ATTRIBUTES', 'DELIVERY', 'VAT_RATE'])
    expect([all.price, all.stock]).toEqual([true, true])
    expect(all.sends).toEqual(['Açıklama', 'Kategori Özellikleri', 'KDV Oranı', 'Teslimat Süresi', 'Liste Fiyatı', 'Satış Fiyatı', 'Stok'])
    expect(all.extras).toEqual(['Marka', 'Renk / Beden', 'Kargo Şablonu'])
    // Each field is its own part of the task: a pick does not bring the others along.
    const description = platformUpdatePlan('N11', ['DESCRIPTION'])
    expect(description.productFields).toEqual(['DESCRIPTION'])
    expect(description.bundled).toEqual([])
    expect(description.sends).toEqual(['Açıklama'])
    const delivery = platformUpdatePlan('N11', ['DELIVERY'])
    expect(delivery.sends).toEqual(['Teslimat Süresi'])
    expect(delivery.extras).toEqual(['Kargo Şablonu'])
    // The n11 price-stock task cannot leave one part out: a pick of the price carries the stock.
    const price = platformUpdatePlan('N11', ['PRICE'])
    expect(price.bundled).toEqual(['STOCK'])
    expect([price.price, price.stock]).toEqual([true, true])
    expect(price.productFields).toEqual([])
    // What n11 cannot change through its API is not sent.
    const title = platformUpdatePlan('N11', ['TITLE', 'IMAGES', 'DESI', 'WARRANTY'])
    expect(title.sends).toEqual([])
    expect(title.productFields).toEqual([])
    expect(availablePlatformUpdateFields(['N11'])).not.toContain('TITLE')
  })

  it('keeps the pick and the open groups as they were left, with what the window knew', () => {
    expect(platformUpdatePreferencesFrom(null)).toEqual(defaultPlatformUpdatePreferences)
    const record = platformUpdateChoiceRecord({ fields: ['STOCK', 'TITLE'], openGroups: ['sales'] }, null)
    expect(record.knownFields).toEqual(platformUpdateGroups.flatMap(group => group.fields.map(field => field.key)))
    expect(platformUpdatePreferencesFrom(record)).toEqual({ fields: ['TITLE', 'STOCK'], openGroups: ['sales'] })
    expect(platformUpdatePreferencesFrom(platformUpdateChoiceRecord({ fields: [], openGroups: [] }, []))).toEqual({ fields: [], openGroups: [] })
  })

  it('reads a record of the first version: Menşei is dropped, what it lacked starts picked and open, the rest stays as left', () => {
    // Garanti Süresi is new, so it starts picked; Desi, Teslimat Süresi... were known and switched off, so they stay off.
    expect(platformUpdatePreferencesFrom({ fields: ['TITLE', 'ORIGIN', 'PRICE'], openGroups: ['sales'] })).toEqual({ fields: ['TITLE', 'WARRANTY', 'PRICE'], openGroups: ['shipping', 'sales'] })
    expect(platformUpdatePreferencesFrom({ fields: ['ORIGIN', 'DESI'], openGroups: [] }).fields).toEqual(['WARRANTY', 'DESI'])
  })

  it('falls back to the default on an unreadable record, and drops unknown fields', () => {
    expect(platformUpdatePreferencesFrom({ fields: 'TITLE' })).toEqual(defaultPlatformUpdatePreferences)
    expect(platformUpdatePreferencesFrom({
      fields: ['PRICE', 'VIDEO'],
      openGroups: ['product', 'other'],
      knownFields: ['TITLE', 'DESCRIPTION', 'IMAGES', 'ATTRIBUTES', 'WARRANTY', 'DESI', 'DELIVERY', 'PRICE', 'STOCK', 'VAT_RATE', 'VIDEO'],
      knownGroups: ['product', 'shipping', 'sales', 'other']
    })).toEqual({
      fields: ['PRICE'],
      openGroups: ['product']
    })
  })

  it('keeps the stores as they were left, dropping one gone and not picking one added since', () => {
    // No stores saved: the stores picked for the product, as far as they can be updated.
    expect(platformUpdateStoresFrom(null, ['ty', 'hb'], ['hb', 'n11'])).toEqual(['hb'])
    expect(platformUpdateStoresFrom({ connectionIds: null }, ['ty', 'hb'], [])).toEqual([])
    expect(platformUpdateStoresFrom({ connectionIds: ['hb', 'gone'] }, ['ty', 'hb', 'pz'], ['ty'])).toEqual(['hb'])
    // None picked stays none picked.
    expect(platformUpdateStoresFrom({ connectionIds: [] }, ['ty', 'hb'], ['ty'])).toEqual([])
  })

  // Owner, 9 Nov 2026: Hızlı Güncelle sends the saved choice of the settings window at once, with no window.
  it('gives Hızlı Güncelle the saved fields and stores, else price and stock to the stores picked for the product', () => {
    expect(readQuickPlatformUpdateChoice(null, ['ty', 'hb'], ['hb', 'n11', 'hb'])).toEqual({ connectionIds: ['hb'], fields: ['PRICE', 'STOCK'] })
    const saved = platformUpdateChoiceRecord({ fields: ['TITLE', 'VAT_RATE', 'STOCK'], openGroups: [] }, ['ty', 'gone'])
    expect(readQuickPlatformUpdateChoice(saved, ['ty', 'hb'], ['hb'])).toEqual({ connectionIds: ['ty'], fields: ['TITLE', 'STOCK', 'VAT_RATE'] })
    // Saved fields, no saved stores: the product's stores.
    expect(readQuickPlatformUpdateChoice(platformUpdateChoiceRecord({ fields: ['PRICE'], openGroups: [] }, null), ['ty', 'hb'], ['hb'])).toEqual({ connectionIds: ['hb'], fields: ['PRICE'] })
  })

  // 9.1.16: the choice was kept in the browser until 12 Nov 2026; it is read once to move it to the server.
  it('reads the choice this browser kept before, in the server record shape', () => {
    expect(readLegacyPlatformUpdateChoice(memoryStorage())).toBeNull()
    expect(readLegacyPlatformUpdateChoice(undefined)).toBeNull()
    expect(readLegacyPlatformUpdateChoice(memoryStorage({ [legacyPlatformUpdatePreferencesKey]: '{bozuk', [legacyPlatformUpdateStoresKey]: '{"selected":"ty"}' }))).toBeNull()
    const both = readLegacyPlatformUpdateChoice(memoryStorage({
      [legacyPlatformUpdatePreferencesKey]: '{"fields":["TITLE","ORIGIN","PRICE"],"openGroups":["sales"]}',
      [legacyPlatformUpdateStoresKey]: '{"selected":["ty",7,"hb"]}'
    }))
    expect(both).toEqual(platformUpdateChoiceRecord({ fields: ['TITLE', 'WARRANTY', 'PRICE'], openGroups: ['shipping', 'sales'] }, ['ty', 'hb']))
    // Stores alone: the fields Hızlı Güncelle sent then, price and stock.
    const storesOnly = readLegacyPlatformUpdateChoice(memoryStorage({ [legacyPlatformUpdateStoresKey]: '{"selected":[]}' }))
    expect(storesOnly?.fields).toEqual(['PRICE', 'STOCK'])
    expect(storesOnly?.connectionIds).toEqual([])
    expect(readLegacyPlatformUpdateChoice(memoryStorage({ [legacyPlatformUpdatePreferencesKey]: '{"fields":["DESI"],"openGroups":[]}' }))?.connectionIds).toBeNull()
    const throwing = { getItem: () => { throw new Error('blocked') }, removeItem: () => { throw new Error('blocked') } }
    expect(readLegacyPlatformUpdateChoice(throwing)).toBeNull()
    expect(() => clearLegacyPlatformUpdateChoice(throwing)).not.toThrow()
    const storage = memoryStorage({ [legacyPlatformUpdatePreferencesKey]: '{"fields":[],"openGroups":[]}', [legacyPlatformUpdateStoresKey]: '{"selected":[]}', other: 'x' })
    clearLegacyPlatformUpdateChoice(storage)
    expect([...storage.values.keys()]).toEqual(['other'])
  })

  it('knows when a store gets the price or the stock, picked or riding along', () => {
    expect(platformUpdateSendsPriceOrStock('TRENDYOL', ['TITLE'])).toBe(false)
    expect(platformUpdateSendsPriceOrStock('TRENDYOL', ['STOCK'])).toBe(true)
    // N11 and Pazarama take them together; Shopify takes the whole card whatever is picked.
    expect(platformUpdateSendsPriceOrStock('N11', ['PRICE'])).toBe(true)
    expect(platformUpdateSendsPriceOrStock('SHOPIFY', ['TITLE'])).toBe(true)
    expect(platformUpdateSendsPriceOrStock('PAZARAMA', ['VAT_RATE'])).toBe(false)
    expect(platformUpdateSendsWholeCard('SHOPIFY')).toBe(true)
    expect(platformUpdateSendsWholeCard('TRENDYOL')).toBe(false)
  })

  // Live 10 Nov 2026 (MZ052BOD): Görseller alone wrote the Trendyol price offers and warned of 5 unpriced variants.
  it('writes the price offers only when the send carries a price, the stock or the VAT rate', () => {
    expect(platformUpdateWritesOffers('TRENDYOL', ['IMAGES'])).toBe(false)
    expect(platformUpdateWritesOffers('TRENDYOL', ['TITLE', 'DESCRIPTION', 'IMAGES', 'ATTRIBUTES', 'DESI', 'DELIVERY'])).toBe(false)
    // The VAT rate goes from the offer, so a VAT send writes it first.
    expect(platformUpdateWritesOffers('TRENDYOL', ['VAT_RATE'])).toBe(true)
    expect(platformUpdateWritesOffers('TRENDYOL', ['IMAGES', 'PRICE'])).toBe(true)
    expect(platformUpdateWritesOffers('TRENDYOL', ['STOCK'])).toBe(true)
    expect(platformUpdateWritesOffers('HEPSIBURADA', ['IMAGES'])).toBe(false)
    expect(platformUpdateWritesOffers('HEPSIBURADA', ['VAT_RATE'])).toBe(true)
    expect(platformUpdateWritesOffers('PTTAVM', ['IMAGES'])).toBe(false)
    expect(platformUpdateWritesOffers('N11', ['DESCRIPTION'])).toBe(false)
    expect(platformUpdateWritesOffers('PAZARAMA', ['PRICE'])).toBe(true)
    // Shopify takes the whole card, price included, whatever is picked.
    expect(platformUpdateWritesOffers('SHOPIFY', ['IMAGES'])).toBe(true)
  })

  it('names one picked product field in the toast, more as ürün bilgisi', () => {
    expect(productInformationLabel(['IMAGES'])).toBe('görseller')
    expect(productInformationLabel(['TITLE'])).toBe('ürün adı')
    expect(productInformationLabel(['TITLE', 'IMAGES'])).toBe('ürün bilgisi')
    expect(productInformationLabel([])).toBe('ürün bilgisi')
  })
})

describe('editor offer price reason', () => {
  it('names Hızlı Güncelle, the Platformlarda Güncelle window and a first price apart', () => {
    expect(editorOfferPriceReason({ quick: true })).toBe('Hızlı Güncelle')
    expect(editorOfferPriceReason({ quick: false })).toBe('Platformlarda Güncelle')
    expect(editorOfferPriceReason({})).toBe('Platformlarda Güncelle')
    expect(editorOfferPriceReason(null)).toBe('İlk ürün fiyatı')
  })
})

describe('not taken sentence', () => {
  it('names what the API does not take and where to change it; Shopify and a field that goes say nothing', () => {
    expect(notTakenSentence('N11', platformUpdatePlan('N11', ['IMAGES']).skipped)).toBe(
      "N11 API ile görseller güncellenmiyor; bunları N11 satıcı panelinden değiştirin. N11'e API ile yalnız açıklama, kategori özellikleri, KDV oranı ve teslimat süresi gider."
    )
    expect(notTakenSentence('PAZARAMA', ['TITLE', 'IMAGES', 'PRICE'])).toBe("Pazarama API ile ürün içeriği (ürün adı ve görseller) güncellenmiyor; bunları Pazarama satıcı panelinden değiştirin. Pazarama'ya API ile yalnız KDV oranı gider.")
    expect(notTakenSentence('TRENDYOL', ['WARRANTY'])).toBe('Trendyol API ile garanti süresi güncellenmiyor.')
    expect(notTakenSentence('SHOPIFY', ['VAT_RATE'])).toBeUndefined()
    expect(notTakenSentence('TRENDYOL', platformUpdatePlan('TRENDYOL', ['IMAGES']).skipped)).toBeUndefined()
  })
})

describe('Hepsiburada pictures alone (owner, 12 Dec 2026)', () => {
  it('sends only the pictures when Görseller is the one product field, price and stock still apart', () => {
    const alone = platformUpdatePlan('HEPSIBURADA', ['IMAGES'])
    expect(alone).toMatchObject({ fields: ['IMAGES'], bundled: [], sends: ['Görseller'], extras: [], productFields: ['IMAGES'] })
    const withPrice = platformUpdatePlan('HEPSIBURADA', ['IMAGES', 'PRICE'])
    expect(withPrice).toMatchObject({ productFields: ['IMAGES'], sends: ['Görseller', 'Satış Fiyatı'], price: true, bundled: [] })
  })

  it('keeps the whole package once another product field is picked', () => {
    for (const pick of [['DESCRIPTION', 'ATTRIBUTES'], ['IMAGES', 'DELIVERY'], ['IMAGES', 'WARRANTY'], ['DESCRIPTION', 'DELIVERY']] as const) {
      expect(platformUpdatePlan('HEPSIBURADA', pick).sends).toContain('Ürün Adı')
    }
    // Trendyol is untouched by the Hepsiburada rule.
    expect(platformUpdatePlan('TRENDYOL', ['IMAGES']).sends).toEqual(['Görseller'])
  })
})

// Owner, 23 Dec 2026: an empty Menşei must not hold a name or description; from the Ürünler list the whole package still goes.
describe('Hepsiburada name and description alone', () => {
  it('sends only what is picked from the product’s editor, price and stock still apart', () => {
    expect(platformUpdatePlan('HEPSIBURADA', ['TITLE'])).toMatchObject({ fields: ['TITLE'], bundled: [], sends: ['Ürün Adı'], extras: [], productFields: ['TITLE'] })
    expect(platformUpdatePlan('HEPSIBURADA', ['DESCRIPTION', 'TITLE', 'IMAGES'])).toMatchObject({ bundled: [], sends: ['Ürün Adı', 'Açıklama', 'Görseller'], extras: [] })
    expect(platformUpdatePlan('HEPSIBURADA', ['DESCRIPTION', 'PRICE'])).toMatchObject({ productFields: ['DESCRIPTION'], sends: ['Açıklama', 'Satış Fiyatı'], price: true, bundled: [] })
  })

  it('sends the whole package from the Ürünler list, where only the pictures go alone', () => {
    const list = platformUpdatePlan('HEPSIBURADA', ['DESCRIPTION'], { fromList: true })
    expect(list.sends).toContain('Kategori Özellikleri')
    expect(list.bundled).toContain('TITLE')
    expect(platformUpdatePlan('HEPSIBURADA', ['IMAGES'], { fromList: true }).sends).toEqual(['Görseller'])
    expect(platformUpdateAloneOnlyInEditor('HEPSIBURADA', ['DESCRIPTION', 'STOCK'])).toBe(true)
    expect([['IMAGES'], ['DESCRIPTION', 'DESI'], ['STOCK']].map(pick => platformUpdateAloneOnlyInEditor('HEPSIBURADA', pick as PlatformUpdateField[]))).toEqual([false, false, false])
    expect(platformUpdateAloneOnlyInEditor('TRENDYOL', ['DESCRIPTION'])).toBe(false)
  })
})

// Owner, 19 Dec 2026: a send waits for the variants' pictures only when the pictures go; the store keeps its own otherwise.
describe('platform update sends pictures', () => {
  it('is true where Görseller goes, picked or riding in Hepsiburada’s package, and never for Shopify or a price and stock update', () => {
    const sends = (code: string, fields: Parameters<typeof platformUpdateSendsPictures>[1]) => platformUpdateSendsPictures(code, fields)
    expect(['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA', 'PTTAVM', 'SHOPIFY'].map(code => sends(code, ['PRICE', 'STOCK']))).toEqual([false, false, false, false, false, false])
    expect(['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA', 'PTTAVM', 'SHOPIFY'].map(code => sends(code, ['IMAGES']))).toEqual([true, true, false, false, true, false])
    // Trendyol takes a title alone, Hepsiburada too from the editor; its product package carries the pictures with it.
    expect(sends('TRENDYOL', ['TITLE', 'DESI'])).toBe(false)
    expect(sends('HEPSIBURADA', ['TITLE'])).toBe(false)
    expect(platformUpdateSendsPictures('HEPSIBURADA', ['TITLE'], { fromList: true })).toBe(true)
    expect(sends('HEPSIBURADA', ['TITLE', 'DESI'])).toBe(true)
    expect(sends('HEPSIBURADA', ['DELIVERY', 'PRICE'])).toBe(false)
  })

  it('is true for any product field to a Trendyol card not approved yet: its update is the whole card; price and stock still go apart', () => {
    const unapproved = { trendyolUnapproved: true }
    expect(platformUpdateSendsPictures('TRENDYOL', ['TITLE'], unapproved)).toBe(true)
    expect(platformUpdateSendsPictures('TRENDYOL', ['DELIVERY'], unapproved)).toBe(true)
    expect(platformUpdateSendsPictures('TRENDYOL', ['PRICE', 'STOCK'], unapproved)).toBe(false)
    // Trendyol takes no warranty: nothing goes.
    expect(platformUpdateSendsPictures('TRENDYOL', ['WARRANTY'], unapproved)).toBe(false)
    expect(platformUpdateSendsPictures('PTTAVM', ['TITLE'], unapproved)).toBe(false)
  })
})
