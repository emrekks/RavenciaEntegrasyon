import { describe, expect, it } from 'vitest'
import {
  chosenGapSkipped,
  isNoExternalChanges,
  marketplacePublishLines,
  productPublicationTargets,
  productSaveFeedback,
  publicationCancelMessage,
  publicationRefreshMessage,
  type MarketplacePublishOutcome,
  type ProductSaveOutcome
} from './product-publication-submit'

const publish = (overrides: Partial<MarketplacePublishOutcome>): MarketplacePublishOutcome => ({
  platformName: 'Trendyol',
  platformCode: 'TRENDYOL',
  familyCards: 1,
  enqueuedCards: 0,
  enqueuedVariants: 0,
  skipped: { live: 0, running: 0, matched: 0 },
  failures: new Map(),
  ...overrides
})

const save = (overrides: Partial<ProductSaveOutcome>): ProductSaveOutcome => ({
  created: false,
  productChanged: true,
  savedParts: [],
  versionRetried: false,
  saveWarnings: [],
  publishRequested: true,
  publications: [],
  publicationErrors: [],
  ...overrides
})

describe('marketplace publish lines', () => {
  it('says a family a marketplace holds as one product was queued as one product', () => {
    expect(marketplacePublishLines(publish({ platformName: 'Shopify', platformCode: 'SHOPIFY', familyCards: 8, enqueuedCards: 8, enqueuedVariants: 24 })))
      .toEqual(['Shopify: model ailesi (8 rengin tamamı, 24 varyant) tek ürün olarak gönderiliyor.'])
    expect(marketplacePublishLines(publish({ platformName: 'PttAVM', platformCode: 'PTTAVM', familyCards: 8, enqueuedCards: 8, enqueuedVariants: 24 })))
      .toEqual(['PttAVM: model ailesi (8 rengin tamamı, 24 varyant) tek ürün olarak gönderiliyor.'])
  })

  it('counts cards and variants for a marketplace that lists every card on its own, with the cards it skipped', () => {
    expect(marketplacePublishLines(publish({ familyCards: 8, enqueuedCards: 6, enqueuedVariants: 18, skipped: { live: 2, running: 0, matched: 0 } })))
      .toEqual(['Trendyol: 6 renk kartı (18 varyant) gönderiliyor; 2 renk kartı zaten yayında, atlandı.'])
  })

  it('says a card already on the marketplace sent only its missing variants', () => {
    // MZ021Y-CD on Trendyol: before, the card was skipped whole ("7 renk kartı ... zaten eşleşmiş, atlandı").
    expect(marketplacePublishLines(publish({ familyCards: 7, enqueuedCards: 1, enqueuedVariants: 3, addedToListingCards: 1, skipped: { live: 0, running: 0, matched: 6 } })))
      .toEqual(['Trendyol: 1 renk kartı için eksik 3 varyant gönderiliyor; 6 renk kartı pazaryerinde zaten eşleşmiş, atlandı.'])
    expect(marketplacePublishLines(publish({ enqueuedCards: 1, enqueuedVariants: 2, addedToListingCards: 1 })))
      .toEqual(['Trendyol: eksik 2 varyant gönderiliyor.'])
  })

  // Owner 11.11.2026 (RYP006): each group says what happens to it, per marketplace.
  const mürdüm = { kind: 'new-colour' as const, colour: 'Mürdüm', variants: 3, skus: ['RYP006-19', 'RYP006-20', 'RYP006-21'] }
  it('says a new colour opens as its own card on Trendyol and joins the product on Shopify', () => {
    expect(marketplacePublishLines(publish({ enqueuedCards: 1, enqueuedVariants: 3, addedToListingCards: 1, liveVariants: 18, groups: [mürdüm] })))
      .toEqual(['Trendyol: Mürdüm yeni kart olarak açılıyor (3 varyant); 18 varyant zaten yayında.'])
    expect(marketplacePublishLines(publish({ platformName: 'Shopify', platformCode: 'SHOPIFY', enqueuedCards: 1, enqueuedVariants: 3, addedToListingCards: 1, liveVariants: 18, groups: [mürdüm] })))
      .toEqual(['Shopify: Mürdüm ürüne yeni renk olarak ekleniyor (3 varyant); 18 varyant zaten yayında.'])
  })

  it('names new sizes of a live colour, and the variants the server left out with their reasons', () => {
    const groups = [{ kind: 'existing-colour' as const, colour: 'Haki', variants: 1, skus: ['H-2'] }, mürdüm]
    const skippedVariants = [{ sku: 'RYP006-21', code: 'CHANNEL_OFFER_REQUIRED', message: 'Etkin Trendyol fiyatı yok.' }]
    expect(marketplacePublishLines(publish({ enqueuedCards: 1, enqueuedVariants: 4, addedToListingCards: 1, liveVariants: 18, groups, skippedVariants }))).toEqual([
      'Trendyol: Haki kartına 1 varyant ekleniyor; Mürdüm yeni kart olarak açılıyor (2 varyant); 18 varyant zaten yayında.',
      'Trendyol: 1 varyant gönderilmedi — RYP006-21: Etkin Trendyol fiyatı yok.'
    ])
  })

  it('names a single product and its variants', () => {
    expect(marketplacePublishLines(publish({ platformName: 'n11', platformCode: 'N11', enqueuedCards: 1, enqueuedVariants: 3 })))
      .toEqual(['n11: ürün (3 varyant) gönderiliyor.'])
  })

  it('says why nothing new went when every card was skipped', () => {
    expect(marketplacePublishLines(publish({ skipped: { live: 1, running: 0, matched: 0 } }))).toEqual(['Trendyol: zaten yayında, atlandı; yeni gönderim yapılmadı.'])
    expect(marketplacePublishLines(publish({ platformName: 'Shopify', platformCode: 'SHOPIFY', familyCards: 8, skipped: { live: 5, running: 3, matched: 0 } })))
      .toEqual(['Shopify: 5 renk kartı zaten yayında, 3 renk kartı için yayın işi zaten sürüyor, atlandı; yeni gönderim yapılmadı.'])
  })

  it('names the marketplace and the cards on every refusal', () => {
    const failures = new Map([['Birden fazla varyant Shopify\'da ancak renk, beden gibi bir seçenekle ayrılabilir.', [0, 1, 2, 3, 4, 5, 6, 7]]])
    expect(marketplacePublishLines(publish({ platformName: 'Shopify', platformCode: 'SHOPIFY', familyCards: 8, failures }))).toEqual([
      'Shopify: gönderilmedi — Birden fazla varyant Shopify\'da ancak renk, beden gibi bir seçenekle ayrılabilir. (8 renk kartında)'
    ])
    expect(marketplacePublishLines(publish({ platformName: 'n11', platformCode: 'N11', familyCards: 8, enqueuedCards: 7, enqueuedVariants: 21, failures: new Map([['Kategori eksik.', [2]]]) }))).toEqual([
      'n11: 7 renk kartı (21 varyant) gönderiliyor.',
      'n11: gönderilmedi — Kategori eksik. (3. renk kartı)'
    ])
  })
})

describe('product save feedback', () => {
  it('titles a started publication "Aktarım Başladı" as work in progress, never as done (RYP003T, 7 Nov 2026)', () => {
    const feedback = productSaveFeedback(save({
      publications: [
        publish({ platformName: 'Shopify', platformCode: 'SHOPIFY', familyCards: 8, enqueuedCards: 8, enqueuedVariants: 24 }),
        publish({ familyCards: 8, skipped: { live: 8, running: 0, matched: 0 } })
      ]
    }))
    expect(feedback).toEqual({
      title: 'Aktarım Başladı',
      lines: [
        'Ürün bilgileri kaydedildi.',
        'Shopify: model ailesi (8 rengin tamamı, 24 varyant) tek ürün olarak gönderiliyor.',
        'Trendyol: 8 renk kartı zaten yayında, atlandı; yeni gönderim yapılmadı.'
      ],
      report: {
        notes: ['Ürün bilgileri kaydedildi.'],
        blocks: [
          { name: 'Shopify', status: 'sending', rows: [{ text: 'Model ailesi (8 rengin tamamı, 24 varyant) tek ürün olarak gönderiliyor' }] },
          { name: 'Trendyol', status: undefined, rows: [{ text: '8 renk kartı zaten yayında, atlandı; yeni gönderim yapılmadı' }] }
        ]
      },
      kind: 'info',
      persistent: true
    })
  })

  it('does not claim a save when the form had no changes', () => {
    const feedback = productSaveFeedback(save({ productChanged: false, publications: [publish({ enqueuedCards: 1, enqueuedVariants: 3 })] }))
    expect(feedback.lines).toEqual(['Trendyol: ürün (3 varyant) gönderiliyor.'])
    expect(feedback).toMatchObject({ kind: 'info', persistent: true })
  })

  it('keeps a partly refused publication on screen as a warning', () => {
    const feedback = productSaveFeedback(save({
      publications: [publish({ enqueuedCards: 1, enqueuedVariants: 3 })],
      publicationErrors: [{ platformName: 'Pazarama', message: 'Marka eşleşmesi yok.' }]
    }))
    expect(feedback.title).toBe('Yayın Kısmen Başlatıldı')
    expect(feedback.lines).toContain('Pazarama: gönderilmedi — Marka eşleşmesi yok.')
    // D-8: the refusal is finished, so the history keeps it although it stays on screen.
    expect(feedback).toMatchObject({ kind: 'warning', persistent: true, record: true })
  })

  it('titles a publication that queued nothing and was refused "Yayın Başlatılamadı"', () => {
    const feedback = productSaveFeedback(save({ productChanged: false, publications: [publish({ failures: new Map([['Kategori eksik.', [0]]]) })] }))
    expect(feedback).toMatchObject({ title: 'Yayın Başlatılamadı', lines: ['Trendyol: gönderilmedi — Kategori eksik.'], kind: 'error', persistent: true })
  })

  it('says "Ürün Kaydedildi" when every marketplace was already live, as information', () => {
    const feedback = productSaveFeedback(save({ publications: [publish({ skipped: { live: 1, running: 0, matched: 0 } })] }))
    expect(feedback).toMatchObject({ title: 'Ürün Kaydedildi', kind: 'info', persistent: false, durationMs: 8000 })
  })

  // Live 2026-11-02 (RYP006): Trendyol went out, the toast said "Yayın Başlatıldı" and nothing of the n11, Pazarama and
  // PTT AVM cards beside it that read "Yayın için zorunlu eksik".
  it('names every marketplace left out for a required gap and does not call the publication a full success', () => {
    const feedback = productSaveFeedback(save({
      productChanged: false,
      publications: [publish({ enqueuedCards: 1, enqueuedVariants: 18 })],
      gapSkipped: [{ platformName: 'n11', requiredGaps: 1 }, { platformName: 'Pazarama', requiredGaps: 2 }]
    }))
    expect(feedback).toEqual({
      title: 'Yayın Kısmen Başlatıldı',
      lines: [
        'Trendyol: ürün (18 varyant) gönderiliyor.',
        'n11: gönderilmedi — yayın için 1 zorunlu eksik var; kartındaki eksikler giderilince seçilebilir.',
        'Pazarama: gönderilmedi — yayın için 2 zorunlu eksik var; kartındaki eksikler giderilince seçilebilir.'
      ],
      report: {
        notes: [],
        blocks: [
          { name: 'Trendyol', status: 'sending', rows: [{ text: 'Ürün (18 varyant) gönderiliyor' }] },
          { name: 'n11', status: 'not-sent', rows: [{ text: 'Yayın için 1 zorunlu eksik var', hint: 'Kartındaki eksikler giderilince seçilebilir' }] },
          { name: 'Pazarama', status: 'not-sent', rows: [{ text: 'Yayın için 2 zorunlu eksik var', hint: 'Kartındaki eksikler giderilince seçilebilir' }] }
        ]
      },
      kind: 'warning',
      persistent: true,
      record: true
    })
  })

  it('says nothing started when the only marketplaces left had required gaps', () => {
    const feedback = productSaveFeedback(save({ productChanged: false, gapSkipped: [{ platformName: 'Hepsiburada', requiredGaps: 2 }] }))
    expect(feedback).toEqual({
      title: 'Yayın Başlatılamadı',
      lines: ['Hepsiburada: gönderilmedi — yayın için 2 zorunlu eksik var; kartındaki eksikler giderilince seçilebilir.'],
      report: { notes: [], blocks: [{ name: 'Hepsiburada', status: 'not-sent', rows: [{ text: 'Yayın için 2 zorunlu eksik var', hint: 'Kartındaki eksikler giderilince seçilebilir' }] }] },
      kind: 'warning',
      persistent: true,
      record: true
    })
  })

  it('keeps a refusal an error when a gap was also left out', () => {
    const feedback = productSaveFeedback(save({
      publicationErrors: [{ platformName: 'Shopify', message: 'Yetki yok.' }],
      gapSkipped: [{ platformName: 'n11', requiredGaps: 1 }]
    }))
    expect(feedback).toMatchObject({ title: 'Yayın Başlatılamadı', kind: 'error', persistent: true })
  })

  it('says a plain save saved the product, and when Yayınla had no marketplace selected', () => {
    expect(productSaveFeedback(save({ publishRequested: false, savedParts: ['stok'] }))).toEqual({
      title: 'Ürün Kaydedildi', lines: ['Ürün bilgileri ve stok kaydedildi.'], kind: 'success', persistent: false, durationMs: 3500
    })
    expect(productSaveFeedback(save({ publishRequested: false, productChanged: false })).lines).toEqual(['Kaydedilecek yeni değişiklik yoktu.'])
    expect(productSaveFeedback(save({})).lines).toEqual(['Ürün bilgileri kaydedildi.', 'Yayın için pazaryeri seçilmedi; ürün pazaryerlerine gönderilmedi.'])
  })

  // Review of A-6: every chosen marketplace refused its price, so nothing went out: neither "Aktarım Başladı" nor "no
  // marketplace selected".
  it('says nothing was sent when every chosen marketplace refused its price', () => {
    const warning = 'N11: fiyat yazılamadığı için bu platforma gönderilmedi. SKU-1: fiyat yazılmadı.'
    const update = productSaveFeedback(save({ updates: [], saveWarnings: [warning], priceRefused: ['N11'] }))
    expect(update.title).toBe('Hiçbir Platforma Gönderilmedi')
    expect(update.kind).toBe('error')
    const publish = productSaveFeedback(save({ saveWarnings: [warning], priceRefused: ['N11'] }))
    expect(publish.title).toBe('Hiçbir Platforma Gönderilmedi')
    expect(publish.lines).toEqual(['Ürün bilgileri kaydedildi.', warning])
    expect(productSaveFeedback(save({ updates: [{ platformName: 'Shopify', queued: { productInformation: false, priceInventory: true } }], saveWarnings: [warning], priceRefused: ['N11'] })).title).toBe('Aktarım Kısmen Başladı')
  })

  it('names what a new product saved', () => {
    const feedback = productSaveFeedback(save({ created: true, savedParts: ['görseller', 'stok', 'kanal fiyatları'], publications: [publish({ enqueuedCards: 1, enqueuedVariants: 2 })] }))
    expect(feedback.lines[0]).toBe('Ürün oluşturuldu; görseller, stok ve kanal fiyatları kaydedildi.')
    expect(feedback.title).toBe('Aktarım Başladı')
  })

  // L41-6 (owner, 14 Nov 2026: a part went, a part did not: a warning).
  it('is a warning when a marketplace refused its price and the others went, an error when nothing went', () => {
    const priceWarnings = ['N11: fiyat yazılamadığı için bu platforma gönderilmedi. SKU-1: fiyat yazılmadı.']
    const sent = productSaveFeedback(save({ priceWarnings, priceRefused: ['N11'], publications: [publish({ enqueuedCards: 1, enqueuedVariants: 1 })] }))
    expect(sent).toMatchObject({ kind: 'warning', persistent: true, record: true, title: 'Yayın Kısmen Başlatıldı' })
    expect(sent.lines).toContain(priceWarnings[0])
    expect(productSaveFeedback(save({ priceWarnings, priceRefused: ['N11'] })).kind).toBe('error')
    expect(productSaveFeedback(save({ priceWarnings, priceRefused: ['N11'], saveWarnings: ['Stok kaydedilemedi: SKU-1: stok değişti.'], publications: [publish({ enqueuedCards: 1, enqueuedVariants: 1 })] })).kind).toBe('error')
  })

  it('makes a stock that was not saved an error even when the publication started', () => {
    const feedback = productSaveFeedback(save({ saveWarnings: ['Stok kaydedilemedi: SKU-1: stok değişti.'], publications: [publish({ enqueuedCards: 1, enqueuedVariants: 1 })] }))
    expect(feedback).toMatchObject({ kind: 'error', persistent: true })
    expect(feedback.lines[1]).toBe('Stok kaydedilemedi: SKU-1: stok değişti.')
  })

  it('lists the update jobs per marketplace and the one that failed', () => {
    const feedback = productSaveFeedback(save({
      updates: [
        { platformName: 'Trendyol', queued: { productInformation: true, priceInventory: true } },
        { platformName: 'Hepsiburada', queued: { productInformation: true, priceInventory: false }, error: 'Bağlantı pasif.' }
      ]
    }))
    expect(feedback.title).toBe('Aktarım Kısmen Başladı')
    expect(feedback.lines).toEqual([
      'Ürün bilgileri kaydedildi.',
      'Trendyol: ürün bilgisi ve fiyat-stok gönderiliyor.',
      'Hepsiburada: ürün bilgisi gönderiliyor; ardından aktarım başlatılamadı — Bağlantı pasif.'
    ])
    expect(productSaveFeedback(save({ updates: [{ platformName: 'Shopify', queued: { productInformation: false, priceInventory: true } }] })).title).toBe('Aktarım Başladı')
  })

  // Live 10 Nov 2026 (MZ052BOD): Görseller alone read "ürün bilgisi (7 renkten 5 renk, 25 varyant) gönderiliyor".
  it('names the pictures when only they were picked', () => {
    const family = { cards: 7, queuedCards: 7, queuedVariants: 35, absent: [], failures: new Map() }
    const feedback = productSaveFeedback(save({ updates: [{ platformName: 'Trendyol', queued: { productInformation: true, priceInventory: false }, productInformationLabel: 'görseller', family }] }))
    expect(feedback.title).toBe('Aktarım Başladı')
    expect(feedback.lines).toContain('Trendyol: görseller (7 rengin tamamı, 35 varyant) gönderiliyor.')
  })
})

describe('publication card messages', () => {
  it('says a family held as one marketplace product is read for every card', () => {
    expect(publicationRefreshMessage('Shopify', 'SHOPIFY', 8)).toBe('Shopify: 8 renk kartının yayın durumu pazaryerinden yeniden sorgulanıyor.')
    expect(publicationRefreshMessage('Trendyol', 'TRENDYOL', 8)).toBe('Trendyol: yayın durumu pazaryerinden yeniden sorgulanıyor.')
  })

  it('says whether a stopped job stopped', () => {
    expect(publicationCancelMessage('n11', 'CANCELLED')).toContain('n11: yayın işi durduruldu.')
    expect(publicationCancelMessage('n11', 'RUNNING')).toBe('n11: yayın işinin durdurulması istendi; çalışan adım bitince durur.')
  })
})

describe('product publication submit targets', () => {
  it('does not enqueue marketplace jobs for a panel-only save', () => {
    expect(productPublicationTargets(true, ['trendyol-connection'])).toEqual([])
  })

  it('keeps selected marketplace targets for an explicit publish/update action', () => {
    expect(productPublicationTargets(false, ['trendyol-connection'])).toEqual(['trendyol-connection'])
  })
})

// Owner 2026-11-06: a Trendyol-only publish listed Hepsiburada, n11, Pazarama and PTT AVM as "gönderilmedi", called it
// "Yayın Kısmen Başlatıldı" and stayed on screen.
describe('a publish to the chosen marketplaces only', () => {
  const connections = [{ id: 'ty', name: 'Trendyol' }, { id: 'hb', name: 'Hepsiburada' }, { id: 'n11', name: 'n11' }, { id: 'pz', name: 'Pazarama' }]
  const gaps = { hb: 1, n11: 1, pz: 2 }

  it('names a gap only for a marketplace the user chose', () => {
    expect(chosenGapSkipped(connections, ['ty'], gaps, connection => connection.name)).toEqual([])
    expect(chosenGapSkipped(connections, ['ty', 'pz'], gaps, connection => connection.name)).toEqual([{ platformName: 'Pazarama', requiredGaps: 2 }])
  })

  it('reads a Trendyol-only publish as a transfer in progress, not as one left out', () => {
    const feedback = productSaveFeedback(save({
      productChanged: false,
      publications: [publish({ enqueuedCards: 1, enqueuedVariants: 18 })],
      gapSkipped: chosenGapSkipped(connections, ['ty'], gaps, connection => connection.name)
    }))
    expect(feedback).toEqual({
      title: 'Aktarım Başladı',
      lines: ['Trendyol: ürün (18 varyant) gönderiliyor.'],
      report: { notes: [], blocks: [{ name: 'Trendyol', status: 'sending', rows: [{ text: 'Ürün (18 varyant) gönderiliyor' }] }] },
      kind: 'info',
      persistent: true
    })
  })
})

describe('missing value mappings of several colours', () => {
  const gap = (
    colour: string,
    card: string
  ) => [
    `'Web Color: ${colour}' için doğrulanmış Trendyol değer eşlemesi yok. Eşleştirmeler › Kategori Eşleme'de kategorinin Kategori Özellikleri penceresinden bu panel değerini bir Trendyol değeriyle eşleyin.`,
    [card]
  ] as const

  it('says the gap once with every value, not one refusal per colour, and as a warning', () => {
    const feedback = productSaveFeedback({
      created: false, productChanged: false, savedParts: [], versionRetried: false, saveWarnings: [], publishRequested: false, publications: [], publicationErrors: [],
      updates: [
        {
          platformName: 'Trendyol',
          queued: { productInformation: true, priceInventory: false },
          productInformationLabel: 'görseller',
          family: { cards: 10, queuedCards: 5, queuedVariants: 15, absent: [], failures: new Map([gap('İndigo', 'İndigo'), gap('Mürdüm', 'Kahverengi')]) }
        }
      ]
    })
    expect(feedback).toMatchObject({ title: 'Aktarım Kısmen Başladı', kind: 'warning', persistent: true })
    expect(feedback.lines).toEqual([
      'Trendyol: görseller (10 renkten 5 renk, 15 varyant) gönderiliyor.',
      'Trendyol: 2 renk gönderilmedi: Web Color eşlemesi eksik — İndigo, Mürdüm.',
      "Eşleştirmeler › Kategori Eşleme › Kategori Özellikleri'nden eşleyin."
    ])
  })
})

// Live 30 Nov–1 Dec 2026: "nothing new to send" (NO_EXTERNAL_CHANGES) showed as a red "Aktarım Başlatılamadı".
describe('a price/stock send with nothing new', () => {
  it('is information, not a failure', () => {
    const feedback = productSaveFeedback(save({ productChanged: false, updates: [{ platformName: 'Hepsiburada', queued: { productInformation: false, priceInventory: false }, priceInventoryUnchanged: { price: true, stock: true } }] }))
    expect(feedback.title).toBe('Gönderilecek Değişiklik Yok')
    expect(feedback.kind).toBe('info')
    expect(feedback.lines).toEqual(['Hepsiburada: fiyat ve stok zaten güncel, gönderilecek değişiklik yok.'])
    expect(isNoExternalChanges({ code: 'NO_EXTERNAL_CHANGES' })).toBe(true)
    expect(isNoExternalChanges(new Error('x'))).toBe(false)
  })
})

describe('the first line of the save toast', () => {
  const line = (overrides: Partial<ProductSaveOutcome>) => productSaveFeedback(save({ publishRequested: false, ...overrides })).lines[0]

  it('lists what an edit saved as a natural sentence, whatever the combination', () => {
    expect(line({ savedParts: [] })).toBe('Ürün bilgileri kaydedildi.')
    expect(line({ savedParts: ['görseller'] })).toBe('Ürün bilgileri ve görseller kaydedildi.')
    expect(line({ savedParts: ['görseller', 'görsel sırası'] })).toBe('Ürün bilgileri, görseller ve görsel sırası kaydedildi.')
    expect(line({ savedParts: ['beden tablosu', 'renk kartlarının görselleri (Siyah +1)', 'görsel sırası', 'stok'] })).toBe('Ürün bilgileri, beden tablosu, renk kartlarının görselleri (Siyah +1), görsel sırası ve stok kaydedildi.')
    expect(line({ savedParts: ['diğer renklerin beden tablosu', 'stok'] })).toBe('Ürün bilgileri, diğer renklerin beden tablosu ve stok kaydedildi.')
  })

  it('says a removal as its own sentence, not as something saved', () => {
    expect(line({ savedParts: ['beden tablosu işareti kaldırıldı', 'görsel sırası'] })).toBe('Ürün bilgileri ve görsel sırası kaydedildi. Beden tablosu işareti kaldırıldı.')
    expect(line({ savedParts: ['görseller', '2 görsel modelden kaldırıldı'] })).toBe('Ürün bilgileri ve görseller kaydedildi. 2 görsel modelden kaldırıldı.')
    expect(line({ savedParts: ['beden tablosu işareti kaldırıldı', '1 görsel modelden kaldırıldı'] })).toBe('Ürün bilgileri kaydedildi. Beden tablosu işareti kaldırıldı. 1 görsel modelden kaldırıldı.')
  })

  it('says what was saved even when the form itself held no change, and nothing when nothing was', () => {
    expect(line({ productChanged: false, savedParts: ['görseller', 'görsel sırası'] })).toBe('Görseller ve görsel sırası kaydedildi.')
    expect(line({ productChanged: false, savedParts: ['2 görsel modelden kaldırıldı'] })).toBe('2 görsel modelden kaldırıldı.')
    expect(line({ productChanged: false, savedParts: [] })).toBe('Kaydedilecek yeni değişiklik yoktu.')
  })

  it('lists a new product the same way', () => {
    expect(line({ created: true, savedParts: [] })).toBe('Ürün oluşturuldu.')
    expect(line({ created: true, savedParts: ['görseller'] })).toBe('Ürün oluşturuldu; görseller kaydedildi.')
    expect(line({ created: true, savedParts: ['görseller', 'stok'] })).toBe('Ürün oluşturuldu; görseller ve stok kaydedildi.')
  })
})

describe('the tone of a save that only gives a hint', () => {
  const hint = "Görsel atanmayan renk: Bordo. Atamazsanız görselsiz sayılır (galerideki 12 görsel ortak), görsel isteyen gönderimler atamanızı bekler. Seçeneklere Görsel Ata'dan ayırabilirsiniz."
  it('is a warning, not an error, when the product was saved and only a hint follows', () => {
    const feedback = productSaveFeedback(save({ publishRequested: false, saveHints: [hint] }))
    expect(feedback).toMatchObject({ title: 'Ürün Kaydedildi', kind: 'warning', persistent: false, durationMs: 12_000, record: true })
    expect(feedback.lines).toEqual(['Ürün bilgileri kaydedildi.', hint])
  })

  // A refusal must be read: a hint in the same answer never makes it close by itself.
  it('stays until it is closed when something was refused or left out beside the hint', () => {
    const job = { productInformation: true, priceInventory: false }
    const refusals = [
      save({ saveHints: [hint], updates: [{ platformName: 'Trendyol', queued: job }, { platformName: 'N11', queued: { productInformation: false, priceInventory: false }, error: 'reddedildi' }] }),
      save({ saveHints: [hint], publications: [publish({ enqueuedCards: 1, enqueuedVariants: 1 })], publicationErrors: [{ platformName: 'N11', message: 'reddedildi' }] }),
      save({ saveHints: [hint], publications: [publish({ enqueuedCards: 1, enqueuedVariants: 1 })], gapSkipped: [{ platformName: 'N11', requiredGaps: 2 }] })
    ]
    for (const outcome of refusals) {
      const feedback = productSaveFeedback(outcome)
      expect(feedback).toMatchObject({ kind: 'warning', persistent: true })
      expect(feedback.durationMs).toBeUndefined()
      expect(feedback.lines).toContain(hint)
    }
  })

  it('stays an error when something asked failed, hint or not', () => {
    expect(productSaveFeedback(save({ publishRequested: false, saveHints: [hint], saveWarnings: ['Stok kaydedilemedi: SKU-1: stok değişti.'] })).kind).toBe('error')
    expect(productSaveFeedback(save({ saveHints: [hint], publicationErrors: [{ platformName: 'N11', message: 'reddedildi' }], publications: [publish({})] })).kind).toBe('error')
    expect(productSaveFeedback(save({ updates: [{ platformName: 'Shopify', queued: { productInformation: false, priceInventory: false }, error: 'başlatılamadı' }], saveHints: [hint] })).kind).toBe('error')
  })

  it('stays and is recorded when a picked field stayed behind, with a hint or without', () => {
    const held = ['Kategori Özellikleri gönderilmedi, Menşei zorunlu ve boş olduğu için liste tamamlanmıyor.']
    for (const saveHints of [[hint], []]) {
      const feedback = productSaveFeedback(save({ saveHints, updates: [{ platformName: 'Trendyol', queued: { productInformation: true, priceInventory: false }, held }] }))
      expect(feedback).toMatchObject({ title: 'Aktarım Kısmen Başladı', kind: 'warning', persistent: true, record: true })
      expect(feedback.durationMs).toBeUndefined()
      expect(feedback.lines).toContain(`Trendyol: ${held[0]}`)
    }
  })

  it('reads the hint for a while when jobs started: their result comes in a slot of its own', () => {
    const feedback = productSaveFeedback(save({ saveHints: [hint], publications: [publish({ enqueuedCards: 1, enqueuedVariants: 1 })] }))
    expect(feedback).toMatchObject({ title: 'Aktarım Başladı', kind: 'warning', persistent: false, durationMs: 12_000 })
    expect(feedback.lines).toContain(hint)
  })

  it('keeps "Ürün Kaydedildi" for success and hint, and says "Kısmen" when something asked failed', () => {
    expect(productSaveFeedback(save({ publishRequested: false })).title).toBe('Ürün Kaydedildi')
    expect(productSaveFeedback(save({ publishRequested: false, saveHints: [hint] })).title).toBe('Ürün Kaydedildi')
    const failed = productSaveFeedback(save({ publishRequested: false, saveWarnings: ['Stok kaydedilemedi: SKU-1: stok değişti.'] }))
    expect(failed).toMatchObject({ title: 'Ürün Kısmen Kaydedildi', kind: 'error' })
    expect(productSaveFeedback(save({ publishRequested: false, saveHints: [hint], saveWarnings: ['Stok kaydedilemedi.'] })).title).toBe('Ürün Kısmen Kaydedildi')
  })

  it('is a plain success when there is no hint', () => {
    expect(productSaveFeedback(save({ publishRequested: false })).kind).toBe('success')
  })
})
