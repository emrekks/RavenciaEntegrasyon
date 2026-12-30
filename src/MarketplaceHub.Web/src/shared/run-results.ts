// The records of one ended (or running) background run as the opened notice lists them: a tab per outcome with its count, the problems
// first, and each record in the panel's words. Where an invoice stands is read when the notice is opened (BackgroundRunInvoiceView): the
// notice itself keeps what the run came to, and an invoice it could not issue may have been issued since.
import type { BackgroundRunDetail } from './background-runs'
import { formatDateTime } from './format-date'
import { formatMoney } from './format-money'
import { backgroundRunPrefix } from './notifications'

export type RunItem = BackgroundRunDetail['items'][number]
export type RunGroup = 'failed' | 'check' | 'running' | 'closed' | 'done'
export type RunFact = { label: string; value: string }
export type RunRow = {
  id: string; group: RunGroup; number: string; platformCode: string | null; amount: string | null; result: string; settledLater: boolean
  facts: RunFact[]; links: { label: string; href: string }[]
}

/** The tabs in the order the rows come: what waits for the owner first. */
export const runGroups: readonly { group: RunGroup; label: string }[] = [
  { group: 'failed', label: 'Başarısız' }, { group: 'check', label: 'Kontrol Gerekli' }, { group: 'running', label: 'Sürüyor' }, { group: 'closed', label: 'Kapanan' }, { group: 'done', label: 'Başarılı' }
]

// InvoiceRunOutcomes on the server; an outcome this build does not know is one to look at, never a success.
const invoiceOutcomes: Record<string, [RunGroup, string]> = {
  ISSUING: ['running', 'Kesiliyor'], AWAITING_PROVIDER: ['running', 'E-Faturam Onayı Bekleniyor'], DELIVERING: ['running', 'Pazaryerine İletiliyor'], DELIVERED: ['done', 'Kesildi ve İletildi'],
  NOT_ISSUED: ['failed', 'Kesilmedi'], ISSUED_NOT_DELIVERED: ['failed', 'Kesildi, İletilemedi'], BUYER_REJECTED: ['check', 'Alıcı Reddetti'], ADJUSTMENT_REQUIRED: ['check', 'Düzeltme Gerekli'],
  CANCELLING: ['check', 'İptal Sonucu Bekleniyor'], CANCELLATION_REJECTED: ['check', 'İptal Reddedildi'], CANCELLED: ['closed', 'Fatura İptal Edildi'],
  MANUAL_DOCUMENT: ['closed', 'Manuel Fatura Eklendi'], NO_INVOICE_DUE: ['closed', 'Fatura Gerekmiyor'], WITHDRAWN: ['check', 'Kayıt İptal Edildi'], DELIVERY_UNCONFIRMED: ['check', 'Kesildi, İletim Doğrulanmadı'],
  UNKNOWN: ['check', 'Sonucu Belirsiz']
}
const returnStatuses: Record<string, [RunGroup, string]> = {
  SUCCEEDED: ['done', 'Tamamlandı'], FAILED: ['failed', 'Tamamlanamadı'], UNKNOWN: ['check', 'Sonucu Doğrulanıyor'], RUNNING: ['running', 'Gönderiliyor'], QUEUED: ['running', 'Sırada']
}
const decisions: Record<string, string> = { RETURN_BULK_APPROVE: 'Kabul Edildi', RETURN_BULK_REJECT: 'Reddedildi' }

/** The run a "background-run:{id}" notice ends, by the notice's key; null: another notice. */
export function noticeRunId(noticeKey: string): string | null {
  const id = noticeKey.startsWith(backgroundRunPrefix) ? noticeKey.slice(backgroundRunPrefix.length) : ''
  return /^[0-9a-z-]{8,40}$/iu.test(id) ? id : null
}

const fact = (label: string, value: string | null | undefined): RunFact[] => value ? [{ label, value }] : []
const jobLink = (jobId: string | null | undefined) => jobId ? [{ label: 'İşe Git', href: `/jobs?ara=${encodeURIComponent(jobId)}` }] : []

function invoiceRow(item: RunItem, invoice: NonNullable<RunItem['invoice']>): RunRow {
  const number = item.label.replace(/^#/u, '')
  const [group, words] = invoiceOutcomes[invoice.outcome] ?? invoiceOutcomes.UNKNOWN
  const closed = Boolean(invoice.markedAt) && group !== 'done' && group !== 'running'
  const query = encodeURIComponent(number)
  return {
    id: item.id, group: closed ? 'closed' : group, number, platformCode: item.platformCode ?? null, settledLater: invoice.settledLater,
    amount: invoice.amount === null || invoice.amount === undefined ? null : formatMoney(invoice.amount, invoice.currency),
    result: invoice.settledLater ? 'Sonradan Çözüldü' : words,
    facts: [
      ...(invoice.settledLater ? [{ label: 'Şimdi', value: 'Fatura kesildi ve pazaryerine iletildi.' }, ...fact('İlk Denemede', invoice.firstReason ?? item.message)] : []),
      // The label already says "Neden": the reasons table's own "Neden:" inside the sentence is not repeated.
      ...fact('Neden', invoice.reason?.replace(/ (?:Son neden|Neden): /u, ' ')),
      ...(closed ? [{ label: 'Çözüldü', value: `${formatDateTime(invoice.markedAt!)} tarihinde çözüldü olarak işaretlendi.` }] : fact('Ne Yapmalı', invoice.nextStep)),
      ...fact('Fatura No', invoice.invoiceNumber),
      ...fact('Kesim Zamanı', invoice.issuedAt ? formatDateTime(invoice.issuedAt) : null)
    ],
    links: [{ label: 'Faturaya Git', href: `/invoices?tab=ALL&q=${query}` }, ...jobLink(item.jobId), { label: 'Siparişe Git', href: `/orders?search=${query}` }]
  }
}

function returnRow(item: RunItem, kind: string): RunRow {
  const [group, words] = returnStatuses[item.status] ?? returnStatuses.UNKNOWN
  return {
    id: item.id, group, number: item.label.replace(/^#/u, ''), platformCode: item.platformCode ?? null, amount: null, settledLater: false,
    result: group === 'done' ? decisions[kind] ?? words : words,
    facts: [...fact(group === 'done' ? 'Sonuç' : 'Neden', item.message), ...fact('Zaman', item.completedAt ? formatDateTime(item.completedAt) : null)],
    links: [{ label: 'İadeye Git', href: `/returns/${encodeURIComponent(item.subjectId)}` }, ...jobLink(item.jobId)]
  }
}

/** The run's records, problems first, then the ones settled after the run; the server's own order inside each. */
export function runRows(detail: BackgroundRunDetail): RunRow[] {
  const rows = detail.items.map(item => item.invoice ? invoiceRow(item, item.invoice) : returnRow(item, detail.run.kind))
  return runGroups.flatMap(({ group }) => rows.filter(row => row.group === group).sort((left, right) => Number(right.settledLater) - Number(left.settledLater)))
}

/** What changed since the notice was written, in one sentence; null: nothing did. */
export function settledSentence(rows: readonly RunRow[]): string | null {
  const settled = rows.filter(row => row.settledLater).length
  if (!settled) return null
  const finished = rows.every(row => row.group === 'done' || row.group === 'closed')
  return `${settled} fatura sonradan tamamlandı${finished ? '; bekleyen sorun yok.' : '.'}`
}
