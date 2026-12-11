// The structured form of a multi-marketplace result (the toast after Kaydet / Yayınla / Güncelle): one block per
// marketplace, short rows, and what is long (variant names, the marketplace's own sentence) behind a toggle.
// The toast's `lines` stay the full sentences (notification history, other readers); this is only how it is drawn.

/** What reached the marketplace: on its way, only part of it, or nothing. A block with nothing to send has no status. */
export type ToastReportStatus = 'sending' | 'partial' | 'not-sent' | 'done' | 'review'

export const toastReportStatusLabels: Record<ToastReportStatus, string> = {
  sending: 'Gönderiliyor',
  partial: 'Kısmen',
  'not-sent': 'Gönderilmedi',
  done: 'Tamamlandı',
  review: 'İnceleme Bekliyor'
}

/** The tone of a status badge (the shared `rv-badge-*` classes). */
export const toastReportStatusTones: Record<ToastReportStatus, 'info' | 'warning' | 'danger' | 'success'> = {
  sending: 'info',
  partial: 'warning',
  'not-sent': 'danger',
  done: 'success',
  review: 'warning'
}

export type ToastReportRow = {
  /** One short line ("6 varyant atlandı: Hepsiburada'da henüz yok"). */
  text: string
  /** What to do about it, on its own short line ("Önce Yayınla ile gönderin"). */
  hint?: string
  /** What the row is about (variants, colours, values) and the name of that list in the toggle ("Varyantları"). */
  items?: readonly string[]
  itemsLabel?: string
  /** The long sentence (the marketplace's own words, the full phrase): shown when the row is opened. */
  detail?: string
}

export type ToastReportBlock = {
  name: string
  status?: ToastReportStatus
  rows: readonly ToastReportRow[]
}

export type ToastReport = {
  /** Lines that belong to no marketplace (what was saved, a stock warning). */
  notes: readonly string[]
  blocks: readonly ToastReportBlock[]
}

/** Whether a row has anything behind its toggle. */
export const rowHasMore = (row: ToastReportRow) => Boolean(row.items?.length || row.detail)

/** The toggle's text: "Varyantları Göster" / "Varyantları Gizle"; a row with only a long sentence says "Ayrıntıyı". */
export const rowToggleLabel = (row: ToastReportRow, open: boolean) => `${row.items?.length ? row.itemsLabel ?? 'Ayrıntıyı' : 'Ayrıntıyı'} ${open ? 'Gizle' : 'Göster'}`
