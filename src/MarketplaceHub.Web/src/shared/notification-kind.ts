import { cancelledOrderNoticePrefix, newOrderNoticePrefix, type AppNotification } from './notifications'

/** The bell's three kinds (owner, 27 Dec 2026), one tab each: Sorunlar, Siparişler, Bilgiler. */
export type BellKind = 'PROBLEM' | 'ORDER' | 'INFO'

const keyed = (notification: Pick<AppNotification, 'id' | 'groupKey'>, prefix: string) => notification.id.startsWith(prefix) || !!notification.groupKey?.startsWith(prefix)

/** The server's "Yeni Sipariş" notice: one per store and order read, so it may tell several orders. */
export const isNewOrderNotice = (notification: Pick<AppNotification, 'id' | 'groupKey'>) => keyed(notification, newOrderNoticePrefix)

/** How many orders a "Yeni Sipariş" notice tells: the number in its sentence ("Trendyol'dan 3 yeni sipariş geldi."), else its list. */
export function newOrderCount(notification: Pick<AppNotification, 'message' | 'items'>) {
  return Number(/(\d+) yeni sipariş/u.exec(notification.message)?.[1]) || notification.items?.length || 1
}

/**
 * Which tab a notification belongs to. New and cancelled orders are orders, though a cancellation reads as a warning; anything else
 * that failed or asks for attention (error, warning) is a problem, whatever it is about. The rest is information: what the owner's
 * own work came to, on a return or a customer's question as well (owner, 27 Dec 2026: an accepted return is information).
 */
export function bellKind(notification: Pick<AppNotification, 'id' | 'groupKey' | 'kind'>): BellKind {
  if (keyed(notification, cancelledOrderNoticePrefix) || isNewOrderNotice(notification)) return 'ORDER'
  return notification.kind === 'error' || notification.kind === 'warning' ? 'PROBLEM' : 'INFO'
}
