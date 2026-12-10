import { formatIstanbul } from '../../../shared/format-date'
import { onHoldOrderStatusText, overdueShipmentDays, overdueShipmentHours } from '../order-delivery-presentation'
import { orderDisplayShipment, remainingText, usableShipmentDueAt, type Order } from '../shared'

// What the delivery line says. The ring and the due line branch on `kind`, never on the label text, so a label's
// wording or casing can change without silently dropping the "kaldı" suffix, the red class or the shipped note.
export type DeliveryKind = 'cancelled' | 'delivered' | 'status' | 'shipping' | 'late' | 'remaining'
export type DeliveryInfo = { kind: DeliveryKind; label: string; value: string; note: string | null; overdue: boolean; lateDays?: number; lateHours?: number }

function longDate(value: string) { return formatIstanbul(new Date(value), { day: '2-digit', month: 'long', year: 'numeric', hour: '2-digit', minute: '2-digit' }) }

// A parcel the carrier could not deliver and brought back (Trendyol UnDeliveredAndReturned), as opposed to a return the
// customer started: the order says "Teslim Edilemedi" and "İade Döndü" instead of "İade Edildi" (owner, 17 Nov 2026).
// The same test as the server's Teslim Edilemedi tab (OrderQueryService.UndeliveredReturnInDatabase): RETURNED with a
// line or package whose raw status, upper-cased, is UNDELIVEREDANDRETURNED.
export function undeliveredReturn(item: Pick<Order, 'derivedStatus' | 'packages' | 'lines'>) {
  if (item.derivedStatus !== 'RETURNED') return false
  const raw = [...(item.packages ?? []).map(value => value.rawStatus), ...(item.lines ?? []).map(value => value.rawStatus)]
  return raw.some(status => (status ?? '').toUpperCase() === 'UNDELIVEREDANDRETURNED')
}

export function deliveryText(item: Order): DeliveryInfo {
  const shipment = orderDisplayShipment(item)
  const rawStatuses = [...(item.packages ?? []).map(value => value.rawStatus), ...(item.lines ?? []).map(value => value.rawStatus)]
  if (item.derivedStatus === 'CANCELLED') return { kind: 'cancelled', label: 'İptal Tarihi', value: shipment?.statusOccurredAt ? longDate(shipment.statusOccurredAt) : 'İptal zamanı bekleniyor', note: null, overdue: false }
  if (item.derivedStatus === 'DELIVERED') return { kind: 'delivered', label: 'Teslim Edildi', value: shipment?.statusOccurredAt ? longDate(shipment.statusOccurredAt) : 'Teslimat zamanı bekleniyor', note: null, overdue: false }
  if (item.derivedStatus === 'UNVERIFIED') return { kind: 'status', label: 'Sipariş Durumu', value: 'Durumu doğrulanmadı', note: 'Paket veya güncel sipariş yaşam döngüsü bilgisi bulunmadığından teslimat durumu doğrulanamadı.', overdue: false }
  if (item.derivedStatus === 'PAYMENT_PENDING') return { kind: 'status', label: 'Sipariş Durumu', value: 'Ödeme onayı bekleniyor', note: 'Ödeme onaylanana kadar paket işlemleri kullanılamaz.', overdue: false }
  // An undelivered order reads the same on every marketplace, Hepsiburada included (item 6, 5 Nov 2026).
  if (
    ['SHIPPED', 'UNDELIVERED'].includes(item.derivedStatus)
  ) return {
    kind: 'shipping',
    label: 'Taşıma Durumunda',
    value: shipment?.statusOccurredAt ? longDate(shipment.statusOccurredAt) : 'Kargo zamanı bekleniyor',
    note: 'Kargoya teslim edildi',
    overdue: false
  }
  // A parcel that came back (undelivered and returned, or a customer return) is past its shipping deadline for good:
  // it says what happened instead of counting days late.
  if (item.derivedStatus === 'RETURNED') return { kind: 'status', label: 'Sipariş Durumu', value: undeliveredReturn(item) ? 'İade Döndü' : 'İade Edildi', note: null, overdue: false }
  if (item.derivedStatus === 'RETURN_IN_TRANSIT') return { kind: 'status', label: 'Sipariş Durumu', value: 'İade Yolda', note: null, overdue: false }
  if (item.derivedStatus === 'ON_HOLD') return { kind: 'status', label: 'Sipariş Durumu', value: onHoldOrderStatusText(item.platformCode, rawStatuses), note: null, overdue: false }
  const dueAt = usableShipmentDueAt(item.shipmentDueAt)
  const overdueDays = overdueShipmentDays(item.derivedStatus, dueAt)
  if (overdueDays > 0) return { kind: 'late', label: '', value: `Siparişiniz ${overdueDays} gün gecikmiştir!`, note: 'Siparişinizi en kısa sürede kargoya teslim etmelisiniz.', overdue: true, lateDays: overdueDays }
  const overdueHours = overdueShipmentHours(item.derivedStatus, dueAt)
  // Whole hours (1 saat 50 dk is "1 saat"); under an hour reads "1 saatten az" (lateHours 0).
  const lateHours = Math.floor(overdueHours)
  if (overdueHours > 0) return { kind: 'late', label: '', value: `Siparişiniz ${lateHours ? `${lateHours} saat` : '1 saatten az'} gecikmiştir!`, note: 'Siparişinizi en kısa sürede kargoya teslim etmelisiniz.', overdue: true, lateDays: 0, lateHours }
  const urgent = Boolean(dueAt && new Date(dueAt).getTime() - Date.now() <= 86_400_000)
  return { kind: 'remaining', label: 'Kalan Süre', value: dueAt ? remainingText(dueAt) : item.isMicroExport ? 'Trendyol termin bilgisi göndermedi' : 'Termin zamanı bekleniyor', note: null, overdue: urgent }
}

// The line under the ring: time left, days late, or when the order was shipped, delivered or cancelled.
export function orderRingDetail(delivery: DeliveryInfo): { text: string; cls?: string } {
  if (delivery.kind === 'late') return { text: delivery.lateDays ? `${delivery.lateDays} gün gecikti` : delivery.lateHours ? `${delivery.lateHours} saat gecikti` : '1 saatten az gecikti', cls: 'bad' }
  if (delivery.kind === 'remaining') return { text: /kaldı|doldu|bekleniyor|göndermedi/u.test(delivery.value) ? delivery.value : `${delivery.value} kaldı`, cls: delivery.overdue ? 'crit' : undefined }
  if (delivery.kind === 'shipping') return { text: delivery.note ?? delivery.value }
  return { text: delivery.value }
}

// The time-left line under the order: shown while there is a deadline to meet or the order is late.
export function deliveryDueLine(delivery: DeliveryInfo) {
  if (!(delivery.kind === 'remaining' || delivery.kind === 'late' || delivery.overdue)) return null
  const detail = orderRingDetail(delivery)
  // the "Termin:" label already says it is the time left, so the due line drops the trailing "kaldı"
  return { ...detail, text: detail.text.replace(/\s*kaldı$/u, '') }
}

// The red due line names what it warns of. "Geciken" (the tab, the dashboard card) is an order past its ship-by time;
// a red line with time still left is "Süre Doluyor" (less than 24 hours left), not a late order.
export function dueLineTitle(delivery: DeliveryInfo) {
  if (delivery.kind === 'late') return 'Geciken: kargoya verme süresi geçti.'
  if (delivery.kind === 'remaining' && delivery.overdue) return 'Süre Doluyor: kargoya verme süresine 24 saatten az kaldı.'
  return undefined
}
