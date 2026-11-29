import { useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import type { ApiAnswer } from '../../shared/api/api-answer'
import { hubApi } from '../../shared/api'
import { queryKeys } from '../../shared/api/query-keys'
import { newIdempotencyKey } from '../../shared/idempotency'
import { Modal, UiIcon } from '../../shared/components'
import { formatIstanbul } from '../../shared/format-date'
import { reviewMarkConfirmationText, reviewReasonLabel } from './invoice-review-copy'

// Faturalar › İncelenecekler: "Çözüldü Olarak İşaretle" (one row or the selected ones) and "İşareti Kaldır". The owner's
// statement only: the invoice, its retries and anything sent to E-Faturam or a marketplace stay as they are.
export type ReviewMarkRow = { packageId: string; orderNumber: string; reviewReason?: string | null }
type Feedback = (message: string, kind: 'success' | 'error' | 'info') => void

function useInvalidateWorkspace() {
  const client = useQueryClient()
  return () => Promise.all([client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspacePage() }), client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspaceSummary() })])
}

export function InvoiceReviewMarkModal({ rows, onClose, onDone, onFeedback }: { rows: ReviewMarkRow[]; onClose: () => void; onDone: () => void; onFeedback: Feedback }) {
  const [note, setNote] = useState('')
  const invalidate = useInvalidateWorkspace()
  const mark = useMutation({
    mutationFn: () => hubApi<ApiAnswer<'postInvoiceWorkspaceReviewMarks'>>('/invoice-workspace/review-marks', { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey('invoice-review-mark') }, body: JSON.stringify({ packageIds: rows.map(row => row.packageId), note: note.trim() || null }) }),
    onSuccess: async result => {
      onFeedback(result.skipped > 0
        ? `${result.marked} satır çözüldü olarak işaretlendi; ${result.skipped} satırın incelenecek bir durumu kalmadığı için işaretlenmedi.`
        : `${result.marked} satır çözüldü olarak işaretlendi. Fatura durumu değişmedi.`, 'success')
      await invalidate()
      onDone()
    },
    onError: error => onFeedback(error instanceof Error ? error.message : 'Satırlar işaretlenemedi.', 'error')
  })
  const single = rows.length === 1 ? rows[0] : null
  return <Modal open title="Çözüldü Olarak İşaretle" className="invoice-confirm-modal invoice-review-mark-modal" onClose={onClose}
    description={single ? `${single.orderNumber} siparişi (${reviewReasonLabel(single.reviewReason)}) çözüldü olarak işaretlensin mi?` : `${rows.length} satır çözüldü olarak işaretlensin mi?`}
    footer={<><button type="button" className="secondary" onClick={onClose} disabled={mark.isPending}>Vazgeç</button><button type="button" className="primary" onClick={() => mark.mutate()} disabled={mark.isPending}>{mark.isPending ? 'İşaretleniyor…' : 'Çözüldü Olarak İşaretle'}</button></>}>
    <p className="invoice-confirm-note is-primary"><UiIcon name="alert" />{reviewMarkConfirmationText}</p>
    <label className="invoice-review-mark-field"><span>Not (İsteğe Bağlı)</span><textarea maxLength={280} rows={3} value={note} onChange={event => setNote(event.target.value)} placeholder="Örn. İade faturasını E-Faturam portalında kestim." /></label>
  </Modal>
}

export function useClearReviewMarks(onFeedback: Feedback) {
  const invalidate = useInvalidateWorkspace()
  return useMutation({
    mutationFn: (packageIds: string[]) => hubApi<ApiAnswer<'postInvoiceWorkspaceReviewMarksClear'>>('/invoice-workspace/review-marks/clear', { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey('invoice-review-clear') }, body: JSON.stringify({ packageIds }) }),
    onSuccess: async result => { onFeedback(`${result.cleared} satırın işareti kaldırıldı; satır yeniden İncelenecekler'de.`, 'info'); await invalidate() },
    onError: error => onFeedback(error instanceof Error ? error.message : 'İşaret kaldırılamadı.', 'error')
  })
}

/** The quiet line of a row marked handled: when and by whom (and the note on hover). */
export function ReviewMarkLine({ mark }: { mark: { markedAt: string; markedByName?: string | null; note?: string | null } }) {
  return <small className="invoice-review-mark-line" title={mark.note ?? undefined}>Çözüldü Olarak İşaretlendi · {formatIstanbul(mark.markedAt, { day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' })}{mark.markedByName ? ` · ${mark.markedByName}` : ''}</small>
}
