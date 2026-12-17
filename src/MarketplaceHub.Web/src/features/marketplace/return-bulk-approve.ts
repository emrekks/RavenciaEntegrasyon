// Texts and bodies of the bulk return decision: the question asked before the decisions are sent, the body of each return
// and the notice of the start. The decisions themselves run on the server in the background (POST /returns/bulk-actions,
// owner 17 Dec 2026); the server tells their end in one notice of its own.
import type { StockLineRequest } from './return-stock-allocation'

export type BulkApproveScope = { platformCode: string; orderNumber: string; units: number }

/** Distinct orders (per marketplace) and the product units the selected returns approve. */
export function bulkApproveCounts(items: readonly BulkApproveScope[]): { orders: number; units: number } {
  const orders = new Set(items.map(item => `${item.platformCode.toUpperCase()}:${item.orderNumber.trim()}`))
  const units = items.reduce((sum, item) => sum + Math.max(0, item.units), 0)
  return { orders: orders.size, units }
}

/** "2 sipariş ve 3 ürün onaylanacak. Onaylamak istiyor musunuz?" */
export function bulkApproveConfirmText(items: readonly BulkApproveScope[]): string {
  const { orders, units } = bulkApproveCounts(items)
  return `${orders.toLocaleString('tr-TR')} sipariş ve ${units.toLocaleString('tr-TR')} ürün onaylanacak. Onaylamak istiyor musunuz?`
}

/**
 * The decision of one return, the body POST /returns/{id}/actions takes (the bulk request carries it as it is): an approval
 * with the Hepsiburada choice and the units chosen for stock, or a rejection with its reason. No line ids: the decision takes
 * the return's waiting lines, as the instant decision does.
 */
export function bulkDecisionCommand(approving: boolean, input: { finalizedWith: string | null; stockLines: readonly StockLineRequest[]; reasonCode: string; explanation: string }) {
  return approving
    ? { action: 'APPROVE' as const, reasonCode: null, explanation: null, evidenceAssetIds: [] as string[], finalizedWith: input.finalizedWith, stockLines: [...input.stockLines] }
    : { action: 'REJECT' as const, reasonCode: input.reasonCode, explanation: input.explanation.trim(), evidenceAssetIds: [] as string[], finalizedWith: null }
}

export type BulkStartRefusal = { label: string; message: string }
export type BulkStartNotice = { kind: 'info' | 'error'; title: string; message: string }

/**
 * The one notice of the start (owner, 17 Dec 2026: "orda başlatıldı desin"): how many returns went to the background, and the
 * ones refused before anything was queued, by name and reason. The end is the server's own notice.
 */
export function bulkStartNotice(approving: boolean, queued: number, refused: readonly BulkStartRefusal[]): BulkStartNotice {
  const what = approving ? 'Toplu İade Onayı' : 'Toplu İade Reddi'
  const names = refused.map(item => `${item.label} (${item.message.trim().replace(/[.\s]+$/u, '')})`).join(', ')
  if (queued === 0) return { kind: 'error', title: `${what} Başlatılamadı`, message: `Hiçbir iade başlatılamadı: ${names}.` }
  const follow = 'Sonuç bildirimlere gelecek; Bildirimler içindeki Çalışanlar sekmesinden takip edebilirsiniz.'
  if (refused.length === 0) return { kind: 'info', title: `${what} Başlatıldı`, message: `${queued.toLocaleString('tr-TR')} iade arka planda pazaryerine gönderiliyor. ${follow}` }
  const total = queued + refused.length
  const count = (value: number) => value.toLocaleString('tr-TR')
  const message = `${count(total)} iadeden ${count(queued)} tanesi arka planda gönderiliyor; ${count(refused.length)} iade başlatılamadı: ${names}. ${follow}`
  return { kind: 'error', title: `${what} Kısmen Başlatıldı`, message }
}

// One bulk decision sends one write per return. The selection follows the page size (up to 200); a decision is capped so a
// single click never sends hundreds of writes (the server takes at most this many too).
export const bulkDecisionLimit = 50

/** Why the bulk decision buttons are off for this many selected returns; null while the count is within the cap. */
export function bulkDecisionLimitText(selected: number): string | null {
  return selected > bulkDecisionLimit ? `Toplu kararda en çok ${bulkDecisionLimit} iade seçilebilir; ${selected - bulkDecisionLimit} iadenin seçimini kaldırın.` : null
}
