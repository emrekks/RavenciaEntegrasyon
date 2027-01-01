// Code the marketplace routes share (orders, shipments, returns, integrations, mappings): types, helpers and the
// windows several screens open. Each route lives in its own module so it loads as its own chunk.
import './cm-glyph.css'
import { handSetInvoiceStatusNote } from '../invoicing/manual-invoice-status'
import { marketplaceProductSearchUrl } from '../questions/marketplace-product-link'
import { Fragment, useCallback, useState, type ReactNode } from 'react'
import { knownPlatformName } from '../../shared/platform-names'
import { PLATFORM_NONE, PlatformFilterPop } from '../../shared/PlatformFilter'
import { EmptyState } from '../../shared/components'
import { ValueBadge } from '../../shared/components/ValueBadge'
import { invoiceStatusDisplayLabel } from '../../shared/status-labels'
import './orders-responsive.css'
import './marketplace-polish.css'
import { RrAnchor, RrIcon, RrRing, type RingTone } from '../../shared/ui/rr-components'
import './orders-sade.css'
import { type NotificationContext, type NotificationDetail, type NotificationTarget } from '../../shared/notifications'
import { formatMarketplaceBarcode } from './return-reference-presentation'
import { formatDateTime, formatIstanbul } from '../../shared/format-date'
import type { OrderBuyerType, OrderRowMarks } from './orders/order-row-marks'
import type { OrderExchangeResend } from './orders/exchange-resend-tag'
import type { ApiAnswer } from '../../shared/api/api-answer'

// supportedFilters: filters the endpoint applies itself (orders: 'labelPrinted' once the server keeps labelPrintedAt).
export type Page<T> = { items: T[]; nextCursor: string | null; hasMore: boolean; totalCount?: number | null; supportedFilters?: string[] | null }
export type Connection = ApiAnswer<'getConnections'>['items'][number]
// A return's amounts as the marketplace wrote them for the returned lines; a null figure is unknown (never calculated from the order).
export type ReturnAmounts = { saleAmount: number | null; discountAmount: number | null; invoicedAmount: number | null; refundAmount: number | null }
export type OrderLine = {
  id: string;
  sku: string;
  barcode: string | null;
  title: string;
  quantity?: number;
  orderedQuantity: number;
  cancelledQuantity: number;
  shippedQuantity: number;
  allocatedQuantity?: number;
  deliveredQuantity: number;
  returnedQuantity: number;
  unitPrice: number;
  vatRate: number;
  rawStatus: string;
  variantId: string | null;
  modelCode: string | null;
  optionSignature: string | null;
  imageUrl: string | null;
  fallbackImageUrl?: string | null;
  returnAmounts?: ReturnAmounts | null
}
export type OrderInfoItem = { label: string; value: string; url?: string | null }
// The list carries only the delivery fields a label prints; full address snapshots are in the order detail.
export type OrderAddress = {
  fullName: string | null;
  fullAddress: string | null;
  address1: string | null;
  address2: string | null;
  neighborhood: string | null;
  district: string | null;
  city: string | null;
  postalCode: string | null;
  countryCode: string | null;
  isDeliveryPoint: boolean;
  deliveryPointType: string | null
}
export type Order = {
  id: string;
  labelPrintedAt?: string | null;
  orderNumber: string;
  derivedStatus: string;
  currency: string;
  grossAmount: number;
  discountAmount: number;
  netAmount: number;
  orderedAt: string;
  shippedAt?: string | null;
  lineCount: number;
  packageCount: number;
  version: number;
  connectionId: string | null;
  platformCode: string;
  platformDisplayName: string;
  customerName: string;
  customerTaxOrIdentityNumber: string | null;
  orderType: string;
  isMicroExport: boolean;
  shipmentAddress: OrderAddress | null;
  shipmentDueAt: string | null;
  isDeadlineCritical: boolean;
  invoiceStatus: string;
  invoiceId: string | null;
  hasInvoiceDocumentLink?: boolean;
  cargoProviderName: string | null;
  cargoTrackingNumber: string | null;
  primaryImageUrl: string | null;
  productQuantity: number;
  lines: OrderLine[] | null;
  packages: Shipment[] | null;
  invoiceCreationEnabled?: boolean;
  platformInfo?: OrderInfoItem[] | null;
  marks?: OrderRowMarks | null;
  unreadableLineCount?: number;
  amountMayBeIncomplete?: boolean;
  buyerType?: OrderBuyerType | null;
  exchangeResend?: OrderExchangeResend | null;
  manualResend?: { id: string; version: number; shipped: boolean; shippedAt?: string | null } | null
}
export function ProductTitleLink({ platformCode, line }: { platformCode: string; line: { title: string; barcode?: string | null; sku?: string | null; modelCode?: string | null } }) {
  const href = marketplaceProductSearchUrl(platformCode, line.barcode, line.sku, line.modelCode, line.title)
  return href ? <a className="product-title-link" href={href} target="_blank" rel="noopener noreferrer" onClick={event => event.stopPropagation()}>{line.title}</a> : <>{line.title}</>
}
export function productLineQuantity(line: { quantity?: number; orderedQuantity?: number; cancelledQuantity?: number }) {
  const orderedQuantity = line.orderedQuantity ?? line.quantity ?? 0
  return Math.max(0, orderedQuantity - (line.cancelledQuantity ?? 0))
}
export type Shipment = ApiAnswer<'postOrdersByIdInstantProcess'>
export type ReturnLine = {
  status?: string | null;
  decisionPending?: boolean;
  stockDispositionAvailable?: boolean;
  stockPending?: boolean;
  acceptDetail?: string | null;
  marketplaceNote?: string | null;
  resolved?: boolean | null;
  acceptedBySeller?: boolean | null;
  id: string;
  externalLineId: string;
  orderLineId: string;
  sku: string;
  barcode: string | null;
  title: string;
  quantity: number;
  disposedQuantity: number;
  remainingQuantity: number;
  unitPrice: number;
  imageUrl: string | null;
  fallbackImageUrl?: string | null;
  hasInventoryMapping: boolean;
  optionSignature?: string | null;
  modelCode?: string | null;
  color?: string | null;
  size?: string | null;
  approvedAt?: string | null;
  systemNote?: string | null;
  reasonText?: string | null;
  sellerDescription?: string | null;
  platformApprovalReason?: string | null;
  platformDescription?: string | null;
  returnAmounts?: ReturnAmounts | null
};
export type IntegrationFeedback = { kind: 'success' | 'error' | 'info' | 'warning' | 'warning'; message: string; details?: NotificationDetail[]; target?: NotificationTarget | null; title?: string; context?: NotificationContext }
export function Empty({ children, title = 'Kayıt Bulunamadı' }: { children: string; title?: string }) { return <EmptyState title={title}>{children}</EmptyState> }
export function Badge({ value, tooltip }: { value: string; tooltip?: string }) { return <ValueBadge value={value} title={tooltip ?? value} statusClass /> }
export function DateText({ value }: { value: string | null }) { return <>{value ? formatDateTime(value) : '—'}</> }
export function usableShipmentDueAt(value: string | null) { if (!value) return null; const timestamp = new Date(value).getTime(); return Number.isFinite(timestamp) && timestamp >= Date.UTC(2000, 0, 1) ? value : null }
export function remainingText(value: string | null) {
  if (!value) return 'Termin bilgisi gelmedi'
  const ms = new Date(value).getTime() - Date.now()
  if (ms <= 0) return 'Süre doldu'
  const totalMinutes = Math.floor(ms / 60_000)
  const days = Math.floor(totalMinutes / (24 * 60))
  const hours = Math.floor((totalMinutes % (24 * 60)) / 60)
  const minutes = totalMinutes % 60
  if (days === 0 && hours === 0) return `${minutes} dakika kaldı`
  if (days === 0) return `0 gün ${hours} saat ${minutes > 0 ? `${minutes} dakika` : ''}`.trim()
  return `${days} gün ${hours} saat ${minutes > 0 ? `${minutes} dakika` : ''}`.trim()
}
export function displayOrderNumber(value: string) { const normalized = value.trim().replace(/^#+/, ''); return `#${normalized || '—'}` }
export function optionRows(value: string | null) {
  const parts = (value ?? '').split(/[|,·;]+/).map(item => item.trim()).filter(Boolean);
  const fields = parts.map(part => { const match = part.match(/^([^:=-]+)\s*[:=-]\s*(.+)$/); return match ? { label: match[1].trim(), value: match[2].trim() } : null }).filter((item): item is { label: string; value: string } => item !== null);
  return fields.length ? fields : value ? [{ label: 'Seçenek', value }] : []
}
export function returnLineField(
  line: OrderLine | ReturnLine,
  labels: string[],
  property?: keyof ReturnLine
) {
  const extra = line as Partial<ReturnLine>;
  const direct = property ? String(extra[property] ?? '').trim() : '';
  if (direct) return direct;
  const signature = (line as OrderLine & { optionSignature?: string | null }).optionSignature ?? null;
  return optionRows(signature).find(option => labels.some(label => option.label.toLocaleLowerCase('tr-TR').includes(label.toLocaleLowerCase('tr-TR'))))?.value ?? '—'
}
export function returnOptionalValue(value: unknown) { const normalized = String(value ?? '').trim(); return normalized && normalized !== '—' ? normalized : null }
export function returnLineFieldValue(line: OrderLine | ReturnLine, labels: string[], property?: keyof ReturnLine) { return returnOptionalValue(returnLineField(line, labels, property)) }
export function orderDisplayShipment(item: Pick<Order,
'platformCode' | 'packages'>) {
  const packages = item.packages ?? [];
  if (item.platformCode !== 'SHOPIFY') return packages[0];
  const visiblePackages = packages.filter(shipment => !(shipment.externalPackageId.startsWith('order:') && shipment.externalPackageId.endsWith(':remainder')));
  return visiblePackages.find(shipment => Boolean(shipment.cargoTrackingNumber)) ?? visiblePackages.find(shipment => shipment.status !== 'CANCELLED') ?? visiblePackages[0]
}
// Returns list row (docs/tasarim-onerileri/iadeler-yeni.html): order info, buyer, products with a unit price column whose
// prices line up with each product, cargo, invoice, reason, a status ring and the "İşlemler" menu.
export function returnDateText(value: string | null | undefined) {
  if (!value) return '—';
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? value : formatIstanbul(date, { day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' })
}
// States waiting for the seller (a correction, a review, an unknown or unread E-Faturam answer) read amber, never grey.
const invoiceAttentionLabels = ['Fatura Düzeltme Gerekli', 'İnceleme Gerekli', 'Fatura Sonucu Belirsiz', 'E-Faturam Cevap Bekleniyor']
export const invoiceRing: Record<string,
[
  RingTone,
  number
]> = {
  'Fatura Bekliyor': ['wait', 0.2],
  'Fatura İletiliyor': ['move', 0.66],
  'Faturası Mevcut': ['ok', 1],
  'Fatura İletilemedi': ['bad', 0.66],
  'Fatura Oluşturulamadı': ['bad', 0.33],
  'Fatura İptal': ['off', 0],
  'Fatura Panel Dışında': ['off', 0],
  ...Object.fromEntries(invoiceAttentionLabels.map(label => [label, ['wait', 0.66] as [RingTone, number]]))
}
export const invoiceFailureText: Record<string, string> = { 'Fatura İletilemedi': 'Fatura pazar yerine iletilemedi. Ayrıntılar Faturalar sayfasında.', 'Fatura Oluşturulamadı': 'Fatura oluşturulamadı. Ayrıntılar Faturalar sayfasında.' }
// setByHand: the seller set the status by hand (W13); the ring says so under its label.
export function ReturnInvoiceRing({ status, isMicroExport, setByHand = false }: { status: string; isMicroExport: boolean; setByHand?: boolean }) {
  const base = invoiceStatusDisplayLabel(status, false)
  const label = invoiceStatusDisplayLabel(status, isMicroExport)
  const [baseTone, progress] = invoiceRing[base] ?? ['off', 0]
  // Micro-export invoices read blue while they are pending, so they stand apart from the domestic ones; done stays
  // green, a failure stays red and a state waiting for the seller stays amber.
  const tone: RingTone = isMicroExport && baseTone !== 'ok' && baseTone !== 'bad' && !invoiceAttentionLabels.includes(base) ? 'move' : baseTone
  // Short states ("Faturası Mevcut") stay on one line; long ones break only between word pairs, so
  // "İhracat Faturası Bekliyor" takes two lines in the narrow column instead of three.
  const words = label.split(' ')
  const shown = label.length <= 18 ? label.replace(
    / /g,
    ' '
  ) : words.length >= 4 ? words.reduce<string[]>(
    (pairs, word, index) => index % 2 ? [...pairs.slice(0, -1), `${pairs[pairs.length - 1]}\u00a0${word}`] : [...pairs, word],
    []
  ).join(' ') : label
  const ring = <RrRing tone={tone} progress={progress} label={shown} detail={setByHand ? handSetInvoiceStatusNote : undefined} />
  // eslint-disable-next-line jsx-a11y/no-noninteractive-tabindex -- tooltip trigger: focusable so keyboards can read why the invoice failed
  return invoiceFailureText[base] ? <span className="rr-reason-tip" tabIndex={0}>{ring}<span className="rr-reason-pop" role="tooltip"><b>{label}</b>{invoiceFailureText[base]}</span></span> : ring
}
// Codes first (barcode, stock code, model code), then the variant (colour, size).
export function returnLineFacts(platformCode: string | null | undefined, line: OrderLine | ReturnLine): Array<[string, string]> {
  const facts: Array<[
    string,
    string | null | undefined
  ]> = [
    ['Barkod', formatMarketplaceBarcode(platformCode ?? '', line.barcode) ?? line.barcode],
    ['Stok Kodu', line.sku],
    ['Model Kodu', (line as { modelCode?: string | null }).modelCode],
    ['Renk', returnLineFieldValue(line, ['renk', 'color'], 'color')],
    ['Beden', returnLineFieldValue(line, ['beden', 'size'], 'size')]
  ]
  return facts.filter((fact): fact is [string, string] => Boolean(fact[1]?.trim()))
}
// Colour and size share one line, split by a short divider.
export function ReturnFactLines({ facts }: { facts: Array<[string, string]> }) {
  const variant = facts.filter(([label]) => label === 'Renk' || label === 'Beden')
  return <>
    {facts.filter(([label]) => label !== 'Renk' && label !== 'Beden').map(([label, value]) => <small key={label}><span>{label}:</span> {value}</small>)}
    {variant.length > 0 && <small className="rr-pair">{variant.map(([label, value], index) => <Fragment key={label}>{index > 0 && <i className="rr-sep-v" aria-hidden="true" />}<span>{label}:</span>&nbsp;{value}</Fragment>)}</small>}
  </>
}
export function returnPlatformName(platformCode: string | null | undefined) {
  return knownPlatformName(platformCode) ?? 'Pazar yeri'
}
export type ReturnNoticeKind = 'success' | 'error' | 'info'
// A notice of a marketplace screen with the kind its producer gave (A-7, scan 25 Nov 2026): the kind used to be guessed
// from the wording, so a refusal worded otherwise (403, 412, "dış yazma kapalı", a half-done import) showed green.
export type NoticeKind = 'success' | 'error' | 'info' | 'warning'
export type KindedNotice = { message: string; kind: NoticeKind }
export type NoticeSetter = (message: string, kind: NoticeKind) => void
// The notice and its setter; an empty message clears it.
export function useKindedNotice() {
  const [notice, setNoticeState] = useState<KindedNotice | null>(null)
  const setNotice = useCallback<NoticeSetter>((message, kind) => setNoticeState(message ? { message, kind } : null), [])
  return [notice, setNotice] as const
}
// Column filter popover: one radio list, "Temizle" (purple, top right like the platform filter) once a value is picked. counts: rows per option value
// under the other filters (optional; null while they load), shown next to every option but the first ("Tümü").
export function ReturnColumnPop({
  label,
  options,
  value,
  onPick,
  right,
  width = 240,
  counts
}: {
  label: string;
  options: Array<{ value: string; label: string }>;
  value: string;
  onPick: (value: string) => void;
  right?: boolean;
  width?: number;
  counts?: Record<string,
  number> | null
}) {
  const active = value !== 'ALL'
  return <div className={
    `rr-pop${right ? ' rr-right' : ''}`
  }
    role="dialog"
    aria-label={
    label
  }
    style={
    { minWidth: width }
  }>
    <div className="rr-ph"><span>{label}</span>{active && <button type="button" className="rr-btn rr-link" onClick={() => onPick('ALL')}>Temizle</button>}</div>
    {
      options.map((
        option,
        index
      ) => {
        const on = active ? option.value === value : index === 0;
        return <button key={
          option.value
        }
          type="button"
          className={
          `rr-opt${on ? ' rr-on' : ''}${counts !== undefined && index > 0 && platformOptionCount(counts, option.value) === 0 ? ' is-zero' : ''}`
        }
          role="radio"
          aria-checked={
          on
        }
          onClick={
          () => onPick(option.value)
        }>
          <span className="rr-radio" aria-hidden="true" />
          <span className="rr-grow">{option.label}</span>
          {counts !== undefined && index > 0 && <OptionCount value={platformOptionCount(counts, option.value)} />}
        </button>
      })
    }
  </div>
}
/** One column filter as a field of the phone's Filtre sheet, where there is no table head to open it from. */
export function sheetField(label: string, current: string, options: Array<{ value: string; label: string }>, pick: (value: string) => void) {
  const chosen = (options.find(option => option.value === current) ?? options[0])?.label
  return <div className="rr-fld rr-sheet-only"><small>{label}</small>
    <RrAnchor trigger={(open, toggle) => <button type="button" className={`rr-trigger${open ? ' rr-on' : ''}`} aria-label={`${label}: ${chosen}`} onClick={toggle}>
      <span>{chosen}</span><RrIcon name="chev" /></button>}>
      {close => <ReturnColumnPop label={label} options={options} value={current} onPick={value => { pick(value); close() }} />}
    </RrAnchor>
  </div>
}
// counts: rows per platform code (or option value) under the other filters (optional; null while they load, shown as a placeholder).
export function platformOptionCount(counts: Record<string, number> | null | undefined, code: string) {
  if (!counts) return undefined
  const key = Object.keys(counts).find(item => item.toLocaleUpperCase('en-US') === code.toLocaleUpperCase('en-US'))
  return key === undefined ? 0 : counts[key]
}
// The panel's one platform menu (shared/PlatformFilter.tsx) with "no platform" allowed: [] is every platform,
// [RETURN_NO_PLATFORM] none.
export function ReturnPlatformPop({
  options,
  selected,
  onChange,
  title = 'İade Platformu',
  counts
}: {
  options: Array<{ value: string; label: string }>;
  selected: string[];
  onChange: (value: string[]) => void;
  title?: string;
  counts?: Record<string,
  number> | null
}) {
  return <PlatformFilterPop options={options} selected={selected} onChange={onChange} title={title} counts={counts} allowNone />
}
function OptionCount({ value }: { value: number | undefined }) {
  if (value === undefined) return <small className="rr-opt-count is-loading" aria-hidden="true" />
  return <small className={`rr-opt-count${value === 0 ? ' is-zero' : ''}`}>{value.toLocaleString('tr-TR')}</small>
}
export const RETURN_NO_PLATFORM = PLATFORM_NONE
export function ReturnHeadCell({ label, active, extra, pop }: { label: string; active?: boolean; extra?: ReactNode; pop?: (close: () => void) => ReactNode }) {
  return <th scope="col"
    className={
    active ? 'rr-has-filter' : undefined
  }>
    <span className="rr-hf">{extra}{label}{pop && <RrAnchor trigger={(_open, toggle) => <button type="button" className="rr-fbtn" onClick={toggle} aria-label={`${label} filtresini aç`}><RrIcon name="filter" /></button>}>{pop}</RrAnchor>}</span>
  </th>
}
// unknown: the state could not be read (never shown as done).
export type FieldState = 'done' | 'partial' | 'none' | 'unknown'
// waiting: a flow or job held on purpose with nothing to do (no open return, first run not due yet): neither done nor a problem.
export type GlyphState = FieldState | 'waiting'
// Status is read from the shape: a filled check when ready, a clock when values are still missing,
// an outlined plus when the field has no panel attribute yet, a faint pause when it waits. label overrides the
// spoken name where the glyph does not mean a mapping state (flow rows).
export function MappingStateGlyph({ state, required = false, ratio = 0.6, label }: { state: GlyphState; required?: boolean; ratio?: number; label?: string }) {
  if (
    state === 'done'
  ) return <svg className="cm-glyph is-done"
    viewBox="0 0 16 16"
    aria-label={
    label ?? 'Tamam'
  }
    role="img">
    <circle cx="8" cy="8" r="7" fill="currentColor" />
    <path d="m5 8.2 2.1 2.1 3.9-4.2" fill="none" stroke="var(--rv-color-surface)" strokeWidth="1.7" strokeLinecap="round" strokeLinejoin="round" />
  </svg>
  if (
    state === 'partial'
  ) return <svg className="cm-glyph is-partial"
    viewBox="0 0 16 16"
    fill="none"
    stroke="currentColor"
    strokeWidth="1.6"
    strokeLinecap="round"
    aria-label={
    label ?? 'Değerleri eksik'
  }
    role="img">
    <circle cx="8" cy="8" r="6.2" opacity=".35" />
    <circle cx="8" cy="8" r="6.2" pathLength="100" strokeDasharray={`${Math.round(Math.min(0.95, Math.max(0.08, ratio)) * 100)} 100`} transform="rotate(-90 8 8)" />
    <path d="M8 5.6v2.6l1.8 1.1" />
  </svg>
  if (
    state === 'unknown'
  ) return <svg className="cm-glyph is-unknown"
    viewBox="0 0 16 16"
    fill="none"
    stroke="currentColor"
    strokeWidth="1.6"
    strokeLinecap="round"
    aria-label={
    label ?? 'Bilinmiyor'
  }
    role="img">
    <circle cx="8" cy="8" r="6.2" opacity=".35" />
    <path d="M6.4 6.3a1.7 1.7 0 1 1 2.3 1.6c-.5.2-.7.6-.7 1.1v.3" />
    <path d="M8 11.2h.01" />
  </svg>
  if (
    state === 'waiting'
  ) return <svg className="cm-glyph is-waiting"
    viewBox="0 0 16 16"
    fill="none"
    stroke="currentColor"
    strokeWidth="1.6"
    strokeLinecap="round"
    aria-label={
    label ?? 'Beklemede'
  }
    role="img">
    <circle cx="8" cy="8" r="6.2" opacity=".35" />
    <path d="M6.6 5.9v4.2M9.4 5.9v4.2" />
  </svg>
  return <svg className={
    `cm-glyph${required ? ' is-required' : ''}`
  }
    viewBox="0 0 16 16"
    fill="none"
    stroke="currentColor"
    strokeWidth="1.6"
    strokeLinecap="round"
    aria-label={
    label ?? 'Eşlenmedi'
  }
    role="img">
    <circle cx="8" cy="8" r="6.2" strokeDasharray="2.6 2.2" />
  </svg>
}
