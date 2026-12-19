import { describe, expect, it } from 'vitest'
import { notTakenSentence } from './product-editor/platform-update-fields'
import { productSaveFeedback, type MarketplacePublishOutcome, type MarketplaceUpdateOutcome, type ProductSaveOutcome } from './product-publication-submit'

const notListed = "Hepsiburada'da henüz ürün olarak yok (HB kodu bağlantısı yok); bu güncellemeye alınmadı. Önce Yayınla ile Hepsiburada'ya gönderin."
const notOpen = 'Hepsiburada ilanı henüz açılmadı (ürün katalogda eşleşti, satıcı envanterinde yok); bu güncellemeye alınmadı.'
const pttRefusal = 'Bu ürünün PttAVM kategorisi eşleşmemiş; önce kategori eşlemesini tamamlayın.'

const save = (updates: MarketplaceUpdateOutcome[], overrides: Partial<ProductSaveOutcome> = {}): ProductSaveOutcome => ({
  created: false, productChanged: false, savedParts: [], versionRetried: false, saveWarnings: [], publishRequested: false, publications: [], publicationErrors: [], updates, ...overrides
})
const skip = (sku: string, options: string, code: string, message: string) => ({ sku, options, code, message })
const family = (queuedVariants: number, overrides = {}) => ({ cards: 7, queuedCards: 7, queuedVariants, absent: [], failures: new Map<string, readonly string[]>(), ...overrides })
const sentImages = { queued: { productInformation: true, priceInventory: false }, productInformationLabel: 'görseller' }

// The owner's screenshot (11 Dec 2026): a Güncelle with pictures on Hepsiburada (two kinds of variants left out) and PttAVM (refused).
const screenshot = () => save([
  {
    platformName: 'Hepsiburada', ...sentImages, family: family(19),
    skippedVariants: [
      ...['2XL / Haki', '2XL / Kahverengi', '2XL / Lacivert', '2XL / Mürdüm', '2XL / Siyah', '2XL / Vizon'].map((options, index) => skip(`HB-${index}`, options, 'HEPSIBURADA_VARIANT_NOT_LISTED', notListed)),
      ...['M / Lacivert', 'XL / Lacivert', 'L / Taş Rengi'].map((options, index) => skip(`HB-OPEN-${index}`, options, 'HEPSIBURADA_LISTING_NOT_OPEN', notOpen))
    ]
  },
  { platformName: 'PttAVM', queued: { productInformation: false, priceInventory: false }, family: family(0, { queuedCards: 0, failures: new Map([[pttRefusal, ['Bej']]]) }) }
])

describe('result report of a save', () => {
  it('groups the screenshot case by marketplace with short rows, the variant names and long sentences behind a toggle', () => {
    const feedback = productSaveFeedback(screenshot())
    expect(feedback).toMatchObject({ title: 'Aktarım Kısmen Başladı', kind: 'warning', persistent: true })
    expect(feedback.report?.notes).toEqual([])
    const [hepsiburada, ptt] = feedback.report!.blocks
    expect(hepsiburada).toEqual({
      name: 'Hepsiburada',
      status: 'partial',
      rows: [
        { text: '7 rengin tamamı, 19 varyant, görseller gönderiliyor' },
        {
          text: "6 varyant atlandı: Hepsiburada'da henüz yok",
          hint: 'Önce Yayınla ile gönderin',
          items: ['2XL / Haki', '2XL / Kahverengi', '2XL / Lacivert', '2XL / Mürdüm', '2XL / Siyah', '2XL / Vizon'],
          itemsLabel: 'Varyantları',
          detail: notListed
        },
        { text: '3 varyant atlandı: ilan henüz açılmadı', hint: undefined, items: ['M / Lacivert', 'XL / Lacivert', 'L / Taş Rengi'], itemsLabel: 'Varyantları', detail: notOpen }
      ]
    })
    expect(ptt).toEqual({
      name: 'PttAVM',
      status: 'not-sent',
      rows: [{ text: '1 renk gönderilmedi', items: ['Bej'], itemsLabel: 'Renkleri', detail: pttRefusal }]
    })
  })

  it('keeps every sentence the toast said before in the lines', () => {
    const lines = productSaveFeedback(screenshot()).lines
    expect(lines).toContain(`Hepsiburada: 6 varyant güncellenmedi (2XL / Haki, 2XL / Kahverengi, 2XL / Lacivert, 2XL / Mürdüm, 2XL / Siyah, 2XL / Vizon) — ${notListed}`)
    expect(lines).toContain(`Hepsiburada: 3 varyant güncellenmedi (M / Lacivert, XL / Lacivert, L / Taş Rengi) — ${notOpen}`)
  })

  it('shows a send that went whole as one "Gönderiliyor" row without a toggle', () => {
    const feedback = productSaveFeedback(save([{ platformName: 'Trendyol', queued: { productInformation: true, priceInventory: false } }]))
    expect(feedback.report).toEqual({ notes: [], blocks: [{ name: 'Trendyol', status: 'sending', rows: [{ text: 'Ürün bilgisi gönderiliyor' }] }] })
  })

  it('says how many colours went only when not all of them did, and joins price and stock to the same row', () => {
    const feedback = productSaveFeedback(save([{ platformName: 'Trendyol', queued: { productInformation: true, priceInventory: true }, family: family(12, { queuedCards: 4 }) }]))
    expect(feedback.report?.blocks[0].rows).toEqual([{ text: 'Ürün bilgisi (4/7 renk, 12 varyant) ve fiyat-stok gönderiliyor' }])
  })

  it('names the colours not on the marketplace as a row of their own with the action', () => {
    const feedback = productSaveFeedback(save([{ platformName: 'Trendyol', queued: { productInformation: true, priceInventory: false }, family: family(12, { queuedCards: 5, absent: ['Bej', 'Siyah'] }) }]))
    expect(feedback.report?.blocks[0]).toMatchObject({ status: 'partial' })
    expect(feedback.report?.blocks[0].rows[1]).toEqual({ text: '2 renk atlandı: bu mağazada yok', hint: 'Önce Yayınla ile gönderin', items: ['Bej', 'Siyah'], itemsLabel: 'Renkleri' })
  })

  it('shows a marketplace that sent nothing as "Gönderilmedi", the reason inline when it is short', () => {
    const feedback = productSaveFeedback(save([{ platformName: 'Hepsiburada', queued: { productInformation: false, priceInventory: false }, family: family(0, { queuedCards: 0, absent: ['Bej', 'Gri'] }) }]))
    expect(feedback.title).toBe('Aktarım Başlatılamadı')
    expect(feedback.report?.blocks).toEqual([{ name: 'Hepsiburada', status: 'not-sent', rows: [{ text: '2 renk atlandı: bu mağazada yok', hint: 'Önce Yayınla ile gönderin', items: ['Bej', 'Gri'], itemsLabel: 'Renkleri' }] }])
    const failed = productSaveFeedback(save([{ platformName: 'Shopify', queued: { productInformation: false, priceInventory: false }, error: 'Yetki yok.' }]))
    expect(failed.report?.blocks[0].rows).toEqual([{ text: 'Aktarım başlatılamadı: Yetki yok.' }])
  })

  it('has no status for a marketplace that was already up to date', () => {
    const feedback = productSaveFeedback(save([{ platformName: 'N11', queued: { productInformation: false, priceInventory: false }, priceInventoryUnchanged: { price: true, stock: true } }]))
    expect(feedback.report?.blocks).toEqual([{ name: 'N11', status: undefined, rows: [{ text: 'Fiyat ve stok zaten güncel', hint: 'Gönderilecek değişiklik yok' }] }])
  })

  it('shows several marketplaces as separate blocks and puts what belongs to none in the notes', () => {
    const feedback = productSaveFeedback(save([
      { platformName: 'Trendyol', queued: { productInformation: true, priceInventory: false } },
      { platformName: 'N11', queued: { productInformation: true, priceInventory: false } },
      { platformName: 'Pazarama', queued: { productInformation: true, priceInventory: false } }
    ], { productChanged: true, saveWarnings: ['Stok kaydedilemedi.'] }))
    expect(feedback.report?.notes).toEqual(['Ürün bilgileri kaydedildi.', 'Stok kaydedilemedi.'])
    expect(feedback.report?.blocks.map(block => [block.name, block.status])).toEqual([['Trendyol', 'sending'], ['N11', 'sending'], ['Pazarama', 'sending']])
  })

  it('collects the rows of one marketplace in one block even when two stores report it', () => {
    const feedback = productSaveFeedback(save([
      { platformName: 'Hepsiburada', queued: { productInformation: true, priceInventory: false } },
      { platformName: 'Hepsiburada', queued: { productInformation: false, priceInventory: false }, error: 'Mağaza yanıt vermedi.' }
    ]))
    expect(feedback.report?.blocks).toHaveLength(1)
    expect(feedback.report?.blocks[0]).toMatchObject({ name: 'Hepsiburada', status: 'partial' })
  })

  it('lists a long variant list whole behind the toggle', () => {
    const many = Array.from({ length: 40 }, (_, index) => skip(`S${index}`, `Beden ${index}`, 'HEPSIBURADA_VARIANT_NOT_LISTED', notListed))
    const feedback = productSaveFeedback(save([{ platformName: 'Hepsiburada', queued: { productInformation: true, priceInventory: false }, skippedVariants: many }]))
    const row = feedback.report!.blocks[0].rows[1]
    expect(row.text).toBe("40 varyant atlandı: Hepsiburada'da henüz yok")
    expect(row.items).toHaveLength(40)
  })

  it('uses the stock code when a skipped variant has no options, and a short unknown reason inline', () => {
    const feedback = productSaveFeedback(save([{ platformName: 'Trendyol', queued: { productInformation: true, priceInventory: false }, skippedVariants: [{ sku: 'SKU-11', options: null, code: 'X', message: 'Etkin fiyat yok. ' }] }]))
    expect(feedback.report?.blocks[0].rows[1]).toEqual({ text: '1 varyant atlandı: Etkin fiyat yok.', items: ['SKU-11'], itemsLabel: 'Varyantları', hint: undefined, detail: undefined })
  })

  it('keeps a long unknown reason out of the line and in the detail', () => {
    const long = 'Trendyol bu varyantın barkodunu başka bir ürüne bağlı gördüğü için gönderimi kabul etmedi.'
    const feedback = productSaveFeedback(save([{ platformName: 'Trendyol', queued: { productInformation: true, priceInventory: false }, skippedVariants: [{ sku: 'SKU-1', options: 'M', code: 'X', message: long }] }]))
    expect(feedback.report?.blocks[0].rows[1]).toMatchObject({ text: '1 varyant atlandı', detail: long })
  })

  // The update went without optional values it had no mapping for (never sent there, nothing deleted): a yellow row, not "Gönderilmedi".
  it('names the values an update went without as a warning of a queued send', () => {
    const feedback = productSaveFeedback(save([{ platformName: 'Trendyol', queued: { productInformation: true, priceInventory: false }, leftOutValues: ['Ürün Detayı: Yıkamalı', 'Koleksiyon: Düğün/Nikah', 'Ürün Detayı: Yıkamalı'] }]))
    expect(feedback.report?.blocks[0]).toMatchObject({ name: 'Trendyol', status: 'partial' })
    expect(feedback.report?.blocks[0].rows[1]).toMatchObject({ text: 'Eşlenmemiş değerler gönderilmedi: Ürün Detayı: Yıkamalı, Koleksiyon: Düğün/Nikah', hint: 'Güncelleme bunlar olmadan gitti; eşleyince gönderilir' })
    expect(feedback.kind).not.toBe('error')
  })

  it('has no report when no marketplace is in the result', () => {
    expect(productSaveFeedback(save([], { updates: undefined, publishRequested: false, productChanged: true })).report).toBeUndefined()
  })
})

describe('result report of a publication', () => {
  const publish = (overrides: Partial<MarketplacePublishOutcome>): MarketplacePublishOutcome => ({
    platformName: 'Trendyol', platformCode: 'TRENDYOL', familyCards: 1, enqueuedCards: 0, enqueuedVariants: 0, skipped: { live: 0, running: 0, matched: 0 }, failures: new Map(), ...overrides
  })
  const publication = (publications: MarketplacePublishOutcome[], overrides: Partial<ProductSaveOutcome> = {}): ProductSaveOutcome => ({
    created: false, productChanged: false, savedParts: [], versionRetried: false, saveWarnings: [], publishRequested: true, publications, publicationErrors: [], ...overrides
  })

  it('splits an adding send into one row per group and says what was left alone', () => {
    const feedback = productSaveFeedback(publication([publish({
      familyCards: 7, enqueuedCards: 2, enqueuedVariants: 6, addedToListingCards: 2, liveVariants: 9,
      groups: [{ kind: 'existing-colour', colour: 'Siyah', variants: 3, skus: ['A', 'B', 'C'] }, { kind: 'new-colour', colour: 'Mürdüm', variants: 3, skus: ['D', 'E', 'F'] }]
    })]))
    expect(feedback.report?.blocks[0]).toEqual({
      name: 'Trendyol',
      status: 'sending',
      rows: [{ text: 'Siyah kartına 3 varyant ekleniyor' }, { text: 'Mürdüm yeni kart olarak açılıyor (3 varyant)' }, { text: '9 varyant zaten yayında' }]
    })
  })

  it('names a refused card by its place and keeps the marketplace sentence in the detail when it is long', () => {
    const message = 'Trendyol bu kartın kategorisini kabul etmedi; kategori özelliklerini eşleyip tekrar deneyin.'
    const feedback = productSaveFeedback(publication([publish({ familyCards: 3, enqueuedCards: 2, enqueuedVariants: 6, openedCard: 0, failures: new Map([[message, [2]]]) })]))
    const block = feedback.report!.blocks[0]
    expect(block.status).toBe('partial')
    expect(block.rows.at(-1)).toMatchObject({ text: '3. renk kartı gönderilmedi', detail: message })
  })

  it('joins identical mapping gaps into one row with the values behind the toggle and the fix as its hint', () => {
    const failures = new Map([
      ["'Web Color: İndigo' için doğrulanmış Trendyol değer eşlemesi yok. Eşleştirmeler › Kategori Özellikleri'nden eşleyin.", [1]],
      ["'Web Color: Hardal' için doğrulanmış Trendyol değer eşlemesi yok. Eşleştirmeler › Kategori Özellikleri'nden eşleyin.", [2]]
    ])
    const feedback = productSaveFeedback(publication([publish({ familyCards: 3, failures })]))
    expect(feedback.report?.blocks[0]).toEqual({
      name: 'Trendyol',
      status: 'not-sent',
      rows: [{ text: '2 renk gönderilmedi: Web Color eşlemesi eksik', items: ['İndigo', 'Hardal'], itemsLabel: 'Değerleri', hint: "Eşleştirmeler › Kategori Eşleme › Kategori Özellikleri'nden eşleyin." }]
    })
  })

  it('puts a refusal of the whole step and a required gap in the block of their marketplace', () => {
    const feedback = productSaveFeedback(publication([], { publicationErrors: [{ platformName: 'Shopify', message: 'Yetki yok.' }], gapSkipped: [{ platformName: 'Shopify', requiredGaps: 1 }, { platformName: 'N11', requiredGaps: 2 }] }))
    expect(feedback.report?.blocks).toEqual([
      { name: 'Shopify', status: 'not-sent', rows: [{ text: 'Gönderilmedi: Yetki yok.' }, { text: 'Yayın için 1 zorunlu eksik var', hint: 'Kartındaki eksikler giderilince seçilebilir' }] },
      { name: 'N11', status: 'not-sent', rows: [{ text: 'Yayın için 2 zorunlu eksik var', hint: 'Kartındaki eksikler giderilince seçilebilir' }] }
    ])
  })

  it('keeps no report when no marketplace was chosen', () => {
    const feedback = productSaveFeedback(publication([], { productChanged: true }))
    expect(feedback.report).toBeUndefined()
    expect(feedback.lines).toEqual(['Ürün bilgileri kaydedildi.', 'Yayın için pazaryeri seçilmedi; ürün pazaryerlerine gönderilmedi.'])
  })
})

describe('Güncelle with only Görseller on every marketplace (incident 12 Dec 2026)', () => {
  const hbCategory = "Hepsiburada kategori eşlemesi yok: Eşleştirmeler › Kategori Eşleme › Hepsiburada sekmesinde 'Bluz' kategorisini eşleyin."
  const nothing = { queued: { productInformation: false, priceInventory: false } }
  const incident = () => save([
    { platformName: 'Trendyol', ...sentImages, family: family(19) },
    { platformName: 'Hepsiburada', ...nothing, platformCode: 'HEPSIBURADA', family: family(0, { queuedCards: 0, failures: new Map([[hbCategory, ['Bej', 'Haki', 'Lacivert', 'Mürdüm', 'Siyah', 'Vizon', 'Yeşil']]]) }) },
    { platformName: 'N11', ...nothing, platformCode: 'N11', notTaken: notTakenSentence('N11', ['IMAGES']) },
    { platformName: 'Pazarama', ...nothing, platformCode: 'PAZARAMA', notTaken: notTakenSentence('PAZARAMA', ['IMAGES']) }
  ])

  it('gives each marketplace its own block, in Turkish, with what to do', () => {
    const feedback = productSaveFeedback(incident())
    expect(feedback.title).toBe('Aktarım Kısmen Başladı')
    const blocks = feedback.report!.blocks
    expect(blocks.map(block => [block.name, block.status])).toEqual([['Trendyol', 'sending'], ['Hepsiburada', 'not-sent'], ['N11', 'not-sent'], ['Pazarama', 'not-sent']])
    expect(blocks[1].rows).toMatchObject([{ text: '7 rengin tamamı gönderilmedi', detail: hbCategory }])
    expect(blocks[2].rows).toEqual([{ text: 'N11 API ile görseller güncellenmiyor', hint: "Bunları N11 satıcı panelinden değiştirin. N11'e API ile yalnız açıklama, kategori özellikleri, KDV oranı ve teslimat süresi gider." }])
    expect(blocks[3].rows[0].text).toBe('Pazarama API ile ürün içeriği (görseller) güncellenmiyor')
    const said = JSON.stringify(feedback)
    expect(said).not.toMatch(/listing profile|gidecek olan yok/iu)
  })
})
