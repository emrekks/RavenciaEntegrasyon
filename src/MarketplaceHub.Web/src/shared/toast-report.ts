// The structured form of a multi-marketplace result (the toast after Kaydet / Yayınla / Güncelle): one block per
// marketplace, short rows, and what is long (variant names, the marketplace's own sentence) behind a toggle.
// The toast's `lines` stay the full sentences (notification history, other readers); this is only how it is drawn.

/** What reached the marketplace: on its way, only part of it, or nothing. A block with nothing to send has no status. */
/** reported: Hepsiburada reported a refusal the panel reads again (ProductJobService.HepsiburadaLateRead); not proven unsent. */
export type ToastReportStatus = 'sending' | 'partial' | 'not-sent' | 'done' | 'review' | 'reported'

export const toastReportStatusLabels: Record<ToastReportStatus, string> = {
  sending: 'Gönderiliyor',
  partial: 'Kısmen',
  'not-sent': 'Gönderilmedi',
  done: 'Tamamlandı',
  review: 'İnceleme Bekliyor',
  reported: 'Ret Bildirdi'
}

/** The tone of a status badge (the shared `rv-badge-*` classes). */
export const toastReportStatusTones: Record<ToastReportStatus, 'info' | 'warning' | 'danger' | 'success'> = {
  sending: 'info',
  partial: 'warning',
  'not-sent': 'danger',
  done: 'success',
  review: 'warning',
  reported: 'warning'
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

/** A notification's result over several marketplaces as the toast drew it (one block per marketplace); the history draws it the same way and the sentence stays the message. */
export type ToastReportCarrier = { report?: ToastReport }

const reportStatuses = new Set<string>(Object.keys(toastReportStatusLabels))
const text = (value: unknown, max: number) => typeof value === 'string' && value.trim() ? value.trim().slice(0, max) : undefined

/**
 * A stored report as far as it is well formed (the notification history and the center keep the toast's report): a block
 * without a name or rows, or a row without text, is left out; nothing is made up. Undefined when nothing is left.
 */
export function readToastReport(value: unknown): ToastReport | undefined {
  if (!value || typeof value !== 'object') return undefined
  const raw = value as { notes?: unknown; blocks?: unknown }
  if (!Array.isArray(raw.blocks)) return undefined
  const blocks = raw.blocks.slice(0, 20).flatMap((entry): ToastReportBlock[] => {
    if (!entry || typeof entry !== 'object') return []
    const block = entry as { name?: unknown; status?: unknown; rows?: unknown }
    const name = text(block.name, 80)
    if (!name || !Array.isArray(block.rows)) return []
    const rows = block.rows.slice(0, 30).flatMap((item): ToastReportRow[] => {
      if (!item || typeof item !== 'object') return []
      const row = item as Record<string, unknown>
      const rowText = text(row.text, 400)
      if (!rowText) return []
      const items = Array.isArray(row.items) ? row.items.flatMap(entry => text(entry, 120) ?? []).slice(0, 100) : []
      return [{ text: rowText, hint: text(row.hint, 400), items: items.length ? items : undefined, itemsLabel: text(row.itemsLabel, 40), detail: text(row.detail, 2000) }]
    })
    if (!rows.length) return []
    const status = typeof block.status === 'string' && reportStatuses.has(block.status) ? block.status as ToastReportStatus : undefined
    return [{ name, status, rows }]
  })
  if (!blocks.length) return undefined
  const notes = Array.isArray(raw.notes) ? raw.notes.flatMap(note => text(note, 600) ?? []).slice(0, 10) : []
  return { notes, blocks }
}

/** One line for a list: each marketplace with its status ("Trendyol: Gönderiliyor · Shopify: Gönderilmedi"). */
export function toastReportSummary(report: ToastReport) {
  return report.blocks.map(block => block.status ? `${block.name}: ${toastReportStatusLabels[block.status]}` : block.name).join(' · ')
}
