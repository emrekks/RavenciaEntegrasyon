import type { ToastReport, ToastReportBlock, ToastReportRow, ToastReportStatus } from '../../shared/toast-report'
import {
  cardsNote, cardsScope, enqueuedPhraseParts, familyRefusalScope, familyUpdateFailed, groupRefusals, holdsFamilyAsOneProduct, mappingFixHint, mappingGapText, skippedPhrase, type Refusal
} from './publication-phrases'
import type { MarketplacePublishOutcome, MarketplaceUpdateOutcome, ProductSaveOutcome, ProductUpdateSkippedVariant, PublicationSkippedVariant } from './product-publication-submit'

// The toast after Kaydet / Yayınla / Güncelle as one block per marketplace (shared/toast-report.ts): the same facts as the
// lines product-publication-submit.ts writes, cut into short rows. The long parts (variant names, the marketplace's own
// sentence) stay in the row's detail; nothing is dropped and no state is guessed: a row says only what its outcome says.

/** A reason that fits next to "6 varyant atlandı:" on one line is shown there; a longer one waits in the detail. */
const inlineReasonMax = 40

/** The short wording of the server's skipped-variant codes (JobVariantResultPolicy); the full sentence stays in the detail. */
const skippedReasons: Record<string, { short: string; hint?: string }> = {
  HEPSIBURADA_VARIANT_NOT_LISTED: { short: "Hepsiburada'da henüz yok", hint: 'Önce Yayınla ile gönderin' },
  HEPSIBURADA_LISTING_CODE_INVALID: { short: 'satıcı stok kodu boşluklu ya da iki varyantta' },
  HEPSIBURADA_LISTING_NOT_OPEN: { short: 'ilan henüz açılmadı' }
}

const capitalise = (text: string) => text ? text.charAt(0).toLocaleUpperCase('tr-TR') + text.slice(1) : text
const row = (text: string, extra: Omit<ToastReportRow, 'text'> = {}): ToastReportRow => ({ text: capitalise(text), ...extra })
const trimEnd = (text: string) => text.replace(/\s+$/u, '')
const withReason = (text: string, reason: string): { text: string; detail?: string } => reason.length <= inlineReasonMax ? { text: `${text}: ${reason}` } : { text, detail: reason }

type SkippedItem = ProductUpdateSkippedVariant | PublicationSkippedVariant

/** One row per reason: how many variants were left out and why, the variant names behind the toggle. */
function skippedVariantRows(skipped: readonly SkippedItem[]): ToastReportRow[] {
  const byReason = new Map<string, { code: string; message: string; labels: string[] }>()
  for (const item of skipped) {
    const message = trimEnd(item.message)
    const key = `${item.code}\n${message}`
    const group = byReason.get(key) ?? { code: item.code, message, labels: [] }
    const label = ('options' in item ? item.options?.trim() : '') || item.sku.trim()
    if (!group.labels.includes(label)) group.labels.push(label)
    byReason.set(key, group)
  }
  return [...byReason.values()].map(group => {
    const known = skippedReasons[group.code]
    const head = `${group.labels.length} varyant atlandı`
    // The server's sentence is the detail unless it is itself short enough to stand next to the count.
    const said = known ? { text: `${head}: ${known.short}`, detail: group.message } : withReason(head, group.message)
    return row(said.text, { hint: known?.hint, items: group.labels, itemsLabel: 'Varyantları', detail: said.detail })
  })
}

function refusalRows(refusals: readonly Refusal[], itemsLabel: string): ToastReportRow[] {
  const { plain, gaps } = groupRefusals(refusals)
  const rows = plain.map(refusal => {
    const said = withReason(`${refusal.scope ? `${refusal.scope} ` : ''}gönderilmedi`, trimEnd(refusal.message))
    return row(said.text, { items: refusal.items, itemsLabel, detail: said.detail })
  })
  gaps.forEach((gap, index) => rows.push(row(mappingGapText(gap), { items: gap.values, itemsLabel: 'Değerleri', hint: index === gaps.length - 1 ? mappingFixHint : undefined })))
  return rows
}

type BlockDraft = { name: string; queued: boolean; problem: boolean; rows: ToastReportRow[] }

/** The marketplaces' blocks as they are collected: rows of the same marketplace (two stores, a gap and a send) share one. */
function createReportBlocks() {
  const drafts = new Map<string, BlockDraft>()
  return {
    add(name: string, rows: readonly ToastReportRow[], flags: { queued?: boolean; problem?: boolean }) {
      const draft = drafts.get(name) ?? { name, queued: false, problem: false, rows: [] }
      for (const next of rows) if (!draft.rows.some(known => known.text === next.text && known.hint === next.hint)) draft.rows.push(next)
      draft.queued ||= Boolean(flags.queued)
      draft.problem ||= Boolean(flags.problem)
      drafts.set(name, draft)
    },
    build(notes: readonly string[]): ToastReport | undefined {
      if (!drafts.size) return undefined
      const blocks = [...drafts.values()].map((draft): ToastReportBlock => {
        const status: ToastReportStatus | undefined = draft.queued ? (draft.problem ? 'partial' : 'sending') : draft.problem ? 'not-sent' : undefined
        return { name: draft.name, status, rows: draft.rows }
      })
      return { notes, blocks }
    }
  }
}

type ReportBlocks = ReturnType<typeof createReportBlocks>

/** What "Güncelle" did on one marketplace. */
function addUpdateBlock(blocks: ReportBlocks, outcome: MarketplaceUpdateOutcome) {
  const rows: ToastReportRow[] = []
  const family = outcome.family
  const skipped = outcome.skippedVariants ?? []
  const parts = outcome.priceInventoryParts
  const priceInventory = !parts || parts.price && parts.stock ? 'fiyat-stok' : parts.price ? 'fiyat' : 'stok'
  const label = outcome.productInformationLabel ?? 'ürün bilgisi'
  const manyColours = Boolean(family && family.cards > 1)
  // Every colour went: said so ("7 rengin tamamı"); a part names how many of how many ("4/7 renk"). One colour says nothing.
  const colours = !family || family.cards <= 1 ? '' : family.queuedCards === family.cards ? `${family.cards} rengin tamamı, ` : `${family.queuedCards}/${family.cards} renk, `
  const variants = `${colours}${family?.queuedVariants ?? 0} varyant`
  const info = outcome.queued.productInformation
  const queued = info || outcome.queued.priceInventory
  if (queued) {
    const sentPriceInventory = outcome.queued.priceInventory ? priceInventory : ''
    const said = (information: string) => `${[information, sentPriceInventory].filter(Boolean).join(' ve ')} gönderiliyor`
    const text = info && !sentPriceInventory && manyColours ? `${variants}, ${label} gönderiliyor` : said(info ? (manyColours ? `${label} (${variants})` : label) : '')
    // Every colour went unless the row says "4/7 renk"; a colour that did not go has a row of its own below.
    rows.push(row(text))
  }
  const unchanged = outcome.priceInventoryUnchanged
  if (unchanged) rows.push(row(`${unchanged.price && unchanged.stock ? 'fiyat ve stok' : unchanged.price ? 'fiyat' : 'stok'} zaten güncel`, { hint: 'Gönderilecek değişiklik yok' }))
  let problem = false
  if (outcome.error) {
    const said = withReason('Aktarım başlatılamadı', outcome.error)
    rows.push(row(said.text, { detail: said.detail }))
    problem = true
  } else if (!queued && !unchanged && !familyUpdateFailed(outcome) && !outcome.notTaken) {
    rows.push(row('Seçilen bilgilerden gidecek olan yok', { hint: 'İş açılmadı' }))
    problem = true
  }
  if (outcome.notTaken) {
    // The marketplace does not take the picked fields by its API: the first clause is the row, what to do the hint. Not a
    // failure when something else went.
    const [said, ...todo] = outcome.notTaken.split(/(?<=;)\s+|(?<=\.)\s+/u)
    rows.push(row(trimEnd(said).replace(/[;.]$/u, ''), { hint: todo.length ? capitalise(todo.join(' ')) : 'İş açılmadı' }))
    problem ||= !queued && !unchanged
  }
  if (family?.absent.length) {
    rows.push(row(`${family.absent.length} renk atlandı: bu mağazada yok`, { hint: 'Önce Yayınla ile gönderin', items: family.absent, itemsLabel: 'Renkleri' }))
    problem = true
  }
  rows.push(...skippedVariantRows(skipped))
  const leftOut = [...new Set(outcome.leftOutValues ?? [])]
  // Optional values the update went without (never sent there, so nothing deleted): a warning of the send, not a failure.
  if (leftOut.length) rows.push(row(`Eşlenmemiş değerler gönderilmedi: ${leftOut.join(', ')}`, { hint: 'Güncelleme bunlar olmadan gitti; eşleyince gönderilir' }))
  // "Kategori Özellikleri gönderilmedi, Menşei zorunlu ve boş olduğu için …": the first sentence is the row, the rest the hint.
  const held = [...new Set(outcome.held ?? [])]
  for (const message of held) {
    const [said, ...todo] = message.split(/(?<=\.)\s+/u)
    rows.push(row(said.replace(/\.$/u, ''), { hint: todo.join(' ') }))
  }
  const refusals = [...(family?.failures ?? [])].map(([message, names]): Refusal => ({ message, cards: names, ...familyRefusalScope(family, names, outcome.platformCode) }))
  rows.push(...refusalRows(refusals, 'Renkleri'))
  problem ||= skipped.length > 0 || leftOut.length > 0 || held.length > 0 || refusals.length > 0
  blocks.add(outcome.platformName, rows, { queued, problem })
}

/** What Yayınla did on one marketplace. */
function addPublishBlock(blocks: ReportBlocks, outcome: MarketplacePublishOutcome) {
  const rows: ToastReportRow[] = []
  const skipped = skippedPhrase(outcome)
  if (outcome.enqueuedCards > 0) {
    rows.push(...enqueuedPhraseParts(outcome, holdsFamilyAsOneProduct(outcome.platformCode)).map(part => row(part)))
    if (skipped) rows.push(row(skipped))
  } else if (skipped) rows.push(row(`${skipped}; yeni gönderim yapılmadı`))
  const skippedVariants = outcome.skippedVariants ?? []
  rows.push(...skippedVariantRows(skippedVariants))
  const refusals = [...outcome.failures].map(([message, indexes]): Refusal => {
    const note = cardsNote(indexes, outcome.openedCard)
    return { message, cards: indexes.map(String), note, scope: cardsScope(indexes, outcome.openedCard) }
  })
  rows.push(...refusalRows(refusals, 'Renkleri'))
  const empty = rows.length === 0
  if (empty) rows.push(row('Gönderilecek renk kartı bulunamadı'))
  blocks.add(outcome.platformName, rows, { queued: outcome.enqueuedCards > 0, problem: skippedVariants.length > 0 || refusals.length > 0 || empty })
}

/** A marketplace whose whole publication step failed before any card. */
function addPublicationError(blocks: ReportBlocks, platformName: string, message: string) {
  const said = withReason('Gönderilmedi', trimEnd(message))
  blocks.add(platformName, [row(said.text, { detail: said.detail })], { problem: true })
}

/** A marketplace the user chose whose card still shows a required gap. */
function addGapSkipped(blocks: ReportBlocks, platformName: string, requiredGaps: number) {
  blocks.add(platformName, [row(`Yayın için ${requiredGaps} zorunlu eksik var`, { hint: 'Kartındaki eksikler giderilince seçilebilir' })], { problem: true })
}

/** The marketplaces' blocks of a save's result; `notes` are the lines that belong to none. Undefined when no marketplace is in it. */
export function saveResultReport(outcome: ProductSaveOutcome, notes: readonly string[]) {
  const blocks = createReportBlocks()
  if (outcome.updates) outcome.updates.forEach(update => addUpdateBlock(blocks, update))
  else if (outcome.publishRequested) {
    outcome.publications.forEach(publication => addPublishBlock(blocks, publication))
    outcome.publicationErrors.forEach(error => addPublicationError(blocks, error.platformName, error.message))
    ;(outcome.gapSkipped ?? []).forEach(gap => addGapSkipped(blocks, gap.platformName, gap.requiredGaps))
  }
  return blocks.build(notes)
}
