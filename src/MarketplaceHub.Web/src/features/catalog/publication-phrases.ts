import type { MarketplaceFamilyUpdate, MarketplacePublishOutcome, MarketplaceUpdateOutcome, PublishGroup } from './product-publication-submit'
import { updatesFamilyFromOneCard } from './product-editor/update-record'

// The phrases the toast after Kaydet / Yayınla / Güncelle is built from (product-publication-submit.ts writes the lines,
// save-result-groups.ts the per-marketplace blocks): one place, so both say the same thing.

// Shopify, N11, Pazarama (one groupCode) and PttAVM (one product under the parent barcode) hold a model family's colour
// cards in one marketplace product; Trendyol and Hepsiburada list every card as its own product.
const oneProductPerFamilyPlatforms = new Set(['SHOPIFY', 'N11', 'PAZARAMA', 'PTTAVM'])

export function holdsFamilyAsOneProduct(platformCode: string | null | undefined) {
  return oneProductPerFamilyPlatforms.has(platformCode?.trim().toUpperCase() ?? '')
}

export const cardCount = (count: number) => `${count} renk kartı`

// A refusal of the opened card alone needs no note; another card is named by its place in the colour order.
export function cardsNote(indexes: readonly number[], openedCard = 0) {
  if (indexes.length > 1) return ` (${indexes.length} renk kartında)`
  return indexes.length === 1 && indexes[0] !== openedCard ? ` (${indexes[0] + 1}. renk kartı)` : ''
}

/** The cards a refusal stopped as the toast's block says it ("3 renk kartı", "2. renk kartı"); empty for the opened card alone. */
export function cardsScope(indexes: readonly number[], openedCard = 0) {
  if (indexes.length > 1) return `${indexes.length} renk kartı`
  return indexes.length === 1 && indexes[0] !== openedCard ? `${indexes[0] + 1}. renk kartı` : ''
}

// Our own pre-check refuses a card whose value has no verified mapping ("'Web Color: İndigo' için doğrulanmış Trendyol
// değer eşlemesi yok. Eşleştirmeler › …"): that is not a marketplace rejection, and ten colours of it are one problem,
// said once with the values (owner, 14 Nov 2026).
const missingMapping = /^'([^']+)' için doğrulanmış .+? değer eşlemesi yok./u
export const mappingFixHint = "Eşleştirmeler › Kategori Eşleme › Kategori Özellikleri'nden eşleyin."

/** One refusal: the marketplace's message, the cards it stopped and how that is said in a line. `scope` and `items` are for the toast's blocks. */
export type Refusal = { message: string; cards: readonly string[]; note: string; scope?: string; items?: readonly string[] }
export type MappingGap = { attribute: string; values: string[]; cards: Set<string> }

/** The refusals split into the ones that are the marketplace's own and the identical mapping gaps joined per attribute. */
export function groupRefusals(refusals: readonly Refusal[]) {
  const plain: Refusal[] = []
  const gaps = new Map<string, MappingGap>()
  for (const refusal of refusals) {
    const label = missingMapping.exec(refusal.message.trim())?.[1]
    if (!label) { plain.push(refusal); continue }
    const at = label.indexOf(': ')
    const attribute = at > 0 ? label.slice(0, at) : label
    const value = at > 0 ? label.slice(at + 2) : ''
    const gap = gaps.get(attribute) ?? { attribute, values: [], cards: new Set<string>() }
    if (value && !gap.values.includes(value)) gap.values.push(value)
    refusal.cards.forEach(card => gap.cards.add(card))
    gaps.set(attribute, gap)
  }
  return { plain, gaps: [...gaps.values()] }
}

/** The "N renk gönderilmedi: Web Color eşlemesi eksik" sentence of one mapping gap (without the marketplace's name). */
export const mappingGapText = (gap: MappingGap) => `${gap.cards.size > 1 ? `${gap.cards.size} renk` : gap.cards.size === 1 ? '1 renk' : 'Renk'} gönderilmedi: ${gap.attribute} eşlemesi eksik`

/** The refusal lines of one marketplace: identical mapping gaps joined per attribute, other refusals one line each. */
export function refusalLines(name: string, refusals: readonly Refusal[]) {
  const { plain, gaps } = groupRefusals(refusals)
  const lines = plain.map(refusal => `${name}: gönderilmedi — ${refusal.message.replace(/\s+$/u, '')}${refusal.note}`)
  for (const gap of gaps) lines.push(`${name}: ${mappingGapText(gap)}${gap.values.length ? ` — ${gap.values.join(', ')}` : ''}.`)
  if (gaps.length) lines.push(mappingFixHint)
  return lines
}

export function skippedPhrase(outcome: MarketplacePublishOutcome) {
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
export function groupsPhraseParts(outcome: MarketplacePublishOutcome, platformHoldsFamily: boolean) {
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
  return parts
}

/** What a queued send did, one phrase per part: the group phrases of an adding send, else the single phrase. */
export function enqueuedPhraseParts(outcome: MarketplacePublishOutcome, platformHoldsFamily: boolean) {
  const variants = `${outcome.enqueuedVariants} varyant`
  if (outcome.enqueuedCards > 0 && outcome.addedToListingCards === outcome.enqueuedCards && outcome.groups?.length) {
    const parts = groupsPhraseParts(outcome, platformHoldsFamily)
    if (parts.length) return parts
  }
  // Cards already there sent only what they lacked: said so, so the count is not read as the whole card.
  if (outcome.enqueuedCards > 0 && outcome.addedToListingCards === outcome.enqueuedCards) {
    return [outcome.familyCards <= 1
      ? `eksik ${variants} gönderiliyor`
      : `${cardCount(outcome.enqueuedCards)} için eksik ${variants} gönderiliyor`]
  }
  if (outcome.familyCards <= 1) return [`ürün (${variants}) gönderiliyor`]
  if (platformHoldsFamily && outcome.enqueuedCards === outcome.familyCards) {
    return [`model ailesi (${outcome.enqueuedCards} rengin tamamı, ${variants}) tek ürün olarak gönderiliyor`]
  }
  if (outcome.enqueuedCards === outcome.familyCards) return [`${outcome.enqueuedCards} rengin tamamı (${variants}) gönderiliyor`]
  return [`${cardCount(outcome.enqueuedCards)} (${variants}) gönderiliyor`]
}

export const enqueuedPhrase = (outcome: MarketplacePublishOutcome, platformHoldsFamily: boolean) => enqueuedPhraseParts(outcome, platformHoldsFamily).join('; ')

// "ürün bilgisi" of a model family names how many colours and variants it went for (owner, 7 Nov 2026: RYP003T said
// "3 varyant gönderildi" of a 21-variant family with no word on the other 6 colours).
export function productInformationText(family: MarketplaceFamilyUpdate | undefined, label = 'ürün bilgisi') {
  if (!family || family.cards <= 1) return label
  const colours = family.queuedCards === family.cards ? `${family.cards} rengin tamamı` : `${family.cards} renkten ${family.queuedCards} renk`
  return `${label} (${colours}, ${family.queuedVariants} varyant)`
}

// Part of the pick did not go: a colour refused or absent, or variants the server left out of a queued card.
export function familyUpdateFailed(outcome: MarketplaceUpdateOutcome) {
  return Boolean(outcome.family && (outcome.family.failures.size > 0 || outcome.family.absent.length > 0)) || Boolean(outcome.skippedVariants?.length) || Boolean(outcome.leftOutValues?.length) || Boolean(outcome.held?.length)
}

/**
 * How a refusal of a family update names the colours it stopped. Where one request carries the whole family (Shopify,
 * PttAVM) the refusal is the family's, not the opened colour's: no colour is named. A refusal of every colour says
 * "7 rengin tamamı" instead of listing them; otherwise the colours are named.
 */
export function familyRefusalScope(family: MarketplaceFamilyUpdate | undefined, colours: readonly string[], platformCode?: string | null) {
  if (updatesFamilyFromOneCard(platformCode)) return { note: '', scope: '', items: undefined }
  if (family && family.cards > 1 && colours.length === family.cards) return { note: ` (${family.cards} rengin tamamı)`, scope: `${family.cards} rengin tamamı`, items: undefined }
  return { note: ` (${colours.join(', ')})`, scope: colours.length ? `${colours.length} renk` : '', items: colours }
}
