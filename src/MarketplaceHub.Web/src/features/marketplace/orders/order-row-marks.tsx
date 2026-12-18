import type { ReactNode } from 'react'
import { HelpMark } from '../../../shared/components/FieldHelp'
import { RowTip } from '../../../shared/components/RowTip'
import './order-row-marks.css'

// The small icons beside the order number, as the marketplace states them (OrderRowMarks on the API). Each mark
// comes only from a field the marketplace sent; a missing field shows nothing, never a "no" icon.
export type OrderRowMarks = {
  microExport: boolean
  microExportCountryCode: string | null
  deliveryPoint: boolean
  deliveryPointType: string | null
  fastDeliveryType: string | null
  // The one micro-export rule cannot tell micro export from domestic (MicroExportRule): the Belirsiz mark, with its reason.
  microExportUnknownReason?: string | null
}

const countryNames: Record<string, string> = {
  AE: 'Birleşik Arap Emirlikleri', AZ: 'Azerbaycan', BG: 'Bulgaristan', BH: 'Bahreyn', CZ: 'Çekya', DE: 'Almanya',
  GR: 'Yunanistan', KW: 'Kuveyt', OM: 'Umman', QA: 'Katar', RO: 'Romanya', SA: 'Suudi Arabistan', SK: 'Slovakya',
}

export function countryName(code: string) {
  const upper = code.toUpperCase()
  return countryNames[upper] ?? upper
}

const fastDeliveryLabels: Record<string, string> = {
  todaydelivery: 'Bugün Teslimat',
  samedayshipping: 'Aynı Gün Kargo',
  fastdelivery: 'Hızlı Teslimat',
}

export function fastDeliveryLabel(type: string | null | undefined) {
  return type ? fastDeliveryLabels[type.toLowerCase()] ?? null : null
}

export function microExportLabel(code: string | null | undefined) {
  return code ? `Mikro İhracat · ${countryName(code)}` : 'Mikro İhracat'
}

// The Belirsiz mark's tip: the rule's own Turkish reason (MicroExportRule), with the first letter capitalised.
export function microExportUnknownLabel(reason: string) {
  return `Belirsiz · ${reason.charAt(0).toLocaleUpperCase('tr-TR')}${reason.slice(1)}`
}

// Local flag drawings (16 × 11), simplified to read at icon size; no emoji, no remote images.
const flags: Record<string, ReactNode> = {
  RO: <><rect width="5.34" height="11" fill="#002b7f" /><rect x="5.33" width="5.34" height="11" fill="#fcd116" /><rect x="10.66" width="5.34" height="11" fill="#ce1126" /></>,
  BG: <><rect width="16" height="3.67" fill="#fff" /><rect y="3.66" width="16" height="3.68" fill="#00966e" /><rect y="7.33" width="16" height="3.67" fill="#d62612" /></>,
  DE: <><rect width="16" height="3.67" fill="#000" /><rect y="3.66" width="16" height="3.68" fill="#dd0000" /><rect y="7.33" width="16" height="3.67" fill="#ffce00" /></>,
  AZ: <>
    <rect width="16" height="3.67" fill="#00b5e2" />
    <rect y="3.66" width="16" height="3.68" fill="#ef3340" />
    <rect y="7.33" width="16" height="3.67" fill="#509e2f" />
    <circle cx="7.6" cy="5.5" r="1.45" fill="#fff" />
    <circle cx="8" cy="5.5" r="1.15" fill="#ef3340" />
    <circle cx="9.3" cy="5.5" r=".5" fill="#fff" />
  </>,
  GR: <>
    <rect width="16" height="11" fill="#0d5eaf" />
    <path d="M0 2.44h16M0 4.88h16M0 7.33h16M0 9.77h16" stroke="#fff" strokeWidth="1.22" />
    <rect width="6.1" height="6.1" fill="#0d5eaf" />
    <path d="M3.05 0v6.1M0 3.05h6.1" stroke="#fff" strokeWidth="1.22" />
  </>,
  SA: <><rect width="16" height="11" fill="#006c35" /><path d="M4 4.4h8M4.6 5.4h6.8" stroke="#fff" strokeWidth=".7" /><path d="M4 7.6h7.4" stroke="#fff" strokeWidth=".6" /></>,
  AE: <><rect width="16" height="3.67" fill="#00732f" /><rect y="3.66" width="16" height="3.68" fill="#fff" /><rect y="7.33" width="16" height="3.67" fill="#000" /><rect width="4.2" height="11" fill="#ff0000" /></>,
  QA: <><rect width="16" height="11" fill="#8a1538" /><path d="M0 0h5l1.6.61-1.6.61 1.6.61-1.6.61 1.6.61-1.6.61 1.6.61-1.6.61 1.6.61-1.6.61 1.6.61-1.6.61 1.6.61-1.6.61 1.6.61-1.6.61 1.6.61-1.6.61L5 11H0z" fill="#fff" /></>,
  BH: <><rect width="16" height="11" fill="#ce1126" /><path d="M0 0h4.5l1.8 1.1-1.8 1.1 1.8 1.1-1.8 1.1 1.8 1.1-1.8 1.1 1.8 1.1-1.8 1.1 1.8 1.1L4.5 11H0z" fill="#fff" /></>,
  KW: <><rect width="16" height="3.67" fill="#007a3d" /><rect y="3.66" width="16" height="3.68" fill="#fff" /><rect y="7.33" width="16" height="3.67" fill="#ce1126" /><path d="M0 0l4 3.67v3.66L0 11z" fill="#000" /></>,
  OM: <><rect width="16" height="11" fill="#db161b" /><rect x="4.4" width="11.6" height="3.67" fill="#fff" /><rect x="4.4" y="7.33" width="11.6" height="3.67" fill="#008000" /></>,
  SK: <>
    <rect width="16" height="3.67" fill="#fff" />
    <rect y="3.66" width="16" height="3.68" fill="#0b4ea2" />
    <rect y="7.33" width="16" height="3.67" fill="#ee1c25" />
    <path d="M3.6 2.6h3.6v3.6c0 1.5-1.8 2.3-1.8 2.3S3.6 7.7 3.6 6.2z" fill="#ee1c25" stroke="#fff" strokeWidth=".5" />
  </>,
  CZ: <><rect width="16" height="5.5" fill="#fff" /><rect y="5.5" width="16" height="5.5" fill="#d7141a" /><path d="M0 0l7 5.5L0 11z" fill="#11457e" /></>,
}

export function Flag({ code }: { code: string }) {
  const drawing = flags[code.toUpperCase()]
  if (
    !drawing
  ) return <svg className="rr-omark-ico"
    width="14"
    height="14"
    viewBox="0 0 16 16"
    fill="none"
    stroke="currentColor"
    strokeWidth={
    1.5
  }
    aria-hidden="true">
    <circle cx="8" cy="8" r="6" />
    <path d="M2 8h12M8 2c-2.2 2.4-2.2 9.6 0 12M8 2c2.2 2.4 2.2 9.6 0 12" />
  </svg>
  return <svg className="rr-omark-flag" width="16" height="11" viewBox="0 0 16 11" aria-hidden="true">{drawing}</svg>
}

// Every mark's tip is the shared card (RowTip / HelpMark): the marks sit in the first column, where the table's scroll box
// cut a tip drawn beside the mark (review, 27 Nov 2026). The card is drawn on the page body, opening under the mark with
// its left edge at the mark (above it near the window's bottom), kept inside the window and wrapping at 260 px. Hover,
// keyboard focus or a tap opens it. The fast delivery, delivery point and unreadable-line marks stay spans (RowTip); the
// micro-export and Belirsiz marks are buttons (PortalMark).
function Mark({ tip, kind, children }: { tip: string; kind: string; children: ReactNode }) {
  return <RowTip tip={tip} className={`rr-omark rr-omark-${kind}`}>{children}</RowTip>
}

function PortalMark({ tip, kind, children }: { tip: string; kind: string; children: ReactNode }) {
  return <HelpMark idPrefix={`rr-omark-${kind}`} ariaLabel={tip} className={`rr-omark rr-omark-btn rr-omark-${kind}`} tipClassName="rr-omark-tip" iconSize={14} tipWidth={260} edge={12} prefer="below" inset={0} mark={children}>{tip}</HelpMark>
}

// Product lines the marketplace listed but the panel could not read (every marketplace): the order is kept for
// shipping without them, no invoice is issued, and the order is read again until the lines come.
// amountMayBeIncomplete: the marketplace sends no order total (PttAVM), so the amount is the read lines' sum and may be short.
export function unreadableLinesLabel(count: number, amountMayBeIncomplete = false) {
  return `Okunamayan Ürün Satırı (${count}) · Sipariş yeniden okunuyor; satır gelene kadar fatura kesilmez${amountMayBeIncomplete ? ' · Tutar eksik olabilir' : ''}`
}

export function OrderRowMarkIcons({ marks, unreadableLines = 0, amountMayBeIncomplete = false }: { marks: OrderRowMarks | null | undefined; unreadableLines?: number; amountMayBeIncomplete?: boolean }) {
  const fastLabel = fastDeliveryLabel(marks?.fastDeliveryType)
  if (!marks?.microExport && !marks?.microExportUnknownReason && !marks?.deliveryPoint && !fastLabel && unreadableLines <= 0) return null
  return <span className="rr-omarks">
    {
      unreadableLines > 0 && <Mark kind="unreadable"
        tip={
        unreadableLinesLabel(unreadableLines, amountMayBeIncomplete)
      }>
        <svg className="rr-omark-ico"
          width="14"
          height="14"
          viewBox="0 0 16 16"
          fill="none"
          stroke="currentColor"
          strokeWidth={
          1.6
        }
          strokeLinecap="round"
          strokeLinejoin="round"
          aria-hidden="true">
          <path d="M8 1.8 14.6 13.6H1.4z" />
          <path d="M8 6.2v3.4M8 11.6v.1" />
        </svg>
      </Mark>
    }
    {marks?.microExport && <PortalMark kind="micro" tip={microExportLabel(marks.microExportCountryCode)}><Flag code={marks.microExportCountryCode ?? ''} /></PortalMark>}
    {!marks?.microExport && marks?.microExportUnknownReason && <PortalMark kind="unknown" tip={microExportUnknownLabel(marks.microExportUnknownReason)}><span className="rr-omark-word">Belirsiz</span></PortalMark>}
    {
      fastLabel && <Mark kind="fast"
        tip={
        fastLabel
      }>
        <svg className="rr-omark-ico"
          width="14"
          height="14"
          viewBox="0 0 16 16"
          fill="none"
          stroke="currentColor"
          strokeWidth={
          1.6
        }
          strokeLinecap="round"
          strokeLinejoin="round"
          aria-hidden="true">
          <path d="M1.8 4h7.7v7H1.8zM9.5 6.5h2.8l2 2.3V11H9.5" />
          <circle cx="4.5" cy="11.8" r="1.2" />
          <circle cx="11.8" cy="11.8" r="1.2" />
        </svg>
      </Mark>
    }
    {
      marks?.deliveryPoint && <Mark kind="point"
        tip="Teslimat Noktası Siparişi">
        <svg className="rr-omark-ico"
          width="14"
          height="14"
          viewBox="0 0 16 16"
          fill="none"
          stroke="currentColor"
          strokeWidth={
          1.6
        }
          strokeLinecap="round"
          strokeLinejoin="round"
          aria-hidden="true">
          <path d="M8 14.2s4.6-4.3 4.6-7.8a4.6 4.6 0 0 0-9.2 0c0 3.5 4.6 7.8 4.6 7.8z" />
          <circle cx="8" cy="6.4" r="1.7" />
        </svg>
      </Mark>
    }
  </span>
}

// The buyer kind of the order (OrderBuyerTypeView on the API), decided by the invoice's own rule: the marketplace's
// flag, then the tax number, then a company name. The tag has no tooltip (owner, 9 Nov 2026: hovering it showed two);
// the reason is written beside it in the order's details. A tax number that was sent but cannot be used is "Belirsiz",
// never "Vergi No Yok" (18 Dec 2026).
export type OrderBuyerType = { kind: string; reason: string }

// note: the tax-number remark. The tag holds "Kurumsal" and the remark as two pieces, so in a narrow list column the
// remark wraps onto its own line inside the tag instead of running out of the column (owner, 18 Dec 2026: the one-line
// "Kurumsal · Vergi No Yok" overflowed the Alıcı column); where it fits (the order detail) it stays one line.
const buyerTypeLabels: Record<string, { label: string; tone: string; note?: string }> = {
  Individual: { label: 'Bireysel', tone: 'individual' },
  Corporate: { label: 'Kurumsal', tone: 'corporate' },
  CorporateTaxIdMissing: { label: 'Kurumsal (Vergi No Yok)', tone: 'missing', note: '(Vergi No Yok)' },
  CorporateTaxIdUnclear: { label: 'Kurumsal (Vergi No Belirsiz)', tone: 'missing', note: '(Vergi No Belirsiz)' },
}

export function buyerTypeLabel(kind: string | null | undefined) {
  return kind ? buyerTypeLabels[kind]?.label ?? null : null
}

export function BuyerTypeTag({ buyerType }: { buyerType: OrderBuyerType | null | undefined }) {
  const known = buyerType ? buyerTypeLabels[buyerType.kind] : undefined
  if (!buyerType || !known) return null
  return <span className={`rr-buyer-tag rr-buyer-${known.tone}`}>{known.note ? <><span>Kurumsal</span> <span>{known.note}</span></> : known.label}</span>
}
