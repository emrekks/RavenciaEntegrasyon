import type { ApiAnswer } from '../../../shared/api/api-answer'
import { appendNotification, productNotificationSubject } from '../../../shared/notifications'

// The product update's answer: the job, and the notices the server raised while queuing it. A product matched to a
// marketplace listing has a listing profile without values of its own; where the update took the product card's value
// instead (Teslimat Süresi, Garanti Süresi), the server says so and the panel keeps it in the notification center.
export type ProductUpdateAccepted = ApiAnswer<'postProductsByIdUpdateJobs'>

export function recordProductUpdateNotices(accepted: ProductUpdateAccepted | null | undefined, context: { productId: string; productName: string; modelCode?: string | null; platformCode?: string | null; connectionId: string }) {
  const notices = (accepted?.notices ?? []).map(notice => notice.trim()).filter(notice => notice.length > 0)
  for (const message of notices) {
    appendNotification({
      title: 'Ürün Kartındaki Değer Gönderildi',
      message,
      kind: 'info',
      record: true,
      operation: 'Platformlarda Güncelle',
      platformCode: context.platformCode ?? undefined,
      connectionId: context.connectionId,
      jobId: accepted?.jobId,
      subject: productNotificationSubject({ id: context.productId, name: context.productName, modelCode: context.modelCode })
    })
  }
  recordProductUpdateSkippedVariants(accepted, context)
  return notices.length
}

// The variants the update left out of this card (a Hepsiburada variant not on Hepsiburada yet): one warning per reason,
// naming them by their options ("Lacivert / 2XL"), else by stock code. The card's other variants were sent; the job's
// variant list in İşlem Takibi shows the same ones as "Gönderilmedi".
export function skippedVariantLines(skipped: readonly { sku: string; options?: string | null; message: string }[] | null | undefined) {
  const byReason = new Map<string, string[]>()
  for (const variant of skipped ?? []) {
    const reason = variant.message.trim()
    byReason.set(reason, [...(byReason.get(reason) ?? []), variant.options?.trim() || variant.sku])
  }
  return [...byReason].map(([reason, names]) => `${names.join(', ')}: ${reason}`)
}

export function recordProductUpdateSkippedVariants(accepted: { jobId?: string; skippedVariants?: readonly { sku: string; options?: string | null; message: string }[] | null } | null | undefined, context: { productId: string; productName: string; modelCode?: string | null; platformCode?: string | null; connectionId: string }) {
  const lines = skippedVariantLines(accepted?.skippedVariants)
  for (const message of lines) {
    appendNotification({
      title: 'Bazı Varyantlar Gönderilmedi',
      message,
      kind: 'warning',
      record: true,
      operation: 'Platformlarda Güncelle',
      platformCode: context.platformCode ?? undefined,
      connectionId: context.connectionId,
      jobId: accepted?.jobId,
      subject: productNotificationSubject({ id: context.productId, name: context.productName, modelCode: context.modelCode })
    })
  }
  return lines.length
}
