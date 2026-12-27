import { notificationCategory } from './notification-center'
import { cancelledOrderNoticePrefix, newOrderNoticePrefix, type AppNotification } from './notifications'

/** The bell's three kinds (owner, 27 Dec 2026), one tab each: Sorunlar, Siparişler, Bilgiler. */
export type BellKind = 'PROBLEM' | 'ORDER' | 'INFO'
type Sorted = Pick<AppNotification, 'id' | 'groupKey' | 'kind' | 'title' | 'operation' | 'subject' | 'items' | 'href'>

const keyed = (notification: Pick<AppNotification, 'id' | 'groupKey'>, prefix: string) => notification.id.startsWith(prefix) || !!notification.groupKey?.startsWith(prefix)

/** The server's "Yeni Sipariş" notice: one per store and order read, so it may tell several orders. */
export const isNewOrderNotice = (notification: Pick<AppNotification, 'id' | 'groupKey'>) => keyed(notification, newOrderNoticePrefix)

/** How many orders a "Yeni Sipariş" notice tells: the number in its sentence ("Trendyol'dan 3 yeni sipariş geldi."), else its list. */
export function newOrderCount(notification: Pick<AppNotification, 'message' | 'items'>) {
  return Number(/(\d+) yeni sipariş/u.exec(notification.message)?.[1]) || notification.items?.length || 1
}

/**
 * Which tab a notification belongs to. A cancelled order is an order, though it reads as a warning; anything else that failed or
 * asks for attention (error, warning) is a problem, whatever it is about. New orders, and what became of a return or a customer's
 * question, are orders. The rest is information: a record's own finished work (an order taken into work, a label), and an invoice's
 * result also when the record it names is an order or a return.
 */
export function bellKind(notification: Sorted): BellKind {
  if (keyed(notification, cancelledOrderNoticePrefix)) return 'ORDER'
  if (notification.kind === 'error' || notification.kind === 'warning') return 'PROBLEM'
  if (isNewOrderNotice(notification)) return 'ORDER'
  const category = notificationCategory(notification)
  if (category !== 'RETURN' && category !== 'QUESTION') return 'INFO'
  return /fatura/u.test(`${notification.title ?? ''} ${notification.operation ?? ''}`.toLocaleLowerCase('tr-TR')) ? 'INFO' : 'ORDER'
}
