import { leftOutSentence } from './publication-left-out-variants'
import type { ApiAnswer } from '../../shared/api/api-answer'
import type { ToastReport } from '../../shared/toast-report'
import type { CategoryFieldsFixRequest } from './category-fields-fix'
import { saveResultReport } from './save-result-report'
import { cardsNote, enqueuedPhrase, familyRefusalScope, familyUpdateFailed, holdsFamilyAsOneProduct, mappingFixHint, productInformationText, refusalLines, skippedPhrase } from './publication-phrases'

export function productPublicationTargets(isPanelOnlySave: boolean, connectionIds: readonly string[]) {
  return isPanelOnlySave ? [] : [...connectionIds]
}

// What Yayınla did on one marketplace for the colour cards of the family. Live 2026-10-28: Shopify refused all 8 cards
// of MZ054YNC and the only trace was one line in a passing toast that said "Ürün güncellendi."; every outcome now names
// its marketplace and says what was queued, what was left as it was (and why) and what was refused.
export { holdsFamilyAsOneProduct, mappingFixHint, refusalLines }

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
  /** A refusal that names the marketplace field to fix (a mapping conflict): the toast's Düzelt opens the window on it. */
  fix?: CategoryFieldsFixRequest
}

/** A colour group of variants Yayınla added to a card already there (publish-card-variants.ts PublishVariantGroup). */
export type PublishGroup = { kind: 'existing-colour' | 'new-colour'; colour: string | null; variants: number; skus: readonly string[] }
export type PublicationSkippedVariant = { sku: string; code: string; message: string }
/** The publication job the API queued, with the variants it left out of a card already on the marketplace. */
export type PublicationAccepted = ApiAnswer<'postProductsByIdPublicationJobs'>

// What "Güncelle" queued on one marketplace for a product already there.
export type MarketplaceUpdateOutcome = {
  platformName: string
  platformCode?: string
  /** The server's sentence for picked product fields this marketplace does not take (N11's pictures, Pazarama's content). */
  notTaken?: string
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
  /** Optional field values the update went without (no current value mapping, never sent there): a warning, not a failure. */
  leftOutValues?: readonly string[]
  /** Picked fields that stayed behind for an empty required attribute (ProductUpdateQueued.held), the server's sentence; the rest went. */
  held?: readonly string[]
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

/** The optional field values an update went without (ProductUpdateQueued.leftOutValues), as one warning line. */
export function updateLeftOutLines(name: string, values: readonly string[]) {
  const unique = [...new Set(values.map(value => value.trim()).filter(Boolean))]
  return unique.length ? [`${name}: eşlenmemiş değerler gönderilmedi (${unique.join(', ')}); güncelleme bunlar olmadan gitti.`] : []
}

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
  /** Prices a marketplace did not take (its send is held back), each a whole sentence: part of the press, not of the product. */
  priceWarnings?: readonly string[]
  /** Hints of a save that did what was asked (a new colour with no picture assigned): shown, but the toast is no error. */
  saveHints?: readonly string[]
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
  /** The same result as one block per marketplace (shared/toast-report.ts); absent when no marketplace was involved. */
  report?: ToastReport
  kind: 'success' | 'error' | 'info' | 'warning'
  persistent: boolean
  durationMs?: number
  /** A finished result the notification history keeps although it stays on screen (D-8). */
  record?: boolean
}

/** "2 varyant gönderilmedi — MZ300-3XL: MAIN stok kaydı yok. …": what a send that adds to a card left out, in one product's result and the bulk one's. */
export const unsentVariantsText = (skipped: readonly { sku: string; message: string }[]) =>
  `${skipped.length.toLocaleString('tr-TR')} varyant gönderilmedi — ${skipped.map(item => leftOutSentence(item.sku, item.message)).join(' ')}`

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
    lines.push(`${name}: ${unsentVariantsText(skippedVariants)}`)
  }
  lines.push(...refusalLines(name, [...outcome.failures].map(([message, indexes]) => ({ message, cards: indexes.map(String), note: cardsNote(indexes, outcome.openedCard) }))))
  if (!lines.length) lines.push(`${name}: gönderilecek renk kartı bulunamadı.`)
  return lines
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
    else if (!familyUpdateFailed(outcome) && !outcome.notTaken) lines.push(`${name}: seçilen bilgilerden bu platforma gidecek olan yok; iş açılmadı.`)
  } else {
    lines.push(`${name}: ${queuedText ? `${queuedText}; ardından ` : ''}aktarım başlatılamadı — ${outcome.error}`)
  }
  if (outcome.notTaken) lines.push(`${name}: ${outcome.notTaken}`)
  const family = outcome.family
  if (family?.absent.length) lines.push(`${name}: ${family.absent.length} renk bu mağazada yok (${family.absent.join(', ')}); bu renkler güncellenmedi. Önce Yayınla ile gönderilmeleri gerekir.`)
  lines.push(...updateSkippedVariantLines(name, outcome.skippedVariants ?? []))
  lines.push(...updateLeftOutLines(name, outcome.leftOutValues ?? []))
  for (const message of new Set(outcome.held ?? [])) lines.push(`${name}: ${message}`)
  lines.push(...refusalLines(name, [...(family?.failures ?? [])].map(([message, colours]) => ({ message, cards: colours, note: familyRefusalScope(family, colours, outcome.platformCode).note }))))
  return lines
}

const naturalList = (items: readonly string[]) => items.length < 2 ? items.join('') : `${items.slice(0, -1).join(', ')} ve ${items[items.length - 1]}`
const capitalized = (text: string) => text.charAt(0).toLocaleUpperCase('tr-TR') + text.slice(1)

// "Ürün bilgileri, görseller ve görsel sırası kaydedildi." What was taken away (a part that says "kaldırıldı") is its own
// sentence, never listed among the saved.
function saveLine(outcome: ProductSaveOutcome) {
  const parts = outcome.savedParts.filter(part => part !== 'ürün')
  const removed = parts.filter(part => part.endsWith(' kaldırıldı') || part.endsWith('.'))
  const saved = parts.filter(part => !removed.includes(part))
  const retried = outcome.versionRetried ? ' Daha güncel kayıt sürümüyle güvenli şekilde tekrar denendi.' : ''
  const head = outcome.created ? `Ürün oluşturuldu${saved.length ? `; ${naturalList(saved)} kaydedildi` : ''}.`
    : outcome.productChanged ? `${capitalized(naturalList(['ürün bilgileri', ...saved]))} kaydedildi.`
      : saved.length ? `${capitalized(naturalList(saved))} kaydedildi.` : ''
  if (!head && !removed.length) return ''
  return [head, ...removed.map(part => part.endsWith('.') ? capitalized(part) : `${capitalized(part)}.`)].filter(Boolean).join(' ') + retried
}

/** The toast after Kaydet, Yayınla or Güncelle: a title by outcome and one line per thing that happened. */
export function productSaveFeedback(outcome: ProductSaveOutcome): ProductSaveFeedback {
  const lines: string[] = []
  // The lines that belong to no marketplace: the toast draws them above the marketplaces' blocks (save-result-report.ts).
  const notes: string[] = []
  const note = (text: string) => { lines.push(text); notes.push(text) }
  const first = saveLine(outcome)
  if (first) note(first)
  const priceWarnings = outcome.priceWarnings ?? []
  ;[...outcome.saveWarnings, ...priceWarnings].forEach(note)
  const hints = outcome.saveHints ?? []
  hints.forEach(note)

  let title: string
  let refused = outcome.saveWarnings.length + priceWarnings.length > 0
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
      if (!gapSkipped.length && !priceRefused.length) note('Yayın için pazaryeri seçilmedi; ürün pazaryerlerine gönderilmedi.')
      title = priceRefused.length ? 'Hiçbir Platforma Gönderilmedi' : gapSkipped.length ? 'Yayın Başlatılamadı' : outcome.created ? 'Ürün Oluşturuldu' : 'Ürün Kaydedildi'
    } else {
      // A marketplace left out for a gap or a refused price keeps the title from saying the whole publication started.
      title = anyQueued ? (anyRefused || gapSkipped.length || priceRefused.length ? 'Yayın Kısmen Başlatıldı' : 'Aktarım Başladı') : anyRefused ? 'Yayın Başlatılamadı' : outcome.created ? 'Ürün Oluşturuldu' : 'Ürün Kaydedildi'
    }
    // Not sent for a gap is not a refusal, but it is not a success either: a finished result that stays until it is read, never a
    // running note the other marketplaces' result may write over.
    if (gapSkipped.length && !refused) {
      if (!lines.length) note('Kaydedilecek yeni değişiklik yoktu.')
      return { title, lines, report: saveResultReport(outcome, notes), kind: 'warning', persistent: true, record: true }
    }
  } else {
    title = outcome.created ? 'Ürün Oluşturuldu' : 'Ürün Kaydedildi'
  }
  if (!lines.length) note('Kaydedilecek yeni değişiklik yoktu.')
  const report = saveResultReport(outcome, notes)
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
  // Something asked failed: "Ürün Kaydedildi" would say the opposite of the icon.
  if (refused && title === 'Ürün Kaydedildi') title = 'Ürün Kısmen Kaydedildi'
  if (refused) return { title, lines, report, kind: partlySent && !outcome.saveWarnings.length ? 'warning' : 'error', persistent: true, record: true }
  // The product was saved and nothing asked failed, only a hint follows: a warning, not an error, read for a while and kept in the
  // history. The jobs it started report in a slot of their own (use-editor-submit), so it never waits for them.
  if (hints.length) return { title, lines, report, kind: 'warning', persistent: false, durationMs: 12_000, record: true }
  // Something went to a marketplace: it is on its way, not done. The toast stays as work in progress until the followed
  // jobs say how it ended (shared/job-outcome); a success never shows before that (owner, 7 Nov 2026: RYP003T).
  const sending = outcome.updates
    ? outcome.updates.some(update => update.queued.productInformation || update.queued.priceInventory)
    : outcome.publishRequested && outcome.publications.some(publication => publication.enqueuedCards > 0)
  if (sending) return { title, lines, report, kind: 'info', persistent: true }
  const nothingSent = outcome.publishRequested && !outcome.updates && outcome.publications.length > 0 && outcome.publications.every(publication => publication.enqueuedCards === 0)
    || Boolean(outcome.updates?.some(update => update.priceInventoryUnchanged))
  const durationMs = nothingSent ? 8000 : lines.length > 1 ? 6000 : 3500
  return { title, lines, report, kind: nothingSent ? 'info' : 'success', persistent: false, durationMs }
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
}
