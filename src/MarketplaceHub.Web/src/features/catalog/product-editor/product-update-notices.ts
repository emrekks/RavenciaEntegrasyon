import type { ApiAnswer } from '../../../shared/api/api-answer'
import { appendNotification, productNotificationSubject } from '../../../shared/notifications'

// The product update's answer: the job, and the notices the server raised while queuing it. A product matched to a
// marketplace listing has a listing profile without values of its own; where the update took the product card's value
// instead (Teslimat Süresi, Garanti Süresi), the server says so and the panel keeps it in the notification center.
export type ProductUpdateAccepted = ApiAnswer<'postProductsByIdUpdateJobs'>

type NoticeContext = { productId: string; productName: string; modelCode?: string | null; colour?: string | null; platformCode?: string | null; connectionId: string }

export function recordProductUpdateNotices(accepted: ProductUpdateAccepted | null | undefined, context: NoticeContext) {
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
      subject: productNotificationSubject({ id: context.productId, name: context.productName, modelCode: context.modelCode, colour: context.colour })
    })
  }
  return notices.length
}
