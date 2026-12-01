export function productPublicationTargets(isPanelOnlySave: boolean, connectionIds: readonly string[]) {
  return isPanelOnlySave ? [] : [...connectionIds]
}

// Shopify, N11, Pazarama (one groupCode) and PttAVM (one product under the parent barcode) hold a model family's colour
// cards in one marketplace product; Trendyol and Hepsiburada list every card as its own product.
const oneProductPerFamilyPlatforms = new Set(['SHOPIFY', 'N11', 'PAZARAMA', 'PTTAVM'])

export function holdsFamilyAsOneProduct(platformCode: string | null | undefined) {
  return oneProductPerFamilyPlatforms.has(platformCode?.trim().toUpperCase() ?? '')
}

// What Yayınla did on one marketplace for the colour cards of the family. Live 2026-10-28: Shopify refused all 8 cards
// of MZ054YNC and the only trace was one line in a passing toast that said "Ürün güncellendi."; every outcome now names
// its marketplace and says what was queued, what was left as it was (and why) and what was refused.
export type MarketplacePublishOutcome = {
  platformName: string
  platformCode: string
  /** Colour cards of the family Yayınla looked at (1 for a product without a family). */
  familyCards: number
  enqueuedCards: number
  /** Variants the queued jobs carry (a card already on the marketplace sends only its variants not there yet). */
  enqueuedVariants: number
  /** Queued cards that were already on the marketplace and sent only their missing variants. */
  addedToListingCards?: number
  /** Those cards' variants already there (left as they were) and the variants they sent, by colour group. */
  liveVariants?: number
  groups?: readonly PublishGroup[]
  /** Variants the server left out of those sends, each with its reason (the others went). */
  skippedVariants?: readonly PublicationSkippedVariant[]
  skipped: { live: number; running: number; matched: number }
  /** Where the opened card stands among the family's cards (0 when left out). */
  openedCard?: number
  /** Refusal message → the cards (their places in the family's colour order) it stopped. */
  failures: ReadonlyMap<string, readonly number[]>
}

/** A colour group of variants Yayınla added to a card already there (publish-card-variants.ts PublishVariantGroup). */
export type PublishGroup = { kind: 'existing-colour' | 'new-colour'; colour: string | null; variants: number; skus: readonly string[] }
export type PublicationSkippedVariant = { sku: string; code: string; message: string }
/** The publication job the API queued, with the variants it left out of a card already on the marketplace. */
export type PublicationAccepted = ApiAnswer<'postProductsByIdPublicationJobs'>

// What "Güncelle" queued on one marketplace for a product already there.
export type MarketplaceUpdateOutcome = {
  platformName: string
  queued: { productInformation: boolean; priceInventory: boolean }
  /** How the product information that went is named ("görseller" when only the pictures were picked); "ürün bilgisi" when missing. */
  productInformationLabel?: string
  /** The price/stock parts the pick sent; both when missing. */
  priceInventoryParts?: { price: boolean; stock: boolean }
  error?: string
  /** A model family's product information update (family-update-plan.ts): every colour card on the marketplace gets
   *  its own job; a card not there is named, never skipped silently. */
  family?: MarketplaceFamilyUpdate
  /** Variants the server left out of the queued cards' updates (a Hepsiburada size not on Hepsiburada yet); the
   *  card's other variants went. */
  skippedVariants?: readonly ProductUpdateSkippedVariant[]
  /** The price/stock parts the server found already up to date (NO_EXTERNAL_CHANGES): nothing to send, not a failure. */
  priceInventoryUnchanged?: { price: boolean; stock: boolean }
}

/** The server's "nothing new to send" answer for a price/stock send (live 30 Nov–1 Dec 2026: shown as a red failure). */
export function isNoExternalChanges(reason: unknown) {
  return typeof reason === 'object' && reason !== null && (reason as { code?: unknown }).code === 'NO_EXTERNAL_CHANGES'
}

/** A variant "Platformlarda Güncelle" left out of its card's update (ProductUpdateSkippedVariant on the server). */
export type ProductUpdateSkippedVariant = { sku: string; options?: string | null; code: string; message: string }

const skippedNamesShown = 12

/** One line per reason: how many variants were left out, which ones (their options, else the stock code) and why. */
export function updateSkippedVariantLines(name: string, skipped: readonly ProductUpdateSkippedVariant[]) {
  const byMessage = new Map<string, string[]>()
  for (const item of skipped) {
    const message = item.message.replace(/\s+$/u, '')
    const label = item.options?.trim() || item.sku.trim()
    const labels = byMessage.get(message) ?? []
    if (!labels.includes(label)) labels.push(label)
    byMessage.set(message, labels)
  }
  return [...byMessage].map(([message, labels]) => {
    const shown = labels.slice(0, skippedNamesShown).join(', ')
    const more = labels.length > skippedNamesShown ? ` ve ${labels.length - skippedNamesShown} varyant daha` : ''
    return `${name}: ${labels.length} varyant güncellenmedi (${shown}${more}) — ${message}`
  })
}

export type MarketplaceFamilyUpdate = {
  /** Colour cards of the family. */
  cards: number
  queuedCards: number
  queuedVariants: number
  /** Colours with no variant on this marketplace: not sent. */
  absent: readonly string[]
  /** Refusal message → the colours it stopped. */
  failures: ReadonlyMap<string, readonly string[]>
}

export type ProductSaveOutcome = {
  /** A new product was created (not an edit). */
  created: boolean
  /** The edit form held changes, so the product itself was written. */
  productChanged: boolean
  /** Other things the save wrote: "görseller", "stok", "kanal fiyatları", "diğer renklerin görsel sırası". */
  savedParts: readonly string[]
  versionRetried: boolean
  /** Problems of the save itself (stock refused), each a whole sentence. */
  saveWarnings: readonly string[]
  /** Yayınla was pressed (not Kaydet), with no marketplace selected when the list below is empty. */
  publishRequested: boolean
  publications: readonly MarketplacePublishOutcome[]
  /** Marketplaces whose whole publication step failed before any card (name and message). */
  publicationErrors: readonly { platformName: string; message: string }[]
  /** Marketplaces the user chose whose card showed a required gap, so they were not sent (chosenGapSkipped). A card the
   * user did not choose is left out: a Trendyol-only publish speaks of Trendyol only (owner, 6 Nov 2026). */
  gapSkipped?: readonly { platformName: string; requiredGaps: number }[]
  updates?: readonly MarketplaceUpdateOutcome[]
  /** Marketplaces chosen for this press whose price could not be written, so nothing was sent there (A-6). */
  priceRefused?: readonly string[]
}

export type ProductSaveFeedback = {
  title: string
  lines: string[]
  kind: 'success' | 'error' | 'info' | 'warning'
  persistent: boolean
  durationMs?: number
  /** A finished result the notification history keeps although it stays on screen (D-8). */
  record?: boolean
}

const cardCount = (count: number) => `${count} renk kartı`

// A refusal of the opened card alone needs no note; another card is named by its place in the colour order.
function cardsNote(indexes: readonly number[], openedCard = 0) {
  if (indexes.length > 1) return ` (${indexes.length} renk kartında)`
  return indexes.length === 1 && indexes[0] !== openedCard ? ` (${indexes[0] + 1}. renk kartı)` : ''
}

// Our own pre-check refuses a card whose value has no verified mapping ("'Web Color: İndigo' için doğrulanmış Trendyol
// değer eşlemesi yok. Eşleştirmeler › …"): that is not a marketplace rejection, and ten colours of it are one problem,
// said once with the values (owner, 14 Nov 2026).
const missingMapping = /^'([^']+)' için doğrulanmış .+? değer eşlemesi yok./u
export const mappingFixHint = "Eşleştirmeler › Kategori Eşleme › Kategori Özellikleri'nden eşleyin."

/** The refusal lines of one marketplace: identical mapping gaps joined per attribute, other refusals one line each. */
export function refusalLines(name: string, refusals: ReadonlyArray<{ message: string; cards: readonly string[]; note: string }>) {
  const lines: string[] = []
  const gaps = new Map<string, { values: string[]; cards: Set<string> }>()
  for (const refusal of refusals) {
    const label = missingMapping.exec(refusal.message.trim())?.[1]
    if (!label) { lines.push(`${name}: gönderilmedi — ${refusal.message.replace(/\s+$/u, '')}${refusal.note}`); continue }
    const at = label.indexOf(': ')
    const attribute = at > 0 ? label.slice(0, at) : label
    const value = at > 0 ? label.slice(at + 2) : ''
    const gap = gaps.get(attribute) ?? { values: [], cards: new Set<string>() }
    if (value && !gap.values.includes(value)) gap.values.push(value)
    refusal.cards.forEach(card => gap.cards.add(card))
    gaps.set(attribute, gap)
  }
  for (const [attribute, gap] of gaps) {
    const count = gap.cards.size
    lines.push(`${name}: ${count > 1 ? `${count} renk` : count === 1 ? '1 renk' : 'Renk'} gönderilmedi: ${attribute} eşlemesi eksik${gap.values.length ? ` — ${gap.values.join(', ')}` : ''}.`)
  }
  if (gaps.size) lines.push(mappingFixHint)
  return lines
}

function skippedPhrase(outcome: MarketplacePublishOutcome) {
  const single = outcome.familyCards <= 1
  const parts: string[] = []
  const { live, running, matched } = outcome.skipped
  if (live) parts.push(single ? 'zaten yayında' : `${cardCount(live)} zaten yayında`)
  if (matched) parts.push(single ? 'pazaryerinde zaten eşleşmiş' : `${cardCount(matched)} pazaryerinde zaten eşleşmiş`)
  if (running) parts.push(single ? 'yayın işi zaten sürüyor' : `${cardCount(running)} için yayın işi zaten sürüyor`)
  return parts.length ? `${parts.join(', ')}, atlandı` : ''
}

// Each group of an adding send says what happens to it (owner, 11.11.2026): new sizes join their colour, a new colour
// opens its own card (Trendyol, Hepsiburada) or joins the one product (Shopify, n11, Pazarama, PttAVM); the variants
// already there are counted, and a variant the server left out is not counted as sent.
function groupsPhrase(outcome: MarketplacePublishOutcome, platformHoldsFamily: boolean) {
  const left = new Set((outcome.skippedVariants ?? []).map(item => item.sku.trim().toLocaleUpperCase('tr-TR')))
  const merged = new Map<string, { kind: PublishGroup['kind']; colour: string | null; variants: number }>()
  for (const group of outcome.groups ?? []) {
    const key = `${group.kind}:${group.colour?.toLocaleLowerCase('tr-TR') ?? ''}`
    const sent = group.variants - group.skus.filter(sku => left.has(sku.trim().toLocaleUpperCase('tr-TR'))).length
    if (sent <= 0) continue
    const current = merged.get(key) ?? { kind: group.kind, colour: group.colour, variants: 0 }
    current.variants += sent
    merged.set(key, current)
  }
  const parts = [...merged.values()].map(group => {
    const count = `${group.variants} varyant`
    if (group.kind === 'new-colour') return platformHoldsFamily ? `${group.colour} ürüne yeni renk olarak ekleniyor (${count})` : `${group.colour} yeni kart olarak açılıyor (${count})`
    return group.colour ? `${group.colour} kartına ${count} ekleniyor` : `eksik ${count} gönderiliyor`
  })
  if (outcome.liveVariants) parts.push(`${outcome.liveVariants} varyant zaten yayında`)
  return parts.join('; ')
}

function enqueuedPhrase(outcome: MarketplacePublishOutcome, platformHoldsFamily: boolean) {
  const variants = `${outcome.enqueuedVariants} varyant`
  if (outcome.enqueuedCards > 0 && outcome.addedToListingCards === outcome.enqueuedCards && outcome.groups?.length) {
    const phrase = groupsPhrase(outcome, platformHoldsFamily)
    if (phrase) return phrase
  }
  // Cards already there sent only what they lacked: said so, so the count is not read as the whole card.
  if (outcome.enqueuedCards > 0 && outcome.addedToListingCards === outcome.enqueuedCards) {
    return outcome.familyCards <= 1
      ? `eksik ${variants} gönderiliyor`
      : `${cardCount(outcome.enqueuedCards)} için eksik ${variants} gönderiliyor`
  }
  if (outcome.familyCards <= 1) return `ürün (${variants}) gönderiliyor`
  if (platformHoldsFamily && outcome.enqueuedCards === outcome.familyCards) {
    return `model ailesi (${outcome.enqueuedCards} renk, ${variants}) tek ürün olarak gönderiliyor`
  }
  return `${cardCount(outcome.enqueuedCards)} (${variants}) gönderiliyor`
}

/** The lines one marketplace contributes: what was queued and skipped, then each refusal with the cards it stopped. */
export function marketplacePublishLines(outcome: MarketplacePublishOutcome) {
  const name = outcome.platformName
  const lines: string[] = []
  const skipped = skippedPhrase(outcome)
  if (outcome.enqueuedCards > 0) {
    lines.push(`${name}: ${enqueuedPhrase(outcome, holdsFamilyAsOneProduct(outcome.platformCode))}${skipped ? `; ${skipped}` : ''}.`)
  } else if (skipped) {
    lines.push(`${name}: ${skipped}; yeni gönderim yapılmadı.`)
  }
  const skippedVariants = outcome.skippedVariants ?? []
  if (skippedVariants.length) {
    lines.push(`${name}: ${skippedVariants.length} varyant gönderilmedi — ${skippedVariants.map(item => `${item.sku}: ${item.message.replace(/\s+$/u, '')}`).join(' ')}`)
  }
  lines.push(...refusalLines(name, [...outcome.failures].map(([message, indexes]) => ({ message, cards: indexes.map(String), note: cardsNote(indexes, outcome.openedCard) }))))
  if (!lines.length) lines.push(`${name}: gönderilecek renk kartı bulunamadı.`)
  return lines
}

// "ürün bilgisi" of a model family names how many colours and variants it went for (owner, 7 Nov 2026: RYP003T said
// "3 varyant gönderildi" of a 21-variant family with no word on the other 6 colours).
function productInformationText(family: MarketplaceFamilyUpdate | undefined, label = 'ürün bilgisi') {
  if (!family || family.cards <= 1) return label
  const colours = family.queuedCards === family.cards ? `${family.cards} rengin tamamı` : `${family.cards} renkten ${family.queuedCards} renk`
  return `${label} (${colours}, ${family.queuedVariants} varyant)`
}

// Part of the pick did not go: a colour refused or absent, or variants the server left out of a queued card.
function familyUpdateFailed(outcome: MarketplaceUpdateOutcome) {
  return Boolean(outcome.family && (outcome.family.failures.size > 0 || outcome.family.absent.length > 0)) || Boolean(outcome.skippedVariants?.length)
}

function marketplaceUpdateLines(outcome: MarketplaceUpdateOutcome) {
  const name = outcome.platformName
  const parts = outcome.priceInventoryParts
  const priceInventory = !parts || parts.price && parts.stock ? 'fiyat-stok' : parts.price ? 'fiyat' : 'stok'
  const queued = [outcome.queued.productInformation && productInformationText(outcome.family, outcome.productInformationLabel), outcome.queued.priceInventory && priceInventory].filter(Boolean).join(' ve ')
  const queuedText = queued ? `${queued} gönderiliyor` : ''
  const lines: string[] = []
  const unchanged = outcome.priceInventoryUnchanged
  const unchangedText = unchanged ? `${unchanged.price && unchanged.stock ? 'fiyat ve stok' : unchanged.price ? 'fiyat' : 'stok'} zaten güncel, gönderilecek değişiklik yok` : ''
  if (!outcome.error) {
    if (queuedText) lines.push(`${name}: ${queuedText}${unchangedText ? `; ${unchangedText}` : ''}.`)
    else if (unchangedText) lines.push(`${name}: ${unchangedText}.`)
    else if (!familyUpdateFailed(outcome)) lines.push(`${name}: seçilen bilgilerden bu platforma gidecek olan yok; iş açılmadı.`)
  } else {
    lines.push(`${name}: ${queuedText ? `${queuedText}; ardından ` : ''}aktarım başlatılamadı — ${outcome.error}`)
  }
  const family = outcome.family
  if (family?.absent.length) lines.push(`${name}: ${family.absent.length} renk bu mağazada yok (${family.absent.join(', ')}); bu renkler güncellenmedi. Önce Yayınla ile gönderilmeleri gerekir.`)
  lines.push(...updateSkippedVariantLines(name, outcome.skippedVariants ?? []))
  lines.push(...refusalLines(name, [...(family?.failures ?? [])].map(([message, colours]) => ({ message, cards: colours, note: ` (${colours.join(', ')})` }))))
  return lines
}

function saveLine(outcome: ProductSaveOutcome) {
  const parts = outcome.savedParts.filter(part => part !== 'ürün')
  const retried = outcome.versionRetried ? ' Daha güncel kayıt sürümüyle güvenli şekilde tekrar denendi.' : ''
  if (outcome.created) return `Ürün oluşturuldu${parts.length ? `; ${parts.join(', ')} kaydedildi` : ''}.${retried}`
  if (outcome.productChanged) return `Ürün bilgileri kaydedildi${parts.length ? `; ${parts.join(', ')} güncellendi` : ''}.${retried}`
  return ''
}

/** The toast after Kaydet, Yayınla or Güncelle: a title by outcome and one line per thing that happened. */
export function productSaveFeedback(outcome: ProductSaveOutcome): ProductSaveFeedback {
  const lines: string[] = []
  const first = saveLine(outcome)
  if (first) lines.push(first)
  lines.push(...outcome.saveWarnings)

  let title: string
  let refused = outcome.saveWarnings.length > 0
  if (outcome.updates) {
    const failed = outcome.updates.filter(update => update.error || familyUpdateFailed(update))
    const started = outcome.updates.filter(update => update.queued.productInformation || update.queued.priceInventory)
    lines.push(...outcome.updates.flatMap(marketplaceUpdateLines))
    refused ||= failed.length > 0
    const priceRefused = outcome.priceRefused ?? []
    title = !started.length && (failed.length || priceRefused.length) ? (failed.length ? 'Aktarım Başlatılamadı' : 'Hiçbir Platforma Gönderilmedi') : failed.length || priceRefused.length ? 'Aktarım Kısmen Başladı'
      : !started.length && outcome.updates.some(update => update.priceInventoryUnchanged) ? 'Gönderilecek Değişiklik Yok' : 'Aktarım Başladı'
  } else if (outcome.publishRequested) {
    for (const publication of outcome.publications) lines.push(...marketplacePublishLines(publication))
    for (const error of outcome.publicationErrors) lines.push(`${error.platformName}: gönderilmedi — ${error.message}`)
    const gapSkipped = outcome.gapSkipped ?? []
    for (const gap of gapSkipped) lines.push(`${gap.platformName}: gönderilmedi — yayın için ${gap.requiredGaps} zorunlu eksik var; kartındaki eksikler giderilince seçilebilir.`)
    const anyQueued = outcome.publications.some(publication => publication.enqueuedCards > 0)
    const anyRefused = outcome.publicationErrors.length > 0 || outcome.publications.some(publication => publication.failures.size > 0)
    refused ||= anyRefused
    const priceRefused = outcome.priceRefused ?? []
    if (!outcome.publications.length && !outcome.publicationErrors.length) {
      // Every chosen marketplace refused its price: they were chosen, so "none chosen" would be wrong.
      if (!gapSkipped.length && !priceRefused.length) lines.push('Yayın için pazaryeri seçilmedi; ürün pazaryerlerine gönderilmedi.')
      title = priceRefused.length ? 'Hiçbir Platforma Gönderilmedi' : gapSkipped.length ? 'Yayın Başlatılamadı' : outcome.created ? 'Ürün Oluşturuldu' : 'Ürün Kaydedildi'
    } else {
      // A marketplace left out for a gap or a refused price keeps the title from saying the whole publication started.
      title = anyQueued ? (anyRefused || gapSkipped.length || priceRefused.length ? 'Yayın Kısmen Başlatıldı' : 'Aktarım Başladı') : anyRefused ? 'Yayın Başlatılamadı' : outcome.created ? 'Ürün Oluşturuldu' : 'Ürün Kaydedildi'
    }
    // Not sent for a gap is not a refusal, but it is not a success either: the toast stays until it is read.
    if (gapSkipped.length && !refused) {
      if (!lines.length) lines.push('Kaydedilecek yeni değişiklik yoktu.')
      return { title, lines, kind: 'info', persistent: true }
    }
  } else {
    title = outcome.created ? 'Ürün Oluşturuldu' : 'Ürün Kaydedildi'
  }
  if (!lines.length) lines.push('Kaydedilecek yeni değişiklik yoktu.')
  const shown = [...new Set(lines)]
  lines.splice(0, lines.length, ...shown)

  // A refusal or a stock that was not saved stays on screen until it is closed; a full success closes by itself, a
  // little later when it has several lines to read; "nothing new to send" is information, not an error.
  // Part of it went out and part did not: a warning, not an error (owner, 14 Nov 2026).
  const partlySent = outcome.updates
    ? outcome.updates.some(update => update.queued.productInformation || update.queued.priceInventory)
    : outcome.publishRequested && outcome.publications.some(publication => publication.enqueuedCards > 0)
  // A refusal is a finished result (the refused marketplace sends nothing more): kept in the history though it stays on
  // screen (D-8).
  if (refused) return { title, lines, kind: partlySent && !outcome.saveWarnings.length ? 'warning' : 'error', persistent: true, record: true }
  // Something went to a marketplace: it is on its way, not done. The toast stays as work in progress until the followed
  // jobs say how it ended (shared/job-outcome); a success never shows before that (owner, 7 Nov 2026: RYP003T).
  const sending = outcome.updates
    ? outcome.updates.some(update => update.queued.productInformation || update.queued.priceInventory)
    : outcome.publishRequested && outcome.publications.some(publication => publication.enqueuedCards > 0)
  if (sending) return { title, lines, kind: 'info', persistent: true }
  const nothingSent = outcome.publishRequested && !outcome.updates && outcome.publications.length > 0 && outcome.publications.every(publication => publication.enqueuedCards === 0)
    || Boolean(outcome.updates?.some(update => update.priceInventoryUnchanged))
  const durationMs = nothingSent ? 8000 : lines.length > 1 ? 6000 : 3500
  return { title, lines, kind: nothingSent ? 'info' : 'success', persistent: false, durationMs }
}

/** The ↻ refresh of one marketplace card: a family held as one marketplace product is read for every card. */
export function publicationRefreshMessage(platformName: string, platformCode: string, familyCards: number) {
  return holdsFamilyAsOneProduct(platformCode) && familyCards > 1
    ? `${platformName}: ${familyCards} renk kartının yayın durumu pazaryerinden yeniden sorgulanıyor.`
    : `${platformName}: yayın durumu pazaryerinden yeniden sorgulanıyor.`
}

/** The stop control of a running publication job, by the state the API answered with. */
export function publicationCancelMessage(platformName: string, jobStatus: string | null | undefined) {
  const status = jobStatus?.trim().toUpperCase()
  if (status === 'CANCELLED') return `${platformName}: yayın işi durduruldu. Pazaryerine önceden gönderilmiş bir istek geri alınamamış olabilir.`
  if (status === 'SUCCEEDED') return `${platformName}: yayın işi durdurulmadan önce tamamlandı.`
  return `${platformName}: yayın işinin durdurulması istendi; çalışan adım bitince durur.`
}

/** The marketplaces Yayınla names as left out for a required gap: only those the user chose (owner, 6 Nov 2026: a
 *  Trendyol-only publish listed Hepsiburada, N11, Pazarama and PttAVM as "gönderilmedi"). A card not chosen says nothing. */
export function chosenGapSkipped<T extends { id: string }>(connections: readonly T[], chosenIds: readonly string[], gapCards: Readonly<Record<string, number>>, platformName: (connection: T) => string) {
  return connections
    .filter(connection => chosenIds.includes(connection.id) && (gapCards[connection.id] ?? 0) > 0)
    .map(connection => ({ platformName: platformName(connection), requiredGaps: gapCards[connection.id] }))
}import type { ApiAnswer } from '../../shared/api/api-answer'

