import { useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import type { ApiAnswer } from '../../shared/api/api-answer'
import { hubApi } from '../../shared/api'
import { queryKeys } from '../../shared/api/query-keys'
import { newIdempotencyKey } from '../../shared/idempotency'
import { Modal, UiIcon } from '../../shared/components'
import { RowTip } from '../../shared/components/RowTip'
import { formatIstanbul } from '../../shared/format-date'
import { reviewMarkConfirmationText, reviewReasonLabel } from './invoice-review-copy'
import { messageOf } from '../../shared/message-of'

// Faturalar › İncelenecekler: "Çözüldü Olarak İşaretle" (one row or the selected ones) and "İşareti Kaldır". The owner's
// statement only: the invoice, its retries and anything sent to E-Faturam or a marketplace stay as they are.
// Each row goes with the situation (reviewKey) the owner saw: a row that moved on since is not marked.
export type ReviewMarkRow = { packageId: string; orderNumber: string; reviewReason?: string | null; reviewKey?: string | null; invoiceErrorCode?: string | null }
type Feedback = (message: string, kind: 'success' | 'error' | 'info') => void

function useInvalidateWorkspace() {
  const client = useQueryClient()
  return () => Promise.all([client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspacePage() }), client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspaceSummary() })])
}

/** The answer of a mark request in the owner's words: what was marked, what moved on since he looked, what needed nothing. */
export function reviewMarkFeedback(result: { marked: number; skipped: number; changed?: number }): [string, 'success' | 'info'] {
  const parts = [`${result.marked} satır çözüldü olarak işaretlendi.`]
  if (result.changed) parts.push(`${result.changed} satırın durumu değişti, yeniden bakın; işaretlenmedi.`)
  if (result.skipped) parts.push(`${result.skipped} satırın incelenecek bir durumu kalmadığı için işaretlenmedi.`)
  if (!result.changed && !result.skipped) parts.push('Fatura durumu değişmedi.')
  return [parts.join(' '), result.changed || result.skipped ? 'info' : 'success']
}

export function InvoiceReviewMarkModal({ rows, onClose, onDone, onFeedback }: { rows: ReviewMarkRow[]; onClose: () => void; onDone: () => void; onFeedback: Feedback }) {
  const [note, setNote] = useState('')
  const invalidate = useInvalidateWorkspace()
  const mark = useMutation({
    mutationFn: () => hubApi<ApiAnswer<'postInvoiceWorkspaceReviewMarks'>>(
      '/invoice-workspace/review-marks',
      { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey('invoice-review-mark') }, body: JSON.stringify({ items: rows.map(row => ({ packageId: row.packageId, reviewKey: row.reviewKey ?? null })), note: note.trim() || null }) }
    ),
    onSuccess: async result => {
      onFeedback(...reviewMarkFeedback(result))
      await invalidate()
      onDone()
    },
    onError: error => onFeedback(messageOf(error, 'Satırlar işaretlenemedi.'), 'error')
  })
  const single = rows.length === 1 ? rows[0] : null
  return <Modal open title="Çözüldü Olarak İşaretle" className="invoice-confirm-modal invoice-review-mark-modal" onClose={onClose}
    description={single ? `${single.orderNumber} siparişi (${reviewReasonLabel(single.reviewReason, single.invoiceErrorCode)}) çözüldü olarak işaretlensin mi?` : `${rows.length} satır çözüldü olarak işaretlensin mi?`}
    footer={
      <>
        <button type="button" className="secondary" onClick={onClose} disabled={mark.isPending}>Vazgeç</button>
        <button type="button" className="primary" onClick={() => mark.mutate()} disabled={mark.isPending}>{mark.isPending ? 'İşaretleniyor…' : 'Çözüldü Olarak İşaretle'}</button>
      </>
    }>
    <p className="invoice-confirm-note is-primary"><UiIcon name="alert" />{reviewMarkConfirmationText}</p>
    <label className="invoice-review-mark-field"><span>Not (İsteğe Bağlı)</span><textarea maxLength={280} rows={3} value={note} onChange={event => setNote(event.target.value)} placeholder="Örn. İade faturasını E-Faturam portalında kestim." /></label>
  </Modal>
}

export function useClearReviewMarks(onFeedback: Feedback) {
  const invalidate = useInvalidateWorkspace()
  return useMutation({
    mutationFn: (packageIds: string[]) => hubApi<ApiAnswer<'postInvoiceWorkspaceReviewMarksClear'>>(
      '/invoice-workspace/review-marks/clear',
      { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey('invoice-review-clear') }, body: JSON.stringify({ packageIds }) }
    ),
    onSuccess: async result => { onFeedback(`${result.cleared} satırın işareti kaldırıldı; satır yeniden İncelenecekler'de.`, 'info'); await invalidate() },
    onError: error => onFeedback(messageOf(error, 'İşaret kaldırılamadı.'), 'error')
  })
}

/** Why the row is in İncelenecekler: one visible line; the full why and what to do open from it (hover, focus or a tap). */
export function ReviewReasonLine({ reason, help, code }: { reason: string; help?: string | null; code?: string | null }) {
  const label = reviewReasonLabel(reason, code)
  return help
    ? <RowTip tip={help} named className="invoice-review-reason">{label}</RowTip>
    : <span className="invoice-review-reason">{label}</span>
}

/** The quiet lines of a row marked handled (at most two in the narrow column: "Çözüldü İşaretlendi", then the day and by
 *  whom, cut with an ellipsis); who and the owner's note open from it (hover, focus or a tap). */
export function ReviewMarkLine({ mark }: { mark: { markedAt: string; markedByName?: string | null; note?: string | null } }) {
  const day = formatIstanbul(mark.markedAt, { day: '2-digit', month: '2-digit', year: 'numeric' })
  const tip = [`Çözüldü olarak işaretlendi: ${day}${mark.markedByName ? `, ${mark.markedByName}` : ''}.`, mark.note ? `Not: ${mark.note}` : null].filter(Boolean).join(' ')
  return <RowTip tip={tip} named className="invoice-review-mark-line"><span>Çözüldü İşaretlendi</span><span className="invoice-review-mark-who">{day}{mark.markedByName ? `, ${mark.markedByName}` : ''}</span></RowTip>
}
