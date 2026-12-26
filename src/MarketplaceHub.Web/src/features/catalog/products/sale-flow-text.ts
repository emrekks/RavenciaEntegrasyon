// The texts of opening and closing a product for sale on one marketplace: the confirmation, the bulk window's rows and the result.
// Text and arithmetic only; loaded with ProductSaleFlow.
import { dative, locative, type FollowedJob, type FollowedJobDetail, type JobOutcome, type JobOutcomeFeedback } from '../../../shared/job-outcome'
import type { SaleStore } from './sale-request'

const count = (value: number) => value.toLocaleString('tr-TR')
const action = (close: boolean) => close ? 'Kapat' : 'Aç'
const directionOf = (store: SaleStore, close: boolean) => close ? store.close : store.open
export const saleChanges = (store: SaleStore, close: boolean) => store.ready ? directionOf(store, close).models : 0

/** Why nothing would change for the selection on this store, in the order the owner can act on it. */
export function saleNothingText(store: SaleStore, close: boolean): string {
  const plan = directionOf(store, close)
  if (plan.waitingModels) return `${locative(store.displayName)} aynı istek sürüyor; sonuç gelince bildirilecek.`
  if (plan.alreadyModels) return `${locative(store.displayName)} zaten satışa ${close ? 'kapalı' : 'açık'}.`
  return plan.blockedReason ?? `Bu ürün ${dative(store.displayName)} bağlı değil.`
}

// One marketplace product carries every colour of a model (PttAVM, Shopify): they all go together.
const familyNote = (store: SaleStore) => store.closesAsDraft
  ? `${locative(store.displayName)} bir ürün modelin tüm renklerini taşır; renklerin hepsi birlikte taslağa alınır ya da açılır.`
  : `${store.displayName} bir modelin tüm renklerini birlikte açar ya da kapatır.`

const unreportedNote = (store: SaleStore) => `${store.displayName} satış durumunu bildirmez; sonucu ${store.displayName} panelinden kontrol edin.`

// Where closing is more than a switch: Trendyol archives the listing, Shopify takes the product back to a draft; what that means
// there, in both directions.
const closingNote = (store: SaleStore, close: boolean) => {
  if (store.closesByArchive) return close
    ? `${locative(store.displayName)} kapatmak ürünü arşive alır; ürün silinmez, ${locative(store.displayName)} görünmez olur.`
    : `${locative(store.displayName)} açmak ürünü arşivden çıkarır; stoğu 0 olan varyant satışa çıkmaz.`
  if (store.closesAsDraft) return close
    ? `${locative(store.displayName)} kapatmak ürünü taslağa alır; ürün silinmez ama Online Store, POS ve bağlı öteki satış kanallarının hepsinden çekilir.`
    : `${locative(store.displayName)} açmak ürünü taslaktan çıkarıp yeniden etkin yapar; ürün yayınlı olduğu satış kanallarına döner.`
  return ''
}

// Linked variants whose link holds no code to send (a Trendyol link without its barcode, an n11 link without its stock code): left
// out, never guessed.
const missingCodeNote = (store: SaleStore) =>
  `${count(store.withoutCodeVariants)} varyantın ${store.displayName} ${store.codeLabel} panelde yok; bunlar gönderilmez. Platformdan Ürün Çek ile eşleştirin.`

// Where the paused price and stock go before the opening (Trendyol, Hepsiburada) or never pause (PttAVM, Shopify), the opening waits
// for what is owed; otherwise (Pazarama, n11) they go right after it.
const pausesUntilAfterOpening = (store: SaleStore, close: boolean) => store.pausesPriceStock && (close || !store.stockBeforeOpening)

// A marketplace not known to take price and stock while closed (Pazarama): they stop with the closing and go right after the opening.
const pausedNote = (store: SaleStore, close: boolean) => close
  ? `Kapalıyken ${dative(store.displayName)} fiyat ve stok gönderilmez. Yeniden buradan açın: ${store.displayName} panelinden açılan ürüne stok gitmez.`
  : `Kapalıyken değişen fiyat ve stok açılıştan hemen sonra gönderilir; o gelene kadar ${locative(store.displayName)} eski stokla satılabilir.`

/** The confirmation of one model on one marketplace: who it concerns, what else moves with it, what does not. */
export function saleConfirmation(model: string, store: SaleStore, close: boolean): { title: string; lines: string[]; confirmLabel: string } {
  const plan = directionOf(store, close)
  const cards = plan.cards + plan.extraCards
  const verb = close ? 'kapatılacak' : 'açılacak'
  const lines = [`${model}: ${cards > 1 ? `${count(cards)} renk kartındaki ` : ''}${count(plan.variants)} varyant ${locative(store.displayName)} satışa ${verb}.`]
  const closing = closingNote(store, close)
  if (closing) lines.push(closing)
  if (store.wholeFamily) lines.push(`${familyNote(store)}${plan.extraCards ? ` Bu satırda olmayan ${count(plan.extraCards)} renk kartı da birlikte ${verb}.` : ''}`)
  if (pausesUntilAfterOpening(store, close)) lines.push(pausedNote(store, close))
  else lines.push(close ? 'Kapalıyken fiyat ve stok güncellemeleri sürer.' : 'Bekleyen fiyat ve stok değişikliği varsa önce o gönderilir, ürün sonra açılır.')
  lines.push('Diğer pazaryerleri ve ürünün paneldeki satış durumu değişmez.')
  if (!store.reportsSaleState) lines.push(unreportedNote(store))
  if (store.withoutCodeVariants) lines.push(missingCodeNote(store))
  return { title: `${locative(store.displayName)} Satışa ${close ? 'Kapatılsın' : 'Açılsın'} mı?`, lines, confirmLabel: `Satışa ${action(close)}` }
}

export type SaleRow = { main: string; detail: string; facts: Array<[string, number]>; note?: string }
/** One store's row of the bulk window. */
export function saleRow(store: SaleStore, close: boolean): SaleRow {
  const plan = directionOf(store, close)
  const verb = close ? 'kapatılacak' : 'açılacak'
  const facts: Array<[string, number]> = [
    [close ? 'Zaten Kapalı' : 'Zaten Satışta', plan.alreadyModels], ['İsteği Sürüyor', plan.waitingModels],
    ['Bağlı Değil', store.notLinkedModels], [close ? 'Kapatılamaz' : 'Açılamaz', plan.blockedModels]
  ]
  const pauses = pausesUntilAfterOpening(store, close) ? pausedNote(store, close) : ''
  const unseen = store.reportsSaleState ? '' : unreportedNote(store)
  const archive = closingNote(store, close)
  const notes = [plan.models ? [archive, pauses, unseen].filter(Boolean).join(' ') : '',
    plan.extraCards ? `Seçiminizde olmayan ${count(plan.extraCards)} renk kartı da birlikte ${verb}: ${familyNote(store)}` : store.wholeFamily && plan.models ? familyNote(store) : '', plan.blockedReason ?? '',
    // A model left out whole says so in its blocked reason; the note counts what goes without the rest.
    store.withoutCodeVariants && plan.models ? missingCodeNote(store) : '']
  return {
    main: !store.ready ? store.notReadyReason ?? 'Mağaza şu anda istek almıyor.' : plan.models ? `${count(plan.models)} model satışa ${verb}` : `Satışa ${verb} model yok`,
    detail: store.ready && plan.models ? `${count(plan.cards + plan.extraCards)} renk kartı, ${count(plan.variants)} varyant` : '',
    facts: facts.filter(([, value]) => value > 0),
    note: store.ready ? notes.filter(Boolean).join(' ') || undefined : undefined
  }
}

export function saleSendLabel(stores: readonly SaleStore[], close: boolean): string {
  const models = stores.reduce((sum, store) => sum + saleChanges(store, close), 0)
  if (!models) return `Satışa ${action(close)}`
  return stores.length > 1 ? `${stores.length} Mağazada Satışa ${action(close)}` : `${count(models)} Modeli Satışa ${action(close)}`
}

/**
 * What the owner is told when the requests ended. The job's own sentence carries the marketplace's words (a refusal, a list that
 * still shows the old state, a marketplace that does not say); "açıldı" only stands when the marketplace's list showed it.
 */
export function saleOutcomeFeedback(outcomes: readonly JobOutcome[], jobs: readonly FollowedJob[], details: ReadonlyMap<string, FollowedJobDetail>, close: boolean): JobOutcomeFeedback {
  const note = (job: FollowedJob) => details.get(job.jobId)?.job.lastErrorSummary?.trim()
  const lines = outcomes.map((outcome, index) => {
    const job = jobs[index]
    if (outcome.state === 'unconfirmed') return [`${job.platformName}: ${job.label} için istek gönderildi ama sonucu bilinmiyor.`, note(job)].filter(Boolean).join(' ')
    if (outcome.state === 'succeeded') return note(job) ?? `${job.platformName}: ${job.label} satışa ${close ? 'kapandı' : 'açıldı'}.`
    if (outcome.reason) return `${outcome.reason.replace(/\.$/u, '')}.`
    return outcome.state === 'running' || outcome.state === 'scheduled' ? `${job.platformName}: ${job.label} için istek sürüyor; sonuç gelince bildirilecek.` : outcome.line
  })
  const has = (...states: JobOutcome['state'][]) => outcomes.some(outcome => states.includes(outcome.state))
  const settled = !has('running', 'scheduled', 'unknown')
  const where = jobs.length === 1 ? locative(jobs[0].platformName) : `${jobs.length} Mağazada`
  const base = { lines, settled }
  if (!settled && !has('failed', 'review')) return { ...base, kind: 'info', title: has('unknown') ? 'Sonuç Henüz Bilinmiyor' : `Satışa ${close ? 'Kapatma' : 'Açma'} Sürüyor` }
  if (has('failed', 'partial')) return { ...base, kind: has('succeeded', 'review', 'partial') ? 'warning' : 'error', title: `${where} Satışa ${close ? 'Kapatılamadı' : 'Açılamadı'}` }
  if (has('review')) return { ...base, kind: 'warning', title: `Satışa ${close ? 'Kapatma' : 'Açma'} Kontrol Bekliyor` }
  if (has('unconfirmed')) return has('succeeded')
    ? { ...base, unconfirmed: true, kind: 'warning', title: `Satışa ${close ? 'Kapatma' : 'Açma'} Kısmen Tamamlandı` }
    : { ...base, unconfirmed: true, kind: 'info', title: `Satışa ${close ? 'Kapatma' : 'Açma'} Sonucu Bilinmiyor` }
  if (has('cancelled')) return { ...base, kind: 'info', title: 'İstek Durduruldu' }
  return jobs.some(note) ? { ...base, kind: 'info', title: `${where} İstek Kabul Edildi` } : { ...base, kind: 'success', title: `${where} Satışa ${close ? 'Kapandı' : 'Açıldı'}` }
}

/** One store's row before the owner picked a direction (a row's İşlemler › Satış Durumunu Güncelle): both counts, nothing chosen. */
export function saleRowUnchosen(store: SaleStore): SaleRow {
  const [open, close] = [saleChanges(store, false), saleChanges(store, true)]
  const main = !store.ready ? store.notReadyReason ?? 'Mağaza şu anda istek almıyor.'
    : open || close ? [open ? `${count(open)} model açılabilir` : '', close ? `${count(close)} model kapatılabilir` : ''].filter(Boolean).join(', ')
      : 'Açılacak ya da kapatılacak model yok'
  const facts: Array<[string, number]> = [['Bağlı Değil', store.notLinkedModels]]
  // Why a model cannot be asked (no barcode, not for sale in the panel), each reason once; then what goes without a code.
  const blocked = [...new Set([store.open.blockedReason, store.close.blockedReason].filter((reason): reason is string => Boolean(reason)))]
  const notes = [...blocked, store.withoutCodeVariants && (open || close) ? missingCodeNote(store) : ''].filter(Boolean)
  const note = store.ready && notes.length ? notes.join(' ') : undefined
  return { main, detail: '', facts: facts.filter(([, value]) => value > 0), note }
}
