import { describe, expect, it } from 'vitest'
import { productSaveFeedback } from '../product-publication-submit'
import { familyUpdatePlan, familyUpdatePlanWithLinks, familyUpdateReach, updatesFamilyFromOneCard } from './family-update-plan'

const TRENDYOL = 'conn-ty'
const linked = { platform: 'Trendyol', platformCode: 'TRENDYOL', connectionId: TRENDYOL, isLinked: true, isMatched: true, isMissing: false }
// One colour card of three sizes, on Trendyol or not.
const card = (productId: string, colour: string, onTrendyol: boolean) => ['S', 'M', 'L'].map(size => ({
  productId,
  sku: `${productId}-${size}`,
  optionSignature: `Renk: ${colour} | Beden: ${size}`,
  options: null,
  platformStatuses: onTrendyol ? [linked] : []
}))

// RYP003T, live 7 Nov 2026: 7 colour cards of 3 variants each, the editor opened on one of them.
const colours = [['p1', 'Bej'], ['p2', 'Ekru'], ['p3', 'Gri'], ['p4', 'Haki'], ['p5', 'Lacivert'], ['p6', 'Siyah'], ['p7', 'Vizon']] as const

describe('familyUpdatePlan', () => {
  it('sends the product information for every colour card on the marketplace, not only the opened one', () => {
    const variants = colours.flatMap(([id, colour]) => card(id, colour, true))
    const plan = familyUpdatePlan({ openedProductId: 'p7', familyProductIds: colours.map(([id]) => id).filter(id => id !== 'p7'), variants, connectionId: TRENDYOL, platformCode: 'TRENDYOL' })

    expect(plan.send.map(item => item.productId)).toEqual(['p1', 'p2', 'p3', 'p4', 'p5', 'p6', 'p7'])
    expect(plan.send.reduce((sum, item) => sum + item.variants, 0)).toBe(21)
    expect(plan.absent).toEqual([])
    expect(familyUpdateReach(plan)).toBe('7 rengin tamamı (21 varyant) güncellenir.')
  })

  it('names the colours the marketplace does not hold instead of skipping them silently', () => {
    const variants = colours.flatMap(([id, colour]) => card(id, colour, id !== 'p1' && id !== 'p6'))
    const plan = familyUpdatePlan({ openedProductId: 'p7', familyProductIds: ['p1', 'p2', 'p3', 'p4', 'p5', 'p6'], variants, connectionId: TRENDYOL, platformCode: 'TRENDYOL' })

    expect(plan.send).toHaveLength(5)
    expect(plan.absent.map(item => item.colour)).toEqual(['Bej', 'Siyah'])
    expect(familyUpdateReach(plan)).toBe('7 renkten 5 renk (15 varyant) güncellenir; bu mağazada olmayan 2 renk gönderilmez: Bej, Siyah.')
  })

  it('does not read a missing variant (NOT_FOUND) as present', () => {
    const variants = [...card('a', 'Bej', true), ...card('b', 'Gri', false).map(variant => ({ ...variant, platformStatuses: [{ ...linked, isMatched: false, isMissing: true }] }))]
    const plan = familyUpdatePlan({ openedProductId: 'a', familyProductIds: ['b'], variants, connectionId: TRENDYOL, platformCode: 'TRENDYOL' })
    expect(plan.absent.map(item => item.productId)).toEqual(['b'])
  })

  // Owner, 15 Nov 2026 (MZ056): the Kahverengi/Mürdüm card Trendyol rejected ("Hatalı Görsel Linki") sits on its
  // unapproved list; the update must reach it there (unapproved-bulk-update), not call it "bu mağazada yok".
  it('sends a card Trendyol still reviews or refused: it is on the unapproved list, not absent', () => {
    const held = (status: string) => ({ ...linked, isMatched: false, listingStatus: status, rejectionReason: status === 'REJECTED' ? 'Hatalı Görsel Linki' : null })
    const variants = [
      ...card('live', 'Bej', true),
      ...card('rejected', 'Kahverengi', false).map(variant => ({ ...variant, platformStatuses: [held('REJECTED')] })),
      ...card('waiting', 'Mürdüm', false).map(variant => ({ ...variant, platformStatuses: [held('APPROVAL_PENDING')] }))
    ]
    const plan = familyUpdatePlan({ openedProductId: 'rejected', familyProductIds: ['live', 'waiting'], variants, connectionId: TRENDYOL, platformCode: 'TRENDYOL' })
    expect(plan.send.map(item => item.productId).sort()).toEqual(['live', 'rejected', 'waiting'])
    expect(plan.absent).toEqual([])
    expect(familyUpdateReach(plan)).toBe('3 rengin tamamı (9 varyant) güncellenir.')
    // Only Trendyol keeps a refused product to update; elsewhere a refused send is not on the store.
    const elsewhere = familyUpdatePlan({
      openedProductId: 'live',
      familyProductIds: ['rejected'],
      variants: variants.filter(variant => variant.productId !== 'waiting').map(variant => ({ ...variant, platformStatuses: variant.platformStatuses.map(status => ({ ...status, platformCode: 'N11' })) })),
      connectionId: TRENDYOL,
      platformCode: 'N11'
    })
    expect(elsewhere.absent.map(item => item.productId)).toEqual(['rejected'])
  })

  it('keeps a product without a family as it was: the opened card goes and the server answers for it', () => {
    const plan = familyUpdatePlan({ openedProductId: 'solo', familyProductIds: [], variants: card('solo', 'Bej', false), connectionId: TRENDYOL, platformCode: 'TRENDYOL' })
    expect(plan.send.map(item => item.productId)).toEqual(['solo'])
    expect(plan.absent).toEqual([])
    expect(familyUpdateReach(plan)).toBe('')
  })

  // Owner, 1 Dec 2026 (RYP003T): a new size on every colour, not on Hepsiburada yet. The colours still go; the window
  // says which variants stay out, as the server leaves them out of each card's update.
  it('counts the Hepsiburada variants with no HB code link as not sent, without holding their colour back', () => {
    const HB = 'conn-hb'
    const onHb = { platform: 'Hepsiburada', platformCode: 'HEPSIBURADA', connectionId: HB, isLinked: true, isMatched: true, isMissing: false }
    const notOnHb = { ...onHb, isLinked: false, isMatched: false }
    const variants = colours.flatMap(([id, colour]) => [
      ...card(id, colour, true).map(variant => ({ ...variant, platformStatuses: [onHb] })),
      { productId: id, sku: `${id}-2XL`, optionSignature: `Renk: ${colour} | Beden: 2XL`, options: null, platformStatuses: [notOnHb] }
    ])
    const plan = familyUpdatePlan({ openedProductId: 'p1', familyProductIds: colours.map(([id]) => id).filter(id => id !== 'p1'), variants, connectionId: HB, platformCode: 'HEPSIBURADA' })
    expect(plan.send).toHaveLength(7)
    expect(plan.send[0]).toEqual({ productId: 'p1', colour: 'Bej', variants: 4, notListed: 1 })
    expect(familyUpdateReach(plan)).toBe("7 rengin tamamı (21 varyant) güncellenir; 7 varyant Hepsiburada'da henüz ürün olarak yok (HB kodu bağlantısı yok), gönderilmez.")
    // Elsewhere the links say nothing of the kind.
    expect(familyUpdatePlan({ openedProductId: 'p1', familyProductIds: [], variants: card('p1', 'Bej', false), connectionId: TRENDYOL, platformCode: 'TRENDYOL' }).send[0].notListed).toBeUndefined()
  })

  it('sends one update on Shopify and PTT AVM, whose single product carries the whole family', () => {
    expect(updatesFamilyFromOneCard('shopify')).toBe(true)
    expect(updatesFamilyFromOneCard('PTTAVM')).toBe(true)
    expect(updatesFamilyFromOneCard('TRENDYOL')).toBe(false)
    expect(updatesFamilyFromOneCard('N11')).toBe(false)
    const variants = colours.flatMap(([id, colour]) => card(id, colour, false))
    const plan = familyUpdatePlan({ openedProductId: 'p3', familyProductIds: ['p1', 'p2', 'p4', 'p5', 'p6', 'p7'], variants, connectionId: 'conn-ptt', platformCode: 'PTTAVM' })
    expect(plan.send).toEqual([{ productId: 'p3', colour: 'Gri', variants: 21 }])
    expect(plan.absent).toEqual([])
  })
})

describe('the update result of a model family', () => {
  const save = (updates: Parameters<typeof productSaveFeedback>[
    0
  ][
    'updates'
  ]) => productSaveFeedback({
    created: false,
    productChanged: false,
    savedParts: [],
    versionRetried: false,
    saveWarnings: [],
    publishRequested: false,
    publications: [],
    publicationErrors: [],
    updates
  })

  it('counts every colour and variant that went', () => {
    const feedback = save([{ platformName: 'Trendyol', queued: { productInformation: true, priceInventory: false }, family: { cards: 7, queuedCards: 7, queuedVariants: 21, absent: [], failures: new Map() } }])
    expect(feedback.title).toBe('Aktarım Başladı')
    expect(feedback.lines).toEqual(['Trendyol: ürün bilgisi (7 rengin tamamı, 21 varyant) gönderiliyor.'])
  })

  it('names the colours not on the marketplace and the refused ones, and stays on screen', () => {
    const feedback = save([
      { platformName: 'Trendyol', queued: { productInformation: true, priceInventory: false }, family: { cards: 7, queuedCards: 4, queuedVariants: 12, absent: ['Bej', 'Siyah'], failures: new Map([['Ürün güncellenemedi.', ['Vizon']]]) } }
    ])
    expect(feedback).toMatchObject({ title: 'Aktarım Kısmen Başladı', kind: 'warning', persistent: true })
    expect(feedback.lines).toEqual([
      'Trendyol: ürün bilgisi (7 renkten 4 renk, 12 varyant) gönderiliyor.',
      'Trendyol: 2 renk bu mağazada yok (Bej, Siyah); bu renkler güncellenmedi. Önce Yayınla ile gönderilmeleri gerekir.',
      'Trendyol: gönderilmedi — Ürün güncellenemedi. (Vizon)'
    ])
  })

  it('names the variants the server left out of the queued cards and does not call it a full success', () => {
    const message = "Hepsiburada'da henüz ürün olarak yok (HB kodu bağlantısı yok); bu güncellemeye alınmadı. Önce Yayınla ile Hepsiburada'ya gönderin."
    const skippedVariants = [
      { sku: 'SKU-04', options: 'Lacivert / 2XL', code: 'HEPSIBURADA_VARIANT_NOT_LISTED', message },
      { sku: 'SKU-08', options: 'Siyah / 2XL', code: 'HEPSIBURADA_VARIANT_NOT_LISTED', message },
      { sku: 'SKU-11', options: null, code: 'HEPSIBURADA_VARIANT_NOT_LISTED', message }
    ]
    const feedback = save([{ platformName: 'Hepsiburada', queued: { productInformation: true, priceInventory: false }, family: { cards: 7, queuedCards: 7, queuedVariants: 18, absent: [], failures: new Map() }, skippedVariants }])
    expect(feedback).toMatchObject({ title: 'Aktarım Kısmen Başladı', kind: 'warning', persistent: true, record: true })
    expect(feedback.lines).toEqual([
      'Hepsiburada: ürün bilgisi (7 rengin tamamı, 18 varyant) gönderiliyor.',
      `Hepsiburada: 3 varyant güncellenmedi (Lacivert / 2XL, Siyah / 2XL, SKU-11) — ${message}`
    ])
  })

  it('says nothing was started when no colour of the family is on the marketplace', () => {
    const feedback = save([{ platformName: 'Hepsiburada', queued: { productInformation: false, priceInventory: false }, family: { cards: 2, queuedCards: 0, queuedVariants: 0, absent: ['Bej', 'Gri'], failures: new Map() } }])
    expect(feedback.title).toBe('Aktarım Başlatılamadı')
    expect(feedback.lines).toEqual(['Hepsiburada: 2 renk bu mağazada yok (Bej, Gri); bu renkler güncellenmedi. Önce Yayınla ile gönderilmeleri gerekir.'])
  })
})

// Independent review K4: Gönder (editor-marketplace-sends.ts) and the summary above it (use-editor-view.ts) both plan by
// familyUpdatePlanWithLinks: the latest link rows laid over the family's variants by stock code.
describe('familyUpdatePlanWithLinks', () => {
  it('takes a card the latest link rows put on the marketplace, as Gönder does, and leaves one they take off', () => {
    const variants = [...card('p1', 'Bej', false), ...card('p2', 'Ekru', true)]
    const linkRowsBySku = new Map<string, { platformStatuses: (typeof linked)[] }>()
    for (const row of card('p1', 'Bej', true)) linkRowsBySku.set(row.sku.toLocaleUpperCase('tr-TR'), { platformStatuses: row.platformStatuses })
    for (const row of card('p2', 'Ekru', false)) linkRowsBySku.set(row.sku.toLocaleUpperCase('tr-TR'), { platformStatuses: [{ ...linked, isLinked: false, isMatched: false }] })
    const input = { openedProductId: 'p1', familyProductIds: ['p2'], variants, connectionId: TRENDYOL, platformCode: 'TRENDYOL' }
    expect(familyUpdatePlanWithLinks({ ...input, linkRowsBySku }).send.map(item => item.productId)).toEqual(['p1'])
    expect(familyUpdatePlanWithLinks(input).send.map(item => item.productId)).toEqual(familyUpdatePlan(input).send.map(item => item.productId))
  })
})
