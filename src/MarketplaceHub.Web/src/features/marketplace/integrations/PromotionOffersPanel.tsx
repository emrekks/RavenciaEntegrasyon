import type { ApiAnswer } from '../../../shared/api/api-answer'
import { Fragment, useMemo, useRef, useState, type DragEvent, type FormEvent, type ReactNode } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi } from '../../../shared/api'
import { Busy, ErrorBox, TitleHint, useConfirmDialog, SearchInput } from '../../../shared/components'
import { newIdempotencyKey } from '../../../shared/idempotency'
import { compareOptionValues } from '../../catalog/shared'
import { formatIstanbul } from '../../../shared/format-date'
import { amountRange, filterEntries, FilterActions, filterHasValue, FilterField, FilterRange, PhoneSearch, phoneQuery, priceRange, ProductImage, rateText, SheetHead, SheetScrim } from './CommissionTariffsPanel'
import { onCost, profitText, ProfitBadge, type UnitProfitCosts } from './unit-profit'
import { UiIcon } from '../../../shared/components'
import { useMediaQuery } from '../../../shared/hooks/useMediaQuery'
import '../commission-tariffs.css'
import { PanelSelect } from '../../../shared/PanelSelect'
import { EmptyState } from '../../../shared/components/EmptyState'
import { queryKeys } from '../../../shared/api/query-keys'
import { parseTrNumber } from '../../../shared/tr-number'
import { useIsReadOnlyRole } from '../../elevated-role'
// One formatter per format, made once: toLocaleString with options builds a new Intl.NumberFormat on every call, and
// the tariff table formats thousands of amounts per render.
const twoDecimals = new Intl.NumberFormat('tr-TR', { minimumFractionDigits: 2, maximumFractionDigits: 2 })

// Trendyol's promotion offers the seller uploads (PromotionOfferContracts.cs): the Plus commission tariff, the advantage
// product label and flash products. Each offered price is shown with its commission and what it leaves after the
// commission and the product's cost, beside what the price leaves now. Nothing is sent to the marketplace.
export type PromotionKind = 'PLUS' | 'ADVANTAGE' | 'FLASH'
// CONTRACT: the API declares the kind as a string; PromotionOfferKinds holds PLUS, ADVANTAGE and FLASH only.
export type PromotionSummary = Omit<ApiAnswer<'getConnectionsByConnectionIdPromotionOffers'>[number], 'kind'> & { kind: PromotionKind }
// Rate null: the commission at that price is not known (no commission tariff covers it). Remaining: the profit after the
// commission and costs (the product cost, cargo, service fee, withholding tax and net VAT). RemainingHigh: the most a
// model's variants leave when their costs differ (remaining and costs are then the dearest variant's).
export type PromotionPrice = { price: number; rate: number | null; commission: number | null; remaining: number | null; remainingHigh?: number | null; costs?: UnitProfitCosts | null }
// The product columns every offer row shares (a row type of the offer tables, not an answer).
type OfferProduct = { modelCode: string | null; productName: string | null; color: string | null; imageUrl: string | null; stock: number | null; promotions: string | null; category?: string | null; brand?: string | null }
export type PlusOffer = OfferProduct & { barcode: string; sellerSku: string | null; size: string | null; costPrice: number | null; now: PromotionPrice | null; plus: PromotionPrice | null; gain: number | null }
export type AdvantageStar = { star: number; min: number | null; max: number; price: PromotionPrice }
export type AdvantageOffer = OfferProduct & { barcode: string; size: string | null; costPrice: number | null; inTariff: boolean | null; currentStars: number; now: PromotionPrice | null; stars: AdvantageStar[] }
export type FlashSlot = { slot: string; start: string | null; end: string | null; price: PromotionPrice }
export type FlashOffer = OfferProduct & { barcodes: string[]; costLow: number | null; costHigh: number | null; inTariff: boolean | null; campaign: boolean | null; now: PromotionPrice | null; slots: FlashSlot[] }
type Detail = Omit<ApiAnswer<'getConnectionsByConnectionIdPromotionOffersByKind'>, 'offer'> & { offer: PromotionSummary }
type UploadResult = Omit<ApiAnswer<'postConnectionsByConnectionIdPromotionOffers'>, 'offer'> & { offer: PromotionSummary }
type PanelMessage = { kind: 'success' | 'error' | 'info' | 'warning'; text: string; warnings?: string[] }

export const promotionTitles: Record<PromotionKind, string> = { PLUS: 'Plus Komisyon Tarifesi', ADVANTAGE: 'Avantajlı Ürün Etiketi', FLASH: 'Flash Ürünler' }
const promotionHelp: Record<PromotionKind, string> = {
  PLUS: 'Plus üst fiyat limitinde Trendyol’un önerdiği komisyonla kalan tutar, bugünkü fiyatla kalan tutarla karşılaştırılır.',
  ADVANTAGE: 'Her etiketin üst fiyatı, düştüğü komisyon tarifesi bandıyla hesaplanır; tarife yüklü değilse oran bilinmez.',
  FLASH: 'Flaşta komisyon, tarifeye dahil ürünlerde flaşın başladığı haftanın bandından, diğerlerinde mevcut komisyondan alınır.'
}
const pageSize = 50

const money = (value: number) => `${twoDecimals.format(value)} ₺`
const signed = (value: number) => `${value < 0 ? '− ' : ''}${money(Math.abs(value))}`

// A price's profit with its share of the cost; a range when a model's variants' costs differ.
export function leavesText(price: PromotionPrice) {
  if (price.rate === null) return 'Komisyon bilinmiyor'
  if (price.remaining === null) return 'Maliyet girilmemiş'
  if (price.remainingHigh != null) return `${signed(price.remaining)} – ${signed(price.remainingHigh)} Kâr`
  return profitText(price.remaining, price.costs)
}

// The profit badge of a price, opening its calculation; the reason it is not known otherwise.
function PriceProfit({ price, title, tag }: { price: PromotionPrice; title?: string; tag?: string }) {
  if (price.rate === null) return <b className="unit-profit-badge is-unknown">Komisyon bilinmiyor</b>
  return <ProfitBadge price={price} title={title} tag={tag} missing="Maliyet girilmemiş" label={price.remainingHigh != null ? leavesText(price) : undefined} />
}

// Rows by model, colour and size (S, M, L, XL …), as the commission tariff lists them.
export function byModel<T extends { modelCode: string | null; color: string | null; productName: string | null }>(rows: T[], size: (row: T) => string | null): T[] {
  return [...rows].sort((a, b) => (a.modelCode ?? a.productName ?? '').localeCompare(b.modelCode ?? b.productName ?? '', 'tr')
    || (a.color ?? '').localeCompare(b.color ?? '', 'tr') || compareOptionValues('Beden', size(a) ?? '', size(b) ?? ''))
}

// A row matches the search by its name, model code, seller SKU or one of its barcodes.
export function matches(row: OfferProduct & { barcode?: string; barcodes?: string[]; sellerSku?: string | null }, search: string) {
  const term = search.trim().toLocaleLowerCase('tr')
  if (!term) return true
  return [row.productName, row.modelCode, row.barcode, row.sellerSku, ...(row.barcodes ?? [])].some(value => value?.toLocaleLowerCase('tr').includes(term))
}

// On a phone a price's card is headed by its column (heading), and the one the product is in now is tagged Şu An.
function PhoneHead({ heading, current }: { heading?: string; current?: boolean }) {
  return <>
    {heading && <span className="commission-seg-n">{heading}</span>}
    {current && <em className="commission-now-tag">Şu An</em>}
  </>
}

function PriceCard({ price, label, highlight, heading, current }: { price: PromotionPrice; label?: ReactNode; highlight?: boolean; heading?: string; current?: boolean }) {
  const costHidden = useIsReadOnlyRole()
  const loss = !costHidden && price.remaining !== null && price.remaining < 0
  const unknown = price.rate === null || (!costHidden && price.remaining === null)
  return <div className={`commission-choice is-static${highlight ? ' is-picked' : ''}${loss ? ' is-loss' : ''}${unknown ? ' is-unknown' : ''}${current ? ' is-current' : ''}`}>
    <PhoneHead heading={heading} current={current} />
    <strong>{money(price.price)}</strong>
    {label && <small>{label}</small>}
    <span>{price.rate === null ? 'Komisyon oranı bilinmiyor' : `${rateText(price.rate)} komisyon, ${money(price.commission ?? 0)}`}</span>
    <PriceProfit price={price} title={money(price.price)} tag={typeof label === 'string' ? label : undefined} />
  </div>
}

function ProductCell({ row, detail, code }: { row: OfferProduct; detail: ReactNode; code: ReactNode }) {
  return <div className="commission-product-cell">
    <ProductImage url={row.imageUrl} title={row.productName ?? '—'} initial={(row.productName ?? '?').slice(0, 1)} />
    <span>
      <span className="promotion-product-name">{row.productName ?? '—'}</span>
      <small>{detail}</small>
      <small className="promotion-code">{code}</small>
    </span>
  </div>
}

const none = <span className="commission-choice-none">—</span>
const modelLine = (row: OfferProduct, size?: string | null) => [row.modelCode, row.color, size].filter(Boolean).join(', ') || '—'

export function PromotionOffersPanel({ connectionId, kind }: { connectionId: string; kind: PromotionKind }) {
  const client = useQueryClient()
  const costHidden = useIsReadOnlyRole()
  const input = useRef<HTMLInputElement>(null)
  const [dragging, setDragging] = useState(false)
  const [message, setMessage] = useState<PanelMessage | null>(null)
  const [confirm, confirmDialog] = useConfirmDialog()
  const offers = useQuery({ queryKey: queryKeys.promotionOffers(connectionId), queryFn: ({ signal }) => hubApi<PromotionSummary[]>(`/connections/${connectionId}/promotion-offers`, { signal }) })
  const summary = offers.data?.find(offer => offer.kind === kind) ?? null
  const detail = useQuery({ queryKey: queryKeys.promotionOffer(connectionId, kind, summary?.uploadedAt), queryFn: ({ signal }) => hubApi<Detail>(`/connections/${connectionId}/promotion-offers/${kind}`, { signal }), enabled: summary !== null })
  const upload = useMutation({
    mutationFn: (file: File) => {
      const body = new FormData()
      body.append('file', file)
      return hubApi<UploadResult>(`/connections/${connectionId}/promotion-offers`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey('promotion-offer') }, body })
    },
    onSuccess: async result => {
      const other = result.offer.kind !== kind ? ` Bu bir ${promotionTitles[result.offer.kind]} dosyası; o sayfada gösteriliyor.` : ''
      setMessage({
        kind: result.skippedRows || other ? 'info' : 'success',
        text: `${promotionTitles[result.offer.kind]}: ${result.offer.rowCount.toLocaleString('tr-TR')} satır yüklendi${result.skippedRows ? `, ${result.skippedRows.toLocaleString('tr-TR')} satır okunamadı` : ''}.${other}`,
        warnings: result.warnings
      })
      await client.invalidateQueries({ queryKey: queryKeys.promotionOffers(connectionId) })
    },
    onError: reason => setMessage({ kind: 'error', text: reason instanceof Error ? reason.message : 'Dosya yüklenemedi.' })
  })
  const remove = useMutation({
    mutationFn: () => hubApi<ApiAnswer<'deleteConnectionsByConnectionIdPromotionOffersByKind'>>(
      `/connections/${connectionId}/promotion-offers/${kind}`,
      { method: 'DELETE', headers: { 'Idempotency-Key': newIdempotencyKey('promotion-offer-delete') } }
    ),
    onSuccess: async () => { setMessage({ kind: 'success', text: 'Dosya silindi.' }); await client.invalidateQueries({ queryKey: queryKeys.promotionOffers(connectionId) }) },
    onError: reason => setMessage({ kind: 'error', text: reason instanceof Error ? reason.message : 'Dosya silinemedi.' })
  })
  const choose = (file: File | undefined) => {
    // One file at a time: a second one dropped meanwhile would go up beside it.
    if (!file || upload.isPending) return
    if (!file.name.toLowerCase().endsWith('.xlsx')) { setMessage({ kind: 'error', text: 'Yalnız Trendyol’dan indirilen .xlsx dosyası yüklenebilir.' }); return }
    setMessage(null)
    upload.mutate(file)
  }
  const onDrop = (event: DragEvent<HTMLDivElement>) => { event.preventDefault(); setDragging(false); choose(event.dataTransfer.files[0]) }
  const askDelete = async () => {
    if (
      !summary || !(await confirm({ title: 'Dosya Silinsin mi?', message: `${promotionTitles[kind]} dosyası (${summary.fileName}) ve ${summary.rowCount.toLocaleString('tr-TR')} satırı silinecek.`, confirmLabel: 'Dosyayı Sil', destructive: true }))
    ) return
    remove.mutate()
  }

  return <section className="panel commission-tariffs promotion-offers" aria-labelledby={`promotion-${kind}-title`}>
    <div className="cs-sec-head">
      <h3 id={
        `promotion-${kind}-title`
      }>
        {promotionTitles[kind]}
        <TitleHint label={
          promotionTitles[kind]
        }>
          {
            costHidden ? 'Dosyadaki fiyatlar ve her fiyatta ödenen komisyon gösterilir. Pazaryerine hiçbir şey gönderilmez.' : <>
              {
                promotionHelp[kind]
              } Kâr, komisyon, ürün maliyeti (KDV dahil kabul edilir), mağazanın kargo tarifesi, 13,19 TL hizmet bedeli, %1 stopaj ve Net KDV düşülerek hesaplanır; maliyet, KDV oranı ya da kargo tarifesi yoksa bilinmez. Pazaryerine hiçbir şey gönderilmez.</>
          }
        </TitleHint>
      </h3>
    </div>
    <div className={`commission-dropzone${dragging ? ' is-dragging' : ''}`} onDragOver={event => { event.preventDefault(); setDragging(true) }} onDragLeave={() => setDragging(false)} onDrop={onDrop}>
      <strong>{upload.isPending ? 'Dosya okunuyor…' : `${promotionTitles[kind]} dosyasını buraya bırakın`}</strong>
      <span>Trendyol satıcı panelinden indirilen .xlsx dosyası, en fazla 10 MiB</span>
      <small className="commission-validity-note">Yeni dosya yüklenince önceki dosya ve satırları silinir.</small>
      <button type="button" className="secondary" disabled={upload.isPending} onClick={() => input.current?.click()}>Dosya Seç</button>
      <input ref={input} type="file" accept=".xlsx,application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" hidden onChange={event => { choose(event.target.files?.[0]); event.target.value = '' }} />
    </div>
    {
      message && <div className={
        `commission-message is-${message.kind}`
      }
        role={
        message.kind === 'error' ? 'alert' : 'status'
      }>
        <p>{message.text}</p>
        {message.warnings?.length ? <ul>{message.warnings.map(warning => <li key={warning}>{warning}</li>)}</ul> : null}
      </div>
    }
    {offers.isLoading && <Busy />}
    {offers.isError && <ErrorBox error={offers.error} onRetry={() => void offers.refetch()} />}
    {offers.data && !summary && <EmptyState icon="promotion" title="Henüz Dosya Yok">Henüz {promotionTitles[kind]} dosyası yüklenmedi.</EmptyState>}
    {summary && <div className="commission-period is-on">
      <div className="commission-period-main">
        <span className="commission-period-title">{summary.periodText ?? summary.fileName}</span>
        <small>
          {
            summary.rowCount.toLocaleString('tr-TR')
          } {
            kind === 'FLASH' ? 'model' : 'ürün'
          }, {
            summary.matchedRowCount.toLocaleString('tr-TR')
          } barkod panelde eşleşti, {
            summary.fileName
          }, {
            formatIstanbul(summary.uploadedAt, { dateStyle: 'medium', timeStyle: 'short' })
          }
        </small>
      </div>
      <button type="button" className="secondary commission-period-delete is-danger-outline" disabled={remove.isPending} onClick={() => void askDelete()}>Sil</button>
    </div>}
    {summary && detail.isLoading && <Busy />}
    {detail.isError && <ErrorBox error={detail.error} onRetry={() => void detail.refetch()} />}
    {detail.data?.plus && <PlusTable rows={detail.data.plus} />}
    {detail.data?.advantage && <AdvantageTable rows={detail.data.advantage} />}
    {detail.data?.flash && <FlashTable rows={detail.data.flash} />}
    {confirmDialog}
  </section>
}

// A product's rows by model and colour (a row without a model code alone), in the order they come.
export function groupOffers<T extends { modelCode: string | null; color: string | null }>(rows: T[], keyOf: (row: T) => string): Array<[string, T[]]> {
  const groups = new Map<string, T[]>()
  for (const row of rows) {
    const model = row.modelCode?.trim()
    const key = model ? `${model}|${row.color?.trim() ?? ''}` : keyOf(row)
    groups.set(key, [...(groups.get(key) ?? []), row])
  }
  return [...groups]
}

// The filter of a promotion page, as the commission tariff's: name, barcode, model code, a stock range, category and
// brand, and a column (an offered price) with a range of what it leaves in lira and as a share of the price.
export type OfferFilter = { name: string; barcode: string; model: string; minStock: string; maxStock: string; category: string; brand: string; column: string; minProfit: string; maxProfit: string; minShare: string; maxShare: string
  // The phone's search box: the name, model code, seller SKU or a barcode at once.
  search?: string }
export const noOfferFilter: OfferFilter = { name: '', barcode: '', model: '', minStock: '', maxStock: '', category: '', brand: '', column: '', minProfit: '', maxProfit: '', minShare: '', maxShare: '' }
type OfferRow = OfferProduct & { barcode?: string; barcodes?: string[]; sellerSku?: string | null }

// A filter bound typed the Turkish way ("1.250" is 1250, "12,5" twelve and a half), as the commission tariff filters read it.
const number = (text: string) => parseTrNumber(text)
const has = (value: string | null | undefined, term: string) => !term.trim() || (value ?? '').toLocaleLowerCase('tr').includes(term.trim().toLocaleLowerCase('tr'))

// Whether a row passes the filter; prices(row, column) are the offered prices of the picked column (a model's sizes may
// leave different amounts: the least counts). A profit range needs a known commission and cost.
export function keepOffer<T extends OfferRow>(row: T, filter: OfferFilter, prices: (row: T, column: string) => PromotionPrice[]): boolean {
  if (filter.search && !matches(row, filter.search)) return false
  if (!has(row.productName, filter.name) || !has(row.modelCode, filter.model)) return false
  if (filter.barcode.trim() && ![row.barcode, row.sellerSku, ...(row.barcodes ?? [])].some(code => code && has(code, filter.barcode))) return false
  if (filter.category && row.category !== filter.category) return false
  if (filter.brand && row.brand !== filter.brand) return false
  const minStock = number(filter.minStock), maxStock = number(filter.maxStock)
  if ((minStock !== null || maxStock !== null) && (row.stock == null || (minStock !== null && row.stock < minStock) || (maxStock !== null && row.stock > maxStock))) return false
  const ranges = [number(filter.minProfit), number(filter.maxProfit), number(filter.minShare), number(filter.maxShare)] as const
  if (!filter.column || ranges.every(value => value === null)) return true
  const [minProfit, maxProfit, minShare, maxShare] = ranges
  return prices(row, filter.column).some(price => {
    if (price.remaining === null || price.rate === null) return false
    const share = onCost(price.remaining, price.costs)
    return (minProfit === null || price.remaining >= minProfit) && (maxProfit === null || price.remaining <= maxProfit)
      && (minShare === null || (share !== null && share >= minShare)) && (maxShare === null || (share !== null && share <= maxShare))
  })
}

// The filter panel: the fields are typed first and applied with Filtrele (Enter too); Temizle empties them.
function OfferFilters({ value, rows, columns, onApply }: { value: OfferFilter; rows: OfferRow[]; columns: Array<[string, string]>; onApply: (filter: OfferFilter) => void }) {
  const [draft, setDraft] = useState(value)
  // READONLY sees no cost or profit (CostProfitVisibility): the column and profit-range filters are not offered.
  const costHidden = useIsReadOnlyRole()
  const set = (key: keyof OfferFilter) => (event: { target: { value: string } }) => setDraft(current => ({ ...current, [key]: event.target.value }))
  const categories = useMemo(() => [...new Set(rows.flatMap(row => row.category ? [row.category] : []))].sort((a, b) => a.localeCompare(b, 'tr')), [rows])
  const brands = useMemo(() => [...new Set(rows.flatMap(row => row.brand ? [row.brand] : []))].sort((a, b) => a.localeCompare(b, 'tr')), [rows])
  // On phones the fields stay closed behind a Filtre button (with the number of filters applied) and open as a sheet.
  const [open, setOpen] = useState(false)
  const activeCount = [value.name, value.barcode, value.model, value.minStock || value.maxStock, value.category, value.brand,
    !costHidden && value.column && (value.minProfit || value.maxProfit || value.minShare || value.maxShare)].filter(Boolean).length
  const apply = (event?: FormEvent) => { event?.preventDefault(); onApply(draft); setOpen(false) }
  return <div className="commission-filter-wrap">
    <button type="button" className="secondary commission-filter-toggle" aria-expanded={open} onClick={() => setOpen(current => !current)}>
      <UiIcon name="filter" />Filtre{activeCount > 0 && <em>{activeCount}</em>}
    </button>
    {open && <SheetScrim onClose={() => setOpen(false)} />}
  <form className={`commission-filters is-collapsible${open ? ' is-open' : ''}`} onSubmit={apply} aria-label="Ürün filtreleri">
    <SheetHead title="Filtre" />
    <FilterField label="Ürün Adı"><SearchInput nativeClear value={draft.name} onChange={set('name')} onSearch={() => apply()} /></FilterField>
    <FilterField label="Barkod"><SearchInput nativeClear value={draft.barcode} onChange={set('barcode')} onSearch={() => apply()} /></FilterField>
    <FilterField label="Model Kodu"><SearchInput nativeClear value={draft.model} onChange={set('model')} onSearch={() => apply()} /></FilterField>
    <FilterRange label="Stok" inputMode="numeric" min={draft.minStock} max={draft.maxStock} onMin={set('minStock')} onMax={set('maxStock')} minLabel="En az stok" maxLabel="En çok stok" />
    <FilterField label="Kategori">
      <PanelSelect ariaLabel="Kategori"
        value={
        draft.category
      }
        disabled={
        !categories.length
      }
        options={
        [{ value: '', label: 'Tümü' }, ...categories.map(item => ({ value: item, label: item }))]
      }
        onChange={
        value => set('category')({ target: { value } })
      } />
    </FilterField>
    <FilterField label="Marka">
      <PanelSelect ariaLabel="Marka" value={draft.brand} disabled={!brands.length} options={[{ value: '', label: 'Tümü' }, ...brands.map(item => ({ value: item, label: item }))]} onChange={value => set('brand')({ target: { value } })} />
    </FilterField>
    {
      !costHidden && <FilterField label="Kolon Seçimi"
        className="commission-filter-band">
        <PanelSelect ariaLabel="Kolon Seçimi" value={draft.column} options={[{ value: '', label: 'Seçilmedi' }, ...columns.map(([key, label]) => ({ value: key, label }))]} onChange={value => set('column')({ target: { value } })} />
      </FilterField>
    }
    {!costHidden && draft.column && <div className="commission-filter-profit">
      <FilterRange label="Kâr Tutarı (₺)" inputMode="decimal" min={draft.minProfit} max={draft.maxProfit} onMin={set('minProfit')} onMax={set('maxProfit')} minLabel="En az kâr tutarı (₺)" maxLabel="En çok kâr tutarı (₺)" />
      <FilterRange label="Kâr Oranı (%)" inputMode="decimal" min={draft.minShare} max={draft.maxShare} onMin={set('minShare')} onMax={set('maxShare')} minLabel="En az kâr oranı (%)" maxLabel="En çok kâr oranı (%)" />
    </div>}
    {rows.length > 0 && !categories.length && !brands.length && <p className="commission-filter-note">Kategori ve marka bu dosyada okunmadı: dosya önceden yüklendi. Aynı dosyayı yeniden yüklediğinizde dolar.</p>}
    <FilterActions canClear={
      filterHasValue(draft) || filterHasValue(value)
    }
      canApply={
      filterEntries(draft) !== filterEntries(value)
    }
      onClear={
      () => { setDraft(noOfferFilter); onApply(value.search ? { ...noOfferFilter, search: value.search } : noOfferFilter); setOpen(false) }
    } />
  </form>
  </div>
}

// The filter and a page of 50 model groups over a list.
function useGroupedListing<T extends OfferRow>(rows: T[], prices: (row: T, column: string) => PromotionPrice[], keyOf: (row: T) => string) {
  const [filter, setFilter] = useState<OfferFilter>(noOfferFilter)
  const [page, setPage] = useState(0)
  const shown = useMemo(() => rows.filter(row => keepOffer(row, filter, prices)), [rows, filter, prices])
  const groups = useMemo(() => groupOffers(shown, keyOf), [shown, keyOf])
  const pageCount = Math.max(1, Math.ceil(groups.length / pageSize))
  const current = Math.min(page, pageCount - 1)
  return { filter, shown, groups: groups.slice(current * pageSize, current * pageSize + pageSize), page: current, pageCount, onFilter: (value: OfferFilter) => { setFilter(value); setPage(0) }, onPage: setPage }
}
type Listing = { page: number; pageCount: number; onPage: (page: number) => void }

// The panel and the line of counts over a table.
// Phones: the search box over the whole width and the Filtre button under it, opening the filter as a bottom sheet.
function ListingHead<T extends OfferRow>({ listing, rows, columns, summary, phone }: { listing: { filter: OfferFilter; onFilter: (filter: OfferFilter) => void }; rows: T[]; columns: Array<[string, string]>; summary: string; phone: boolean }) {
  const filters = <OfferFilters key={JSON.stringify(listing.filter)} value={listing.filter} rows={rows} columns={columns} onApply={listing.onFilter} />
  return <>
    {phone ? <div className="commission-phone-toolbar is-single">
      <PhoneSearch value={listing.filter.search ?? ''} onSearch={search => listing.onFilter({ ...listing.filter, search })} />
      {filters}
    </div> : filters}
    <div className="commission-plan-bar"><span className="commission-plan-count" role="status">{summary}</span></div>
  </>
}

// What a price leaves over Plus against now: one product's difference, or the range of a model's sizes.
const gainBadge = (gain: number) => <em className={`promotion-gain ${gain > 0 ? 'is-up' : 'is-down'}`}>{gain > 0 ? '+ ' : ''}{signed(gain)}</em>
const gainsBadge = (gains: number[]) => <em className={`promotion-gain ${Math.max(...gains) > 0 ? 'is-up' : 'is-down'}`}>{amountRange(gains)}</em>
// The difference as the last card of a phone card's row.
const gainCard = (badge: ReactNode) => <div className="commission-choice is-static promotion-gain-card"><span className="commission-seg-n">Fark</span>{badge}</div>

// The products of a page on a phone: a card each with its picture, name, codes and stock, its price now with the rate it
// pays now, and its offered prices as a row of cards that slides sideways; a model opens onto its rows (sizes, or a
// flash offer's days), each with its own price, stock and cards.
function OfferCards<T extends OfferProduct>({ groups, label, now, stocks, nowNote, cards, groupCards }: {
  groups: Array<[string, T[]]>; label: RowLabel<T>; now: (row: T) => PromotionPrice | null; stocks: (rows: T[]) => Array<number | null>
  nowNote?: (rows: T[]) => ReactNode; cards: (row: T) => ReactNode; groupCards: (rows: T[]) => ReactNode
}) {
  const [opened, setOpened] = useState<Set<string>>(() => new Set())
  // READONLY is not given the product cost by the server (CostVisibility): the cost is left out of the row codes.
  const costHidden = useIsReadOnlyRole()
  if (!groups.length) return <EmptyState icon="products" title="Ürün Bulunamadı">Filtreye uyan ürün yok.</EmptyState>
  const stockText = (values: Array<number | null>) => values.some(stock => stock != null) ? values.reduce<number>((sum, stock) => sum + (stock ?? 0), 0).toLocaleString('tr-TR', { maximumFractionDigits: 0 }) : '—'
  const priceText = (rows: T[]) => { const known = rows.flatMap(row => { const price = now(row)?.price; return price == null ? [] : [price] }); return known.length ? priceRange(known) : '—' }
  return <div className="commission-cards">{groups.map(([key, rows]) => {
    const single = rows.length === 1
    const first = single ? rows[0] : rows.find(row => row.imageUrl) ?? rows[0]
    const open = opened.has(key)
    const rates = [...new Set(rows.flatMap(row => { const rate = now(row)?.rate; return rate == null ? [] : [rate] }))]
    const name = first.productName ?? '—'
    return <article key={key} className="commission-card">
      <div className="commission-card-head">
        <ProductImage url={first.imageUrl} title={name} initial={(first.productName ?? '?').slice(0, 1)} />
        <span>
          <span className="commission-card-name">{name}</span>
          <small>{modelLine(first)}{single ? <>, {label.title(first)}</> : null}, Stok {stockText(stocks(rows))}</small>
          <small className="promotion-code">{single ? label.code(first, costHidden) : `${rows.length.toLocaleString('tr-TR')} ${label.unit}`}</small>
        </span>
      </div>
      <div className="commission-card-now">
        <span>Güncel <b>{priceText(rows)}</b></span>
        {rates.length > 0 && <em>Şu an {rates.length === 1 ? rateText(rates[0]) : `${rateText(Math.min(...rates))} – ${rateText(Math.max(...rates))}`}</em>}
      </div>
      {nowNote?.(rows)}
      <div className="commission-ruler" role="group" aria-label={`${name} teklifleri`}>{single ? cards(first) : groupCards(rows)}</div>
      {!single && open && <div className="commission-sizes">{rows.map(row => <div key={label.key(row)} className="commission-size">
        <span className="commission-size-head"><b>{label.title(row)}</b><span>{priceText([row])}, Stok {stockText([row.stock])}</span></span>
        <small className="promotion-code">{label.code(row, costHidden)}</small>
        <div className="commission-ruler" role="group" aria-label={`${label.key(row)} teklifleri`}>{cards(row)}</div>
      </div>)}</div>}
      {!single && <button type="button" className="secondary commission-sizes-toggle" aria-expanded={open}
        onClick={() => setOpened(current => { const next = new Set(current); if (open) next.delete(key); else next.add(key); return next })}>
        {open ? label.less : label.more(rows.length)}
      </button>}
    </article>
  })}</div>
}

// A model's prices in one card: the range of its sizes' prices, rates and what they leave.
function RangeCard({ prices, label, heading, current }: { prices: PromotionPrice[]; label?: ReactNode; heading?: string; current?: boolean }) {
  const rates = [...new Set(prices.flatMap(price => price.rate === null ? [] : [price.rate]))]
  const lefts = prices.flatMap(price => price.remaining === null ? [] : [price.remaining, ...(price.remainingHigh != null ? [price.remainingHigh] : [])])
  const costHidden = useIsReadOnlyRole()
  const unknown = rates.length === 0 || (!costHidden && lefts.length === 0)
  return <div className={`commission-choice is-static is-model${unknown ? ' is-unknown' : !costHidden && Math.min(...lefts) < 0 ? ' is-loss' : ''}${current ? ' is-current' : ''}`}>
    <PhoneHead heading={heading} current={current} />
    <strong>{priceRange(prices.map(price => price.price))}</strong>
    {label && <small>{label}</small>}
    <span>{rates.length === 0 ? 'Komisyon oranı bilinmiyor' : rates.length === 1 ? `${rateText(rates[0])} komisyon` : `${rateText(Math.min(...rates))} – ${rateText(Math.max(...rates))} komisyon`}</span>
    {(() => {
      // The badge opens the price leaving the least.
      const least = prices.filter(price => price.remaining !== null && price.rate !== null).sort((a, b) => a.remaining! - b.remaining!)[0]
      if (rates.length === 0) return <b className="unit-profit-badge is-unknown">Komisyon bilinmiyor</b>
      return <ProfitBadge price={least ?? prices[0]} missing="Maliyet girilmemiş" label={lefts.length && Math.min(...lefts) !== Math.max(...lefts) ? `${amountRange(lefts)} Kâr` : undefined}
        aside={lefts.length && Math.min(...lefts) !== Math.max(...lefts) ? 'En az kâr bırakan beden' : undefined} />
    })()}
  </div>
}

// The stock and the current price, as plain figures: the price alone, or the range of a model's sizes.
const stockCell = (stocks: Array<number | null>) => <td className="commission-stock">{stocks.some(stock => stock != null) ? stocks.reduce<number>((sum, stock) => sum + (stock ?? 0), 0).toLocaleString('tr-TR', { maximumFractionDigits: 0 }) : '—'}</td>
const priceCell = (prices: Array<number | null | undefined>, extra?: ReactNode) => {
  const known = prices.filter((price): price is number => price != null)
  return <td><span className="commission-price">{known.length ? priceRange(known) : '—'}</span>{extra}</td>
}

// How a row of a model is told apart from the model's other rows (a size, or a flash offer's dates).
// On a phone a model's button opens its rows (more) and closes them (less).
type RowLabel<T> = { key: (row: T) => string; title: (row: T) => ReactNode; code: (row: T, costHidden: boolean) => ReactNode; unit: string; more: (count: number) => string; less: string }

// The rows of a page: a model with more rows is one row (its picture, name, colour and its rows' ranges) that opens
// onto them; a model of one row is that row.
function GroupedRows<T extends OfferProduct>({ groups, label, cells, groupCells }: {
  groups: Array<[string, T[]]>; label: RowLabel<T>; cells: (row: T) => ReactNode; groupCells: (rows: T[]) => ReactNode
}) {
  const [opened, setOpened] = useState<Set<string>>(() => new Set())
  const costHidden = useIsReadOnlyRole()
  return <>{groups.map(([key, rows]) => {
    if (
      rows.length === 1
    ) return <tr key={
      key
    }>
      <td className="commission-expand" />
      <th scope="row"><ProductCell row={rows[0]} detail={<>{modelLine(rows[0])}, {label.title(rows[0])}</>} code={label.code(rows[0], costHidden)} /></th>
      {cells(rows[0])}
    </tr>
    const first = rows.find(row => row.imageUrl) ?? rows[0]
    const open = opened.has(key)
    return <Fragment key={key}>
      <tr className="is-model">
        <td className="commission-expand"><button type="button" className="commission-model-toggle" aria-expanded={open} aria-label={`${rows.length.toLocaleString('tr-TR')} ${label.unit} ${open ? 'gizle' : 'göster'}`}
          onClick={() => setOpened(current => { const next = new Set(current); if (open) next.delete(key); else next.add(key); return next })}><UiIcon name="chevronRight" size={16} /></button></td>
        <th scope="row"><ProductCell row={first} detail={modelLine(first)} code={<span className="commission-model-count">{rows.length.toLocaleString('tr-TR')} {label.unit}</span>} /></th>
        {groupCells(rows)}
      </tr>
      {open && rows.map(row => <tr key={label.key(row)} className="is-variant">
        <td className="commission-expand" />
        <th scope="row"><span className="commission-variant-cell"><span className="commission-product">{label.title(row)}</span><small>{label.code(row, costHidden)}</small></span></th>
        {cells(row)}
      </tr>)}
    </Fragment>
  })}</>
}

function Pager({ listing }: { listing: Listing }) {
  if (listing.pageCount <= 1) return null
  return <div className="commission-pager">
    <button type="button" className="secondary" disabled={listing.page === 0} onClick={() => listing.onPage(listing.page - 1)}>Önceki</button>
    <span>Sayfa {listing.page + 1} / {listing.pageCount}</span>
    <button type="button" className="secondary" disabled={listing.page + 1 >= listing.pageCount} onClick={() => listing.onPage(listing.page + 1)}>Sonraki</button>
  </div>
}

// A size of a Plus or advantage file: its size, barcode and cost.
const sizeLabel: RowLabel<{ barcode: string; size: string | null; costPrice: number | null }> = {
  key: row => row.barcode, unit: 'beden', more: count => `${count.toLocaleString('tr-TR')} Bedeni Ayrı Gör`, less: 'Bedenleri Gizle',
  title: row => row.size ?? row.barcode,
  code: (row, costHidden) => <>{row.barcode}{costHidden ? '' : `, ${row.costPrice !== null ? `Maliyet ${money(row.costPrice)}` : 'Maliyet girilmemiş'}`}</>
}
const byBarcode = (row: { barcode: string }) => row.barcode

const plusColumns: Array<[string, string]> = [['plus', 'Plus Teklifi']]
export const plusPrices = (row: PlusOffer) => row.plus ? [row.plus] : []

function PlusTable({ rows }: { rows: PlusOffer[] }) {
  const sorted = useMemo(() => byModel(rows, row => row.size), [rows])
  const listing = useGroupedListing(sorted, plusPrices, byBarcode)
  const gains = listing.shown.filter(row => row.gain !== null && row.gain > 0).length
  const losses = listing.shown.filter(row => row.gain !== null && row.gain <= 0).length
  const phone = useMediaQuery(phoneQuery)
  // READONLY sees no profit (CostProfitVisibility): no Fark (what Plus leaves over now) and no count of who gains.
  const costHidden = useIsReadOnlyRole()
  return <div className="commission-rows">
    <ListingHead listing={listing} rows={rows} columns={plusColumns} phone={phone}
      summary={
        costHidden ? `${listing.shown.length.toLocaleString('tr-TR')} ürün` : `${listing.shown.length.toLocaleString('tr-TR')} ürün, Plus’ta ${gains.toLocaleString('tr-TR')} ürün daha çok, ${losses.toLocaleString('tr-TR')} ürün daha az bırakıyor`
      } />
    {phone ? <OfferCards groups={listing.groups} label={sizeLabel} now={row => row.now} stocks={group => group.map(row => row.stock)}
      cards={row => <>
        {row.plus && <PriceCard price={row.plus} heading="Plus Teklifi" label="Plus fiyat üst limiti" highlight={!costHidden && row.gain !== null && row.gain > 0} />}
        {!costHidden && row.gain !== null && gainCard(gainBadge(row.gain))}
      </>}
      groupCards={group => {
        const gains = group.flatMap(row => row.gain === null ? [] : [row.gain])
        return <>
          {group.some(row => row.plus) && <RangeCard prices={group.flatMap(row => row.plus ? [row.plus] : [])} heading="Plus Teklifi" label="Plus fiyat üst limiti" />}
          {!costHidden && gains.length > 0 && gainCard(gainsBadge(gains))}
        </>
      }} />
    : <div className="commission-table-wrap"><table className="commission-table is-plan promotion-table">
      <thead>
        <tr>
          <th scope="col" className="commission-expand" aria-label="Bedenler" />
          <th scope="col">Ürün</th>
          <th scope="col" className="commission-stock">Stok</th>
          <th scope="col">Güncel Fiyat</th>
          <th scope="col">Plus Teklifi</th>
          {!costHidden && <th scope="col">Fark</th>}
        </tr>
      </thead>
      <tbody><GroupedRows groups={listing.groups} label={sizeLabel} cells={row => <>
        {stockCell([row.stock])}
        {priceCell([row.now?.price])}
        <td>{row.plus ? <PriceCard price={row.plus} label="Plus fiyat üst limiti" highlight={!costHidden && row.gain !== null && row.gain > 0} /> : none}</td>
        {!costHidden && <td>{row.gain === null ? none : gainBadge(row.gain)}</td>}
      </>} groupCells={group => {
        const gains = group.flatMap(row => row.gain === null ? [] : [row.gain])
        return <>
          {stockCell(group.map(row => row.stock))}
          {priceCell(group.map(row => row.now?.price))}
          <td>{group.some(row => row.plus) ? <RangeCard prices={group.flatMap(row => row.plus ? [row.plus] : [])} label="Plus fiyat üst limiti" /> : none}</td>
          {!costHidden && <td>{gains.length === 0 ? none : gainsBadge(gains)}</td>}
        </>
      }} /></tbody>
    </table></div>}
    <Pager listing={listing} />
  </div>
}

// Trendyol's names of the three advantage labels, one star to three.
export const starNames: Record<number, string> = { 1: 'Avantajlı Ürün', 2: 'Çok Avantajlı Ürün', 3: 'Süper Avantajlı Ürün' }
export const starText = (stars: number) => stars === 0 ? 'Etiket yok' : `${'★'.repeat(stars)} ${starNames[stars]}`
const advantageColumns: Array<[string, string]> = [1, 2, 3].map(star => [String(star), starNames[star]])
export const advantagePrices = (row: AdvantageOffer, column: string) => row.stars.filter(item => String(item.star) === column).map(item => item.price)

function AdvantageTable({ rows }: { rows: AdvantageOffer[] }) {
  const sorted = useMemo(() => byModel(rows, row => row.size), [rows])
  const listing = useGroupedListing(sorted, advantagePrices, byBarcode)
  const unstarred = listing.shown.filter(row => row.currentStars === 0).length
  const stars = (values: number[]) => {
    const distinct = [...new Set(values)].sort()
    return <small className={`promotion-stars is-${Math.max(...distinct)}`}>{distinct.length === 1 ? starText(distinct[0]) : distinct.map(star => starNames[star] ?? 'Etiket yok').join(' – ')}</small>
  }
  const phone = useMediaQuery(phoneQuery)
  return <div className="commission-rows">
    <ListingHead listing={listing} rows={rows} columns={advantageColumns} phone={phone}
      summary={`${listing.shown.length.toLocaleString('tr-TR')} ürün, şu an ${(listing.shown.length - unstarred).toLocaleString('tr-TR')} ürün etiketli, ${unstarred.toLocaleString('tr-TR')} ürün etiketsiz`} />
    {/* On a phone the label a product has now is its card's Şu An tag (the table marks it as the picked card). */}
    {phone ? <OfferCards groups={listing.groups} label={sizeLabel} now={row => row.now} stocks={group => group.map(row => row.stock)}
      nowNote={group => stars(group.map(row => row.currentStars))}
      cards={row => [1, 2, 3].map(star => {
        const offer = row.stars.find(item => item.star === star)
        return offer ? <PriceCard key={star} price={offer.price} heading={starNames[star]} label={offer.min !== null ? `${money(offer.min)} – ${money(offer.max)}` : `En fazla ${money(offer.max)}`} current={row.currentStars === star} /> : null
      })}
      groupCards={group => [1, 2, 3].map(star => {
        const offers = group.flatMap(row => row.stars.filter(item => item.star === star))
        return offers.length ? <RangeCard key={star} prices={offers.map(item => item.price)} heading={starNames[star]} label={`En fazla ${priceRange(offers.map(item => item.max))}`} current={group.some(row => row.currentStars === star)} /> : null
      })} />
    : <div className="commission-table-wrap"><table className="commission-table is-plan promotion-table">
      <thead>
        <tr>
          <th scope="col" className="commission-expand" aria-label="Bedenler" />
          <th scope="col">Ürün</th>
          <th scope="col" className="commission-stock">Stok</th>
          <th scope="col">Güncel Fiyat</th>
          {[1, 2, 3].map(star => <th scope="col" key={star}>{starNames[star]}</th>)}
        </tr>
      </thead>
      <tbody><GroupedRows groups={listing.groups} label={sizeLabel} cells={row => <>
        {stockCell([row.stock])}
        {priceCell([row.now?.price], stars([row.currentStars]))}
        {[1, 2, 3].map(star => {
          const offer = row.stars.find(item => item.star === star)
          return <td key={star}>{offer ? <PriceCard price={offer.price} label={offer.min !== null ? `${money(offer.min)} – ${money(offer.max)}` : `En fazla ${money(offer.max)}`} highlight={row.currentStars === star} /> : none}</td>
        })}
      </>} groupCells={group => <>
        {stockCell(group.map(row => row.stock))}
        {priceCell(group.map(row => row.now?.price), stars(group.map(row => row.currentStars)))}
        {[1, 2, 3].map(star => {
          const offers = group.flatMap(row => row.stars.filter(item => item.star === star))
          return <td key={star}>{offers.length ? <RangeCard prices={offers.map(item => item.price)} label={`En fazla ${priceRange(offers.map(item => item.max))}`} /> : none}</td>
        })}
      </>} /></tbody>
    </table></div>}
    <Pager listing={listing} />
  </div>
}

const losesInFlash = (row: FlashOffer) => row.slots.some(slot => slot.price.remaining !== null && slot.price.remaining < 0)
export const flashPrices = (row: FlashOffer, column: string) => row.slots.filter(slot => slot.slot === column).map(slot => slot.price)

// A flash offer of a model's colour: its days (a colour can be offered on several), its sizes and cost.
const flashKey = (row: FlashOffer) => `${row.barcodes.join(',')}|${row.slots.map(slot => slot.start).join(',')}`
const flashDays = (row: FlashOffer) => [...new Set(row.slots.map(slot => slot.start?.slice(0, 10)).filter(Boolean))].join(', ') || 'Tarih yok'
const flashLabel: RowLabel<FlashOffer> = {
  key: flashKey, unit: 'flaş teklifi', more: count => `${count.toLocaleString('tr-TR')} Flaş Teklifini Ayrı Gör`, less: 'Teklifleri Gizle',
  title: flashDays,
  code: (
    row,
    costHidden
  ) => <>
    {row.barcodes.length} beden{row.campaign ? ', Kampanyalı' : ''}
    {costHidden ? '' : `, ${row.costLow !== null && row.costHigh !== null ? `Maliyet ${row.costLow === row.costHigh ? money(row.costLow) : `${money(row.costLow)} – ${money(row.costHigh)}`}` : 'Maliyet eksik'}`}
  </>
}

function FlashTable({ rows }: { rows: FlashOffer[] }) {
  const sorted = useMemo(() => byModel(rows, () => null), [rows])
  const listing = useGroupedListing(sorted, flashPrices, flashKey)
  const slots = ['24 Saat', ...(rows.some(row => row.slots.some(slot => slot.slot === '3 Saat')) ? ['3 Saat'] : [])]
  const losses = listing.shown.filter(losesInFlash).length
  const phone = useMediaQuery(phoneQuery)
  const costHidden = useIsReadOnlyRole()
  return <div className="commission-rows">
    <ListingHead listing={listing} rows={rows} columns={slots.map(name => [name, `${name} Flaş`] as [string, string])} phone={phone}
      summary={costHidden ? `${listing.shown.length.toLocaleString('tr-TR')} flaş teklifi` : `${listing.shown.length.toLocaleString('tr-TR')} flaş teklifi, ${losses.toLocaleString('tr-TR')} teklif flaş fiyatında zarar ediyor`} />
    {/* A colour's stock is the same on each of its offers: counted once. */}
    {phone ? <OfferCards groups={listing.groups} label={flashLabel} now={row => row.now} stocks={group => [group[0].stock]}
      cards={row => slots.map(name => {
        const slot = row.slots.find(item => item.slot === name)
        return slot ? <PriceCard key={name} price={slot.price} heading={`${name} Flaş`} label={[slot.start, slot.end].filter(Boolean).join(' – ') || undefined} /> : null
      })}
      groupCards={group => slots.map(name => {
        const prices = group.flatMap(row => row.slots.filter(item => item.slot === name).map(item => item.price))
        return prices.length ? <RangeCard key={name} prices={prices} heading={`${name} Flaş`} label={`${prices.length} gün`} /> : null
      })} />
    : <div className="commission-table-wrap"><table className="commission-table is-plan promotion-table">
      <thead>
        <tr>
          <th scope="col" className="commission-expand" aria-label="Bedenler" />
          <th scope="col">Ürün</th>
          <th scope="col" className="commission-stock">Stok</th>
          <th scope="col">Güncel Fiyat</th>
          {slots.map(name => <th scope="col" key={name}>{name} Flaş</th>)}
        </tr>
      </thead>
      <tbody><GroupedRows groups={listing.groups} label={flashLabel} cells={row => <>
        {stockCell([row.stock])}
        {priceCell([row.now?.price])}
        {slots.map(name => {
          const slot = row.slots.find(item => item.slot === name)
          return <td key={name}>{slot ? <PriceCard price={slot.price} label={[slot.start, slot.end].filter(Boolean).join(' – ') || undefined} /> : none}</td>
        })}
      </>} groupCells={group => <>
        {/* The colour's stock is the same on each of its offers: counted once. */}
        {stockCell([group[0].stock])}
        {priceCell(group.map(row => row.now?.price))}
        {slots.map(name => {
          const prices = group.flatMap(row => row.slots.filter(item => item.slot === name).map(item => item.price))
          return <td key={name}>{prices.length ? <RangeCard prices={prices} label={`${prices.length} gün`} /> : none}</td>
        })}
      </>} /></tbody>
    </table></div>}
    <Pager listing={listing} />
  </div>
}
