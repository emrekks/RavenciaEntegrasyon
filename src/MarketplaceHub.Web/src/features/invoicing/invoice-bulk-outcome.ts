import { isFinishedEarlier } from '../../shared/idempotency'

// A bulk invoice press ("Toplu Fatura Kes") answers while some invoices are still going (owner, 14 Nov 2026: "2 siparişin
// faturası işlendi: 1 başarılı, 0 başarısız, 1 devam ediyor" and the second one never said how it ended). The pending
// ones are followed by reading their status only; nothing is submitted again, and the title never claims "Kesildi"
// while any is open.
import { resendLeftOpen } from '../../shared/idempotency'

// issued: cut at the provider, its marketplace delivery still going (the server follows it and the bell tells how it ends);
// undelivered: cut, but the marketplace refused it or it stopped for review: "kesildi ama iletilemedi", never "oluşturulamadı";
// unknown: E-Faturam answered a state the panel does not know and the invoice waits for the owner: neither cut nor not cut (L102-1).
export type BulkInvoiceState = 'done' | 'issued' | 'undelivered' | 'failed' | 'unknown' | 'pending'
export type BulkInvoiceFollow = { packageId: string; label: string; invoiceId: string | null; jobId: string | null }
export type BulkInvoiceRead = { state: BulkInvoiceState; reason?: string }

/**
 * A "Fatura Kes" request that failed: whether an invoice may have been cut all the same. Only a refusal the server wrote (a 4xx)
 * says that nothing was, but for "done, answer not kept" (isFinishedEarlier), which the window tells on its own; no answer, a
 * server error, a repeat of a request whose end is not known, or a first attempt without an answer whose resend was refused before the server looked at it (resendLeftOpen) leaves it open. So does a save conflict of the
 * whole request (ApiExceptionHandler): it can come after earlier orders of a bulk press were queued.
 */
export function confirmOutcomeUnknown(reason: unknown) {
  if (isFinishedEarlier(reason)) return false
  const { status, code } = (reason ?? {}) as { status?: unknown; code?: unknown }
  return typeof status !== 'number' || status < 400 || status >= 500 || openEndedConflicts.has(code) || resendLeftOpen(reason)
}
const openEndedConflicts = new Set<unknown>(['IDEMPOTENCY_IN_PROGRESS', 'IDEMPOTENCY_RESULT_UNKNOWN', 'SAVE_CONFLICT_RETRY', 'CONCURRENCY_CONFLICT'])

export type ConfirmedInvoice = { packageId: string; status: string; action: string; message: string; errorCode?: string | null }

const statusUnrecognisedCode = 'REMOTE_STATUS_MAPPING_REQUIRED'
/** The answer of an invoice whose E-Faturam state the panel does not know: final for the panel, its result unknown. */
export const statusUnrecognised = (item: { status: string; errorCode?: string | null }) => item.status === 'UNKNOWN_RESULT' && item.errorCode === statusUnrecognisedCode
export const statusUnrecognisedTitle = 'Fatura Durumu Tanınmadı'
// record: kept in the bell's history though it is no final result (the sentence must be found again after the toast is gone).
export type OpenInvoiceNotice<T> = { text: string; title: string; followed: boolean; record?: boolean; items: T[] }

/** The server's sentence of an invoice with its order's number: "Fatura kesildi…" becomes "#1 nolu siparişin faturası kesildi…". */
export function invoiceSentence(label: string, message: string) {
  return /^Fatura (kesildi|kesilmiş|E-Faturam)/u.test(message) ? `${label} nolu siparişin faturası ${message.replace(/^Fatura /u, '')}` : `${label} nolu sipariş: ${message}`
}

/**
 * The invoices of a "Fatura Kes" answer that are not final yet, told by how they really stand (16 Dec 2026): sent to E-Faturam
 * (SUBMITTED), maybe cut and being checked (UNKNOWN_RESULT), not cut yet and tried again (QUEUED with the reason of the try that
 * failed), cut long ago and only waiting for its delivery (QUEUED, DELIVERY_ONLY), or waiting for its turn (the rest of QUEUED).
 * Each one that may be cut or failed a try is named; the others are counted when there are several.
 */
export function openInvoiceNotices<T extends ConfirmedInvoice>(items: readonly T[], label: (item: T) => string): Array<OpenInvoiceNotice<T>> {
  const queued = items.filter(item => item.status === 'QUEUED')
  const named = (group: T[], title: string) => group.map(item => ({ text: invoiceSentence(label(item), item.message), title, followed: true, items: [item] }))
  const counted = (group: T[], title: string, followed: boolean, text: (whose: string) => string) =>
    group.length ? [{ text: text(group.length === 1 ? `${label(group[0])} nolu siparişin faturası` : `${group.length} siparişin faturası`), title, followed, items: group }] : []
  const submitted = items.filter(item => item.status === 'SUBMITTED')
  const submittedTitle = 'Fatura Gönderildi, Sonucu Bekleniyor'
  return [
    ...(submitted.length === 1 ? named(submitted, submittedTitle) : counted(submitted, submittedTitle, true, whose => `${whose} E-Faturam'a gönderildi; sonucu bekleniyor.`)),
    ...named(items.filter(item => item.status === 'UNKNOWN_RESULT'), 'Fatura Sonucu Kontrol Ediliyor')
      .map(notice => ({ ...notice, record: true, ...(statusUnrecognised(notice.items[0]) ? { title: statusUnrecognisedTitle, followed: false } : {}) })),
    ...named(queued.filter(item => item.errorCode && item.action !== 'DELIVERY_ONLY'), 'Fatura Henüz Kesilmedi'),
    ...counted(queued.filter(item => item.action === 'DELIVERY_ONLY'), 'Fatura İletimi Sırada', false, whose => `${whose} zaten kesilmiş; pazaryerine iletimi sıraya alındı.`),
    ...counted(queued.filter(item => !item.errorCode && item.action !== 'DELIVERY_ONLY'), 'Fatura Sıraya Alındı', false, whose => `${whose} sıraya alındı; arka planda kesilecek. İlerlemeyi İşlem Takibi’nde görebilirsiniz.`)
  ]
}

const failedStatuses = new Set(['FAILED', 'BLOCKED', 'VALIDATION_FAILED', 'PREVIEW_STALE', 'CONFLICT', 'REJECTED', 'MANUAL_REVIEW', 'CANCELLED', 'CANCELLED_LOCAL'])

/**
 * An invoice read: COMPLETED is done; accepted or on its way to the marketplace is issued; a refused delivery, or a review
 * of an invoice the provider holds (issuedAtProvider: the server's own rule, its provider reference, never the invoice
 * number), is undelivered, unless E-Faturam's state itself was not recognised (unknown); another failure status is failed; anything else is still going.
 */
export function invoiceReadState(status: string | null | undefined, reason?: string | null, issuedAtProvider?: boolean | null, errorCode?: string | null): BulkInvoiceRead {
  const code = status?.trim().toUpperCase() ?? ''
  if (code === 'MANUAL_REVIEW' && errorCode === statusUnrecognisedCode) return { state: 'unknown', reason: reason?.trim() || undefined }
  if (code === 'COMPLETED') return { state: 'done' }
  if (code === 'ACCEPTED' || code === 'MARKETPLACE_PENDING') return { state: 'issued' }
  if (code === 'MARKETPLACE_FAILED' || (code === 'MANUAL_REVIEW' && issuedAtProvider)) return { state: 'undelivered', reason: reason?.trim() || undefined }
  if (failedStatuses.has(code)) return { state: 'failed', reason: reason?.trim() || undefined }
  return { state: 'pending' }
}

/** A background job read (a queued invoice): SUCCEEDED is done, a stopped job is failed, the rest is still going. */
export function jobReadState(status: string | null | undefined, reason?: string | null): BulkInvoiceRead {
  const code = status?.trim().toUpperCase() ?? ''
  if (code === 'SUCCEEDED') return { state: 'done' }
  if (['BLOCKED', 'DEAD', 'CANCELLED', 'MANUAL_REVIEW'].includes(code)) return { state: 'failed', reason: reason?.trim() || undefined }
  return { state: 'pending' }
}

export type BulkInvoiceNotice = { title: string; text: string; kind: 'success' | 'error' | 'info' | 'pending' }

type BulkInvoiceIssue = { label: string; reason?: string }

const issueDetail = (items: ReadonlyArray<BulkInvoiceIssue>) => {
  const reasons = [...new Set(items.map(item => item.reason).filter((reason): reason is string => Boolean(reason)))].slice(0, 2).join('; ')
  const names = items.slice(0, 3).map(item => item.label).join(', ') + (items.length > 3 ? ` ve ${items.length - 3} sipariş daha` : '')
  return `${names}${reasons ? `: ${reasons}` : ''}`
}

/**
 * The one notice of a bulk press by what is known: still open is pending (stays until final), then the final result.
 * succeeded counts the invoices cut (delivered or on their way); undelivered the ones cut whose delivery failed, which are
 * never counted as "kesilemedi"; unknown the ones whose E-Faturam state was not recognised, counted as neither.
 */
export function bulkInvoiceNotice(total: number, succeeded: number, failures: ReadonlyArray<BulkInvoiceIssue>, pending: number, undelivered: ReadonlyArray<BulkInvoiceIssue> = [], unknown: ReadonlyArray<BulkInvoiceIssue> = []): BulkInvoiceNotice {
  const cut = succeeded + undelivered.length
  if (pending > 0) {
    const parts = [
      cut ? `${cut} kesildi` : '', undelivered.length ? `${undelivered.length} iletilemedi` : '', failures.length ? `${failures.length} kesilemedi` : '', unknown.length ? `${unknown.length} sonucu bilinmiyor` : '', `${pending} devam ediyor`
    ].filter(Boolean)
    return { title: 'Toplu Fatura Gönderiliyor', text: `${total} siparişin faturası: ${parts.join(', ')}; sonuç gelince burada güncellenecek.`, kind: 'pending' }
  }
  if (!failures.length && !undelivered.length && !unknown.length) return { title: 'Toplu Fatura Kesildi', text: `${total} siparişin faturası kesildi.`, kind: 'success' }
  const parts = [
    failures.length ? `${failures.length} kesilemedi — ${issueDetail(failures)}` : '',
    undelivered.length ? `${undelivered.length} kesildi ama pazaryerine iletilemedi — ${issueDetail(undelivered)}` : '',
    unknown.length ? `${unknown.length} sonucu bilinmiyor — ${issueDetail(unknown)}` : ''
  ].filter(Boolean)
  if (unknown.length) return {
    title: 'Toplu Faturada Sonucu Bilinmeyen Var',
    text: [cut ? `${cut} kesildi` : '', ...parts].filter(Boolean).join('; '),
    kind: failures.length || undelivered.length ? 'error' : 'info'
  }
  return {
    title: !failures.length ? 'Toplu Fatura Kesildi, Bir Kısmı İletilemedi' : cut ? 'Toplu Fatura Kısmen Kesildi' : 'Toplu Fatura Kesilemedi',
    text: !failures.length ? `${cut} kesildi; ${parts.join('; ')}`
      : cut ? `${cut} kesildi, ${parts.join('; ')}` : `${failures.length} siparişin faturası kesilemedi — ${issueDetail(failures)}`,
    kind: 'error'
  }
}

export type FollowInvoiceOptions = { pollMs?: number; slowPollMs?: number; fastForMs?: number; maxMs?: number; sleep?: (ms: number) => Promise<void>; now?: () => number }

/**
 * Reads the pending invoices until each is final, quickly at first and then slowly, up to maxMs. Calls onSettled once per
 * invoice as it ends; what is still open at the end comes back (unknown stays unknown).
 */
export async function followPendingInvoices(
  pending: readonly BulkInvoiceFollow[],
  read: (item: BulkInvoiceFollow) => Promise<BulkInvoiceRead>,
  onSettled: (item: BulkInvoiceFollow, result: BulkInvoiceRead) => void,
  options: FollowInvoiceOptions = {}
) {
  const sleep = options.sleep ?? ((ms: number) => new Promise<void>(resolve => setTimeout(resolve, ms)))
  const now = options.now ?? Date.now
  const started = now()
  const open = new Map(pending.map(item => [item.packageId, item]))
  while (open.size) {
    const elapsed = now() - started
    if (elapsed >= (options.maxMs ?? 10 * 60_000)) break
    await sleep(elapsed >= (options.fastForMs ?? 60_000) ? options.slowPollMs ?? 10_000 : options.pollMs ?? 2_000)
    await Promise.all([...open.values()].map(async item => {
      // A failed read counts as not known yet.
      const result = await read(item).catch((): BulkInvoiceRead => ({ state: 'pending' }))
      if (result.state === 'pending') return
      open.delete(item.packageId)
      onSettled(item, result)
    }))
  }
  return [...open.values()]
}
