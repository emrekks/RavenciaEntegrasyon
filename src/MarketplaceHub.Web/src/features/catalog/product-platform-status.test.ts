import { describe, expect, it } from 'vitest'
import { isProductUpdateInFlight, productPlatformBreakdownLines, productPlatformBreakdownTip, productPlatformDisplayLabel } from './product-platform-status'
import { productPlatformDisplayState, productPlatformMarkTip, productPlatformMarkTone, productPlatformWaits, withProductPlatformSaleState, withProductPlatformWork } from './product-platform-status'

describe('product platform list status', () => {
  // Owner, 14 Nov 2026: products Trendyol rejected or still reviews are imported and say so, with Trendyol's reasons.
  it('names a rejected card with the reasons the marketplace gave, and a waiting one Onay Bekliyor', () => {
    const rejected = productPlatformDisplayState(['REJECTED'], false, 3, 3)
    expect(rejected).toBe('error')
    expect(productPlatformDisplayLabel('Trendyol', ['REJECTED'], 3, 3, rejected, 'Hatalı Marka Bilgisi')).toBe('Trendyol: Reddedildi · Hatalı Marka Bilgisi')
    expect(productPlatformDisplayLabel('Trendyol', ['REJECTED'], 3, 3, rejected, null)).toBe('Trendyol: Reddedildi')
    const some = productPlatformDisplayState(['PARTIAL_REJECTED'], false, 3, 3)
    expect(productPlatformDisplayLabel('Trendyol', ['PARTIAL_REJECTED'], 3, 3, some, '  ')).toBe('Trendyol: Bazı Varyantlar Reddedildi')
    const waiting = productPlatformDisplayState(['APPROVAL_PENDING'], true, 3, 3)
    expect(productPlatformDisplayLabel('Trendyol', ['APPROVAL_PENDING'], 3, 3, waiting)).toBe('Trendyol: Onay Bekliyor')
    expect(productPlatformDisplayLabel('Trendyol', ['CREATE_REJECTED'], 0, 3, 'error')).toBe('Trendyol: Yayın İşlemi Başarısız veya İncelemede')
  })

  it('shows imported and fully matched variants as linked without claiming publication', () => {
    const state = productPlatformDisplayState(['LINKED'], false, 35)

    expect(state).toBe('linked')
    expect(productPlatformDisplayLabel('Ravencia Canlı', ['LINKED'], 35, 35, state))
      .toBe('Ravencia Canlı Bağlantısı Var (35/35 Varyant)')
  })

  it('shows half-approved cards as partly live awaiting approval, not processing', () => {
    const state = productPlatformDisplayState(['APPROVAL_PARTIAL_PENDING', 'APPROVAL_PARTIAL_PENDING'], false, 12)

    expect(state).toBe('partial')
    expect(productPlatformDisplayLabel('Pazarama', ['APPROVAL_PARTIAL_PENDING'], 12, 24, state))
      .toBe('Pazarama: Kısmen Yayında · Onay Bekliyor (12/24)')
    expect(productPlatformDisplayState(['APPROVAL_PENDING', 'APPROVAL_PARTIAL_PENDING'], false, 3)).toBe('processing')
  })

  it('shows sends still waiting for the marketplace as processing, not inactive', () => {
    expect(productPlatformDisplayState(['CREATE_RESULT_UNKNOWN'], false, 0)).toBe('processing')
    expect(productPlatformDisplayState(['SHOPIFY_SUBMITTED'], false, 0)).toBe('processing')
  })

  it('shows partial marketplace matching as linked with its coverage', () => {
    const state = productPlatformDisplayState(['PARTIAL_LINKED'], false, 2)

    expect(state).toBe('linked')
    expect(productPlatformDisplayLabel('Trendyol', ['PARTIAL_LINKED'], 2, 4, state))
      .toBe('Trendyol Bağlantısı Var (2/4 Varyant)')
  })

  it('recognizes explicit mapping status when counts are unavailable', () => {
    const state = productPlatformDisplayState(['MAPPED'], false)

    expect(state).toBe('linked')
    expect(productPlatformDisplayLabel('Trendyol', ['MAPPED'], 0, 0, state))
      .toBe('Trendyol Bağlantısı Var')
  })

  it('shows Hepsiburada imports as linked after the matched variant data refreshes', () => {
    const state = productPlatformDisplayState(['IMPORT_ACCEPTED'], false, 2)

    expect(state).toBe('linked')
    expect(productPlatformDisplayLabel('Hepsiburada', ['IMPORT_ACCEPTED'], 2, 2, state))
      .toBe('Hepsiburada Bağlantısı Var (2/2 Varyant)')
  })

  it('shows Hepsiburada import processing states as in progress', () => {
    expect(productPlatformDisplayState(['IMPORT_SUBMITTED'], false)).toBe('processing')
    expect(productPlatformDisplayState(['IMPORT_IN_PROGRESS'], false)).toBe('processing')
  })

  it('shows a confirmed live listing as active', () => {
    const state = productPlatformDisplayState(['LIVE'], false)

    expect(state).toBe('active')
    expect(productPlatformDisplayLabel('Trendyol', ['LIVE'], 35, 35, state))
      .toBe('Trendyol: Ürün Yayında (35/35)')
  })

  it('is green only when every variant of the row is live there', () => {
    // RYP006 on Trendyol, 10 Nov 2026: the card is LIVE but the Mürdüm colour added after the send has no listing and no
    // link, 18 of 21.
    const state = productPlatformDisplayState(['LIVE'], false, 18, 21)
    expect(state).toBe('partial')
    expect(productPlatformDisplayLabel('Trendyol', ['LIVE'], 18, 21, state)).toBe('Trendyol: Kısmen Yayında (18/21)')
    // A family of several LIVE colour cards with one colour short.
    expect(productPlatformDisplayState(['LIVE', 'LIVE', 'LIVE'], false, 30, 36)).toBe('partial')
    // Every variant there stays green, on every marketplace.
    expect(productPlatformDisplayState(['LIVE', 'LIVE'], false, 21, 21)).toBe('active')
    expect(productPlatformDisplayLabel('Shopify', ['LIVE'], 21, 21, 'active')).toBe('Shopify: Ürün Yayında (21/21)')
    // LIVE beside LINKED with every variant matched stays green (MZ028IH); one short is partly live.
    expect(productPlatformDisplayState(['LIVE', 'LINKED'], false, 10, 10)).toBe('active')
    expect(productPlatformDisplayState(['LIVE', 'LINKED'], false, 9, 10)).toBe('partial')
  })

  // Owner, 15 Dec 2026: MZ051BYC on Trendyol, seven colour cards (2 LIVE published from the panel, 5 UNKNOWN imported
  // and matched), 33 of 33 variants matched, read blue while rows of all-UNKNOWN matched cards read green.
  it('is green for LIVE cards beside status-less ones when every variant of the row is matched', () => {
    const statuses = ['LIVE', 'LIVE', 'UNKNOWN', 'UNKNOWN', 'UNKNOWN', 'UNKNOWN', 'UNKNOWN']
    const state = productPlatformDisplayState(statuses, false, 33, 33)
    expect(state).toBe('active')
    expect(productPlatformDisplayLabel('Trendyol', statuses, 33, 33, state)).toBe('Trendyol: Ürün Yayında (33/33)')
    // The live counts: 8 on sale, 25 off sale for a stock of 0 only. A stock of 0 is no closure, so it stays green.
    expect(withProductPlatformSaleState('Trendyol', state, 'Trendyol: Ürün Yayında (33/33)', { matched: 33, variantCount: 33, onSale: 8, offSale: 25, offSaleStockZero: 25 }))
      .toEqual({ state: 'active', label: 'Trendyol: Ürün Yayında (33/33)' })
    expect(productPlatformDisplayState(['LIVE', 'LINKED', 'UNKNOWN', 'UNLINKED'], false, 12, 12)).toBe('active')
    // The matched count is the proof, not the UNKNOWN word: three variants short is partly live.
    const short = productPlatformDisplayState(statuses, false, 30, 33)
    expect(short).toBe('partial')
    expect(productPlatformDisplayLabel('Trendyol', statuses, 30, 33, short)).toBe('Trendyol: Kısmen Yayında (30/33)')
    // A refusal stays red, a send on its way stays processing, a lost or archived card keeps the row partly live.
    expect(productPlatformDisplayState(['LIVE', 'UNKNOWN', 'REJECTED'], false, 33, 33)).toBe('error')
    expect(productPlatformDisplayState(['LIVE', 'UNKNOWN', 'UPDATE_QUEUED'], false, 33, 33)).toBe('processing')
    expect(productPlatformDisplayState(['LIVE', 'UNKNOWN', 'NOT_FOUND'], false, 33, 33)).toBe('partial')
    expect(productPlatformDisplayState(['LIVE', 'UNKNOWN', 'ARCHIVED'], false, 33, 33)).toBe('partial')
    expect(productPlatformDisplayState(['ARCHIVED', 'UNKNOWN'], false, 33, 33)).toBe('closed')
    // Cards with no status of their own and every variant matched keep their word: linked, not live.
    expect(productPlatformDisplayState(['UNKNOWN', 'UNKNOWN', 'UNKNOWN'], false, 15, 15)).toBe('linked')
  })

  it('shows partial publication only when the marketplace reports live variants', () => {
    const state = productPlatformDisplayState(['LIVE', 'UNKNOWN'], false)

    expect(state).toBe('partial')
    expect(productPlatformDisplayLabel('Trendyol', ['LIVE', 'UNKNOWN'], 1, 2, state))
      .toBe('Trendyol: Kısmen Yayında (1/2)')
  })

  // Owner, 14 Nov 2026: MZ056, ten colour cards, one Trendyol rejected ("Hatalı Görsel Linki"), read blue.
  it('makes a model group red when any of its cards the marketplace refused, over live, linked and waiting ones', () => {
    const statuses = ['LIVE', 'LINKED', 'UNKNOWN', 'APPROVAL_PENDING', 'REJECTED']
    const state = productPlatformDisplayState(statuses, true, 54, 60)
    expect(state).toBe('error')
    expect(productPlatformDisplayLabel('Trendyol', statuses, 54, 60, state, 'Hatalı Görsel Linki')).toBe('Trendyol: Bazı Varyantlar Reddedildi · Hatalı Görsel Linki')
  })

  it('does not let a rejected sibling hide a confirmed live listing', () => {
    const statuses = ['LIVE', 'CREATE_REJECTED']
    const state = productPlatformDisplayState(statuses, false)

    expect(state).toBe('partial')
    expect(productPlatformDisplayLabel('Trendyol', statuses, 35, 70, state))
      .toBe('Trendyol: Kısmen Yayında (35/70)')
  })

  it('keeps a split-content product visibly partially live when only some variants are approved', () => {
    const state = productPlatformDisplayState(['PARTIAL_LIVE'], false)

    expect(state).toBe('partial')
    expect(productPlatformDisplayLabel('Trendyol', ['PARTIAL_LIVE'], 17, 35, state))
      .toBe('Trendyol: Kısmen Yayında (17/35)')
  })

  it('keeps unmatched variants neutral until publication is confirmed', () => {
    expect(productPlatformDisplayState(['UNLINKED'], false)).toBe('inactive')
    expect(productPlatformDisplayState(['BATCH_IN_PROGRESS'], false)).toBe('processing')
    expect(productPlatformDisplayState(['CREATE_REJECTED'], false)).toBe('error')
  })

  it('shows a platform where only some variants failed as partly working', () => {
    expect(productPlatformDisplayState(['LINKED', 'UPDATE_REJECTED'], false, 2)).toBe('partial')
    expect(productPlatformDisplayState(['UPDATE_REJECTED', 'CREATE_REJECTED'], false, 2)).toBe('error')
  })

  it('says Bulunamadı when every published card is gone from the marketplace', () => {
    const state = productPlatformDisplayState(['NOT_FOUND'], false, 0)

    expect(state).toBe('missing')
    expect(productPlatformDisplayLabel('Trendyol', ['NOT_FOUND'], 0, 3, state)).toBe('Trendyol: Pazaryerinde Bulunamadı')
    // A family card never sent there does not make a gone one partly live.
    expect(productPlatformDisplayState(['NOT_FOUND', 'UNLINKED'], false, 0)).toBe('missing')
  })

  it('shows a family with some cards gone and others live as partly live', () => {
    expect(productPlatformDisplayState(['NOT_FOUND', 'LIVE'], false, 3)).toBe('partial')
    expect(productPlatformDisplayState(['NOT_FOUND', 'LINKED'], false, 3)).toBe('partial')
    expect(productPlatformDisplayState(['NOT_FOUND', 'QUEUED'], false, 0)).toBe('processing')
  })
})

// Owner, 14 Nov 2026: "kaçı aktif kaçı pasifte": the mark's tooltip breaks the group's variants down by state.
describe('product platform mark breakdown', () => {
  const base = { variantCount: 0, matched: 0, missing: 0, onSale: 0, offSale: 0, offSaleStockZero: 0, rejected: 0, pending: 0 }

  it('lists MZ056 on Trendyol: 27 active, 6 rejected with the reason', () => {
    expect(productPlatformBreakdownTip('Trendyol', { ...base, variantCount: 33, matched: 27, onSale: 20, offSale: 7, offSaleStockZero: 7, rejected: 6 }, 'Hatalı Görsel Linki'))
      .toBe('Trendyol · 27/33 varyant aktif\n6 Reddedildi · Hatalı Görsel Linki')
  })

  it('names only the states that hold variants, keeps an unknown sale state unknown and counts the rest as Pasif', () => {
    expect(productPlatformBreakdownLines({ ...base, variantCount: 20, matched: 10, onSale: 4, offSale: 3, offSaleStockZero: 1, missing: 2, pending: 3 }))
      .toEqual(['5 Aktif', '3 Eşleşti · Satış Durumu Bilinmiyor', '2 Satışa Kapalı', '3 Onay Bekliyor', '2 Bulunamadı', '5 Pasif · Eşleşme Yok'])
    expect(productPlatformBreakdownTip('Hepsiburada', { ...base, variantCount: 6 })).toBe('Hepsiburada · 0/6 varyant aktif\n6 Pasif · Eşleşme Yok')
    expect(productPlatformBreakdownTip('N11', base)).toBeNull()
  })

  // Owner, 14 Nov 2026 ("burdaki durum yanlış"): n11 had not given a sale state for any matched variant, and the head
  // read "0/24 varyant aktif" as if none were. With any sale state unknown the head counts the matched variants.
  it('heads with the matched count while a sale state is unknown (n11 MZ059YNC, MZ050YNC)', () => {
    expect(productPlatformBreakdownTip('N11', { ...base, variantCount: 24, matched: 23 }))
      .toBe('N11 · 23/24 varyant eşleşti\n23 Eşleşti · Satış Durumu Bilinmiyor\n1 Pasif · Eşleşme Yok')
    expect(productPlatformBreakdownTip('N11', { ...base, variantCount: 24, matched: 24 }))
      .toBe('N11 · 24/24 varyant eşleşti\n24 Eşleşti · Satış Durumu Bilinmiyor')
    expect(productPlatformBreakdownTip('N11', { ...base, variantCount: 24, matched: 24, onSale: 20 }))
      .toBe('N11 · 24/24 varyant eşleşti\n20 Aktif\n4 Eşleşti · Satış Durumu Bilinmiyor')
    expect(productPlatformBreakdownTip('N11', { ...base, variantCount: 24, matched: 24, onSale: 24 })).toBe('N11 · 24/24 varyant aktif')
  })
})

// Owner, 15 Nov 2026 (MZ056 on Trendyol, green dot): 6 refused variants sent again and the other cards being updated.
// Owner, 15 Dec 2026: "yayında ve eşleşmişse yeşil olmalıydı", "mavi, onay bekleyen var demek içinde".
describe('product platform mark colour', () => {
  it.each([
    ['active', false, 33, 33, 'on'],
    ['active', true, 33, 33, 'busy'],
    ['linked', false, 33, 33, 'on'],
    ['linked', false, 30, 33, 'part'],
    ['linked', true, 30, 33, 'busy'],
    ['partial', false, 30, 33, 'part'],
    ['partial', true, 30, 33, 'busy'],
    ['processing', false, 30, 33, 'busy'],
    ['processing', true, 30, 33, 'busy'],
    ['closed', false, 33, 33, 'off'],
    ['closed', true, 33, 33, 'off'],
    ['error', true, 30, 33, 'err'],
    ['missing', true, 0, 33, 'err'],
    ['blocked', true, 33, 33, 'err'],
    ['inactive', false, 0, 33, 'none']
  ] as const)('%s, waiting %s, %i/%i is %s', (state, waiting, matched, total, tone) => {
    expect(productPlatformMarkTone(state, waiting, matched, total)).toBe(tone)
  })

  it('waits only for an in-progress or half-approved card or variants counted as waiting for approval', () => {
    expect(productPlatformWaits(['LIVE', 'UNKNOWN', 'LINKED', 'NOT_FOUND', 'ARCHIVED', 'UPDATE_REJECTED'])).toBe(false)
    expect(productPlatformWaits(['LIVE'], 3)).toBe(true)
    expect(productPlatformWaits(['LIVE', 'APPROVAL_PARTIAL_PENDING'])).toBe(true)
    expect(productPlatformWaits(['LIVE', 'APPROVAL_PENDING'])).toBe(true)
    expect(productPlatformWaits(['LIVE', 'UPDATE_QUEUED'])).toBe(true)
  })

  it('names the wait in the label of a partly live row, and keeps a plain partly live one yellow in words too', () => {
    // Pazarama MZ054YNC: 12 of 24 approved, the rest waiting: blue.
    const half = productPlatformDisplayState(['APPROVAL_PARTIAL_PENDING'], false, 12, 24)
    expect(productPlatformMarkTone(half, productPlatformWaits(['APPROVAL_PARTIAL_PENDING']), 12, 24)).toBe('busy')
    // Variants counted as waiting beside live cards.
    expect(productPlatformDisplayLabel('Trendyol', ['LIVE'], 27, 33, 'partial', null, 6)).toBe('Trendyol: Kısmen Yayında · Onay Bekliyor (27/33)')
    expect(productPlatformDisplayLabel('Trendyol', ['LIVE', 'APPROVAL_PENDING'], 27, 33, 'processing')).toBe('Trendyol: Kısmen Yayında · Onay Bekliyor (27/33)')
    // An update on its way is not an approval wait; a card only waiting keeps its own words.
    expect(productPlatformDisplayLabel('Trendyol', ['LIVE', 'UPDATE_QUEUED'], 33, 33, 'processing')).toBe('Trendyol: Yayın Durumu Güncelleniyor')
    expect(productPlatformDisplayLabel('Trendyol', ['APPROVAL_PENDING'], 0, 33, 'processing')).toBe('Trendyol: Onay Bekliyor')
    // Nothing on its way: three variants not there is yellow, with no wait in the words.
    const plain = productPlatformDisplayState(['LIVE', 'UNKNOWN'], false, 30, 33)
    expect(productPlatformMarkTone(plain, productPlatformWaits(['LIVE', 'UNKNOWN']), 30, 33)).toBe('part')
    expect(productPlatformDisplayLabel('Trendyol', ['LIVE', 'UNKNOWN'], 30, 33, plain)).toBe('Trendyol: Kısmen Yayında (30/33)')
    // Some variants closed to sale for another reason than stock: partly on sale, yellow.
    const sale = withProductPlatformSaleState('Trendyol', 'active', 'Trendyol: Ürün Yayında (33/33)', { matched: 33, variantCount: 33, onSale: 30, offSale: 3, offSaleStockZero: 0 })
    expect(sale.label).toBe('Trendyol: Kısmen Satışta · 3/33 Varyant Satışa Kapalı')
    expect(productPlatformMarkTone(sale.state, false, 33, 33)).toBe('part')
  })
})

describe('product platform mark hover card', () => {
  it('names the state on its first line, then the breakdown', () => {
    const counts = { variantCount: 33, matched: 30, missing: 0, onSale: 8, offSale: 22, offSaleStockZero: 22, rejected: 0, pending: 0 }
    const tip = productPlatformMarkTip('Trendyol: Kısmen Yayında (30/33)', productPlatformBreakdownTip('Trendyol', counts))
    expect(tip.split('\n')).toEqual(['Trendyol: Kısmen Yayında (30/33)', 'Trendyol · 30/33 varyant aktif', '3 Pasif · Eşleşme Yok'])
    expect(productPlatformMarkTip('N11: Ürün Eşleşmesi Bulunamadı', null)).toBe('N11: Ürün Eşleşmesi Bulunamadı')
  })
})

describe('product platform mark while an update is on its way', () => {
  const base = { variantCount: 0, matched: 0, missing: 0, onSale: 0, offSale: 0, offSaleStockZero: 0, rejected: 0, pending: 0 }

  it('names the refused variants sent again and the live ones being updated, never as refused', () => {
    expect(productPlatformBreakdownTip('Trendyol', { ...base, variantCount: 33, matched: 27, onSale: 27, resubmitted: 6, updating: 24 }))
      .toBe('Trendyol · 27/33 varyant aktif\n24 Yayında · Güncelleniyor\n6 Onaya Gönderildi (Yeniden)')
    expect(productPlatformBreakdownTip('Trendyol', { ...base, variantCount: 33, matched: 21, onSale: 21, pending: 12, updating: 18 }))
      .toBe('Trendyol · 21/33 varyant aktif\n18 Yayında · Güncelleniyor\n12 Onay Bekliyor')
  })

  it('reads every UPDATE_* phase the update job writes as on its way', () => {
    for (const status of ['UPDATE_QUEUED', 'UPDATE_UNAPPROVED_SUBMITTED', 'UPDATE_CONTENT_SUBMITTED', 'UPDATE_VARIANTS_SUBMITTED', 'UPDATE_DELIVERY_SUBMITTED', 'UPDATE_IN_PROGRESS'])
      expect(isProductUpdateInFlight(status)).toBe(true)
    expect(isProductUpdateInFlight('LIVE')).toBe(false)
    expect(isProductUpdateInFlight('UPDATE_REJECTED')).toBe(false)
    expect(productPlatformDisplayState(['LIVE', 'UPDATE_DELIVERY_SUBMITTED'], false, 27, 33)).toBe('processing')
  })

  it('is green only with every variant live and nothing on its way; red while one is still refused', () => {
    expect(withProductPlatformWork('active', { rejected: 0, resubmitted: 0, updating: 0 })).toBe('active')
    expect(withProductPlatformWork('active', { rejected: 0, resubmitted: 0, updating: 3 })).toBe('processing')
    expect(withProductPlatformWork('partial', { rejected: 0, resubmitted: 6, updating: 0 })).toBe('processing')
    expect(withProductPlatformWork('processing', { rejected: 6, resubmitted: 0, updating: 24 })).toBe('error')
    expect(withProductPlatformWork('missing', { rejected: 0, resubmitted: 0, updating: 3 })).toBe('missing')
    expect(withProductPlatformWork('partial', { rejected: 0, review: 6 })).toBe('error')
  })

  // Live 15 Nov 2026: Trendyol's approval check of MZ056 Mürdüm found another product id (MANUAL_REVIEW).
  it('counts variants waiting for a person apart, never as active', () => {
    expect(productPlatformBreakdownTip('Trendyol', { ...base, variantCount: 33, matched: 27, onSale: 27, review: 6 }))
      .toBe('Trendyol · 27/33 varyant aktif\n6 İncelemede · Sonuç Kesinleşmedi')
  })
})
