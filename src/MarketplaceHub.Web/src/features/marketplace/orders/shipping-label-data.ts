// The personal fields a shipping label prints (buyer name, delivery address, e-mail) come from the
// order detail at print time; the order list does not carry the e-mail.
import type { Order, OrderAddress } from '../shared'

// shipmentAddressJson is the delivery snapshot as the marketplace sent it (the order detail returns it whole).
export type OrderLabelDetail = { id: string; derivedStatus?: string; customerName: string; customerEmail: string | null; shipmentAddress?: OrderAddress | null; shipmentAddressJson?: string | null }
export type LabelPersonalData = { customerName: string; shipmentAddress: OrderAddress | null; customerEmail: string }

// Detail requests run a few at a time so a large batch does not flood the API.
export const LABEL_DETAIL_CONCURRENCY = 4

function meaningful(value: string | null | undefined): value is string {
  return typeof value === 'string' && /[\p{L}\p{N}]/u.test(value) && value.trim() !== '—'
}

export function labelPersonalData(item: Pick<Order, 'customerName' | 'shipmentAddress'>, detail: OrderLabelDetail | null | undefined): LabelPersonalData {
  return {
    customerName: meaningful(detail?.customerName) ? detail.customerName.trim() : item.customerName,
    shipmentAddress: snapshotLabelAddress(detail?.shipmentAddress ?? item.shipmentAddress ?? null, detail?.shipmentAddressJson),
    customerEmail: detail?.customerEmail?.trim() || '—'
  }
}

const placeKey = (value: string) => value.toLocaleLowerCase('tr-TR').replace(/ı/gu, 'i')

// The street part of an address text that ends with its own place names ("... Caferağa Kadıköy İstanbul"): the names
// are taken off the end, last first, only where they stand as whole words. Nothing left: the text is kept as it is.
function streetWithoutPlaces(text: string, places: readonly (string | null)[]): string {
  let street = text.trim()
  for (const place of places) {
    if (!meaningful(place)) continue
    const name = place.trim()
    const head = street.slice(0, street.length - name.length)
    if (street.length > name.length && placeKey(street.slice(-name.length)) === placeKey(name) && /[\s,/·-]$/u.test(head)) street = head.replace(/[\s,/·-]+$/u, '')
  }
  return meaningful(street) ? street : text.trim()
}

// Hepsiburada keeps the delivery address under its own keys (live snapshots, 1 Dec 2026): "address" (and
// "shippingAddressDetail") is the whole text, ending with district, town and city; "town" is the ilçe and "district"
// the mahalle; there is no fullAddress, address1 or neighborhood. The detail's label address (OrderAddressView,
// OrderSnapshotReader.ListAddress) reads only those standard keys, so a Hepsiburada label lost its street and ilçe.
// When the label address has no street, the street, mahalle and ilçe are read from the raw snapshot; an address that
// has a street (Trendyol, n11, Pazarama, PTT AVM) is left as it is.
export function snapshotLabelAddress(address: OrderAddress | null, snapshotJson: string | null | undefined): OrderAddress | null {
  if (meaningful(address?.fullAddress) || meaningful(address?.address1) || !snapshotJson) return address
  let raw: unknown
  try { raw = JSON.parse(snapshotJson) } catch { return address }
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) return address
  const data = raw as Record<string, unknown>
  const text = (...keys: string[]) => {
    for (const key of keys) { const value = data[key]; if (typeof value === 'string' && meaningful(value)) return value.trim() }
    return null
  }
  const street = text('address', 'shippingAddressDetail')
  if (!street) return address
  const town = text('town', 'shippingTown')
  const rawDistrict = text('district', 'shippingDistrict')
  const city = text('city', 'shippingCity') ?? address?.city ?? null
  const district = town ?? address?.district ?? rawDistrict
  const neighborhood = town && rawDistrict && placeKey(rawDistrict) !== placeKey(town) ? rawDistrict : address?.neighborhood ?? null
  const base: OrderAddress = address ?? {
    fullName: text('recipientName', 'name'),
    fullAddress: null,
    address1: null,
    address2: null,
    neighborhood: null,
    district: null,
    city: null,
    postalCode: text('postalCode'),
    countryCode: text('countryCode', 'shippingCountryCode'),
    isDeliveryPoint: false,
    deliveryPointType: null
  }
  return { ...base, address1: streetWithoutPlaces(street, [city, town, rawDistrict]), neighborhood, district, city }
}

export async function loadOrderLabelDetails(ids: readonly string[], load: (id: string) => Promise<OrderLabelDetail>, concurrency = LABEL_DETAIL_CONCURRENCY): Promise<Map<string, OrderLabelDetail>> {
  const unique = Array.from(new Set(ids))
  const details = new Map<string, OrderLabelDetail>()
  let next = 0
  async function worker() {
    while (next < unique.length) {
      const id = unique[next++]
      details.set(id, await load(id))
    }
  }
  await Promise.all(Array.from({ length: Math.max(1, Math.min(concurrency, unique.length)) }, () => worker()))
  return details
}
