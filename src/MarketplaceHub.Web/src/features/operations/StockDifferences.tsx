import { useEffect, useState } from 'react'
import { keepPreviousData, useQuery } from '@tanstack/react-query'
import { hubPoll } from '../../shared/api'
import { queryKeys } from '../../shared/api/query-keys'
import { EmptyState, UiIcon } from '../../shared/components'
import { Busy } from '../../shared/components/AsyncState'
import { formatIstanbul } from '../../shared/format-date'
import { PlatformSquareMark } from '../../shared/platform-square-mark'
import { marketplacePlatformLabel } from '../marketplace/marketplace-platform-support'
import { ChoiceField, OpsFilterCard, SearchField } from './filter-fields'
import { ExcelExportButton, JobListPager, jobListPageSize } from './job-list-paging'
import {
  differenceText, directionTone, emptyStockDifferenceFilters, lastReadText, quantityText, queryString, stockDifferenceFilterCount, stockDifferenceQuery,
  stockDifferenceTotals, stockDifferenceViews, stockDirectionOptions, unmatchedReasonLabel,
  type StockDifferenceCard, type StockDifferenceFilters, type StockDifferencePage, type StockDifferenceView, type StockUnmatchedPage
} from './stock-differences'
import './stock-differences.css'

// İşlem Takibi › Stok Farkları (phase A): what each marketplace holds compared with what the panel would send. Every
// few hours a stock check reads every listing; a difference counts once two reads in a row show it ("Farklı"), a first
// sighting is "Doğrulanıyor". Read only: nothing here sends stock or changes the panel's stock.
const pollMs = 60_000
const searchDelayMs = 350
const dayTime: Intl.DateTimeFormatOptions = { day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' }

function SummaryCard({ card, selected, onSelect }: { card: StockDifferenceCard; selected: boolean; onSelect: () => void }) {
  const name = card.connectionName || marketplacePlatformLabel(card.platformCode)
  return <button type="button" className={`sdf-card${selected ? ' is-on' : ''}`} aria-pressed={selected} onClick={onSelect} title={`${name}: yalnız bu pazaryerini göster`}>
    <span className="sdf-card-head"><PlatformSquareMark code={card.platformCode} name={name} size="sm" /><strong>{name}</strong></span>
    <span className="sdf-card-grid">
      <span><small>Karşılaştırılan</small><b>{quantityText(card.compared)}</b></span>
      <span><small>Farklı</small><b>{quantityText(card.different)}</b></span>
      <span className="is-danger"><small>Pazaryeri Fazla</small><b>{quantityText(card.marketplaceHigher)}</b></span>
      <span className="is-warning"><small>Pazaryeri Az</small><b>{quantityText(card.marketplaceLower)}</b></span>
      <span><small>Karşılaştırılamayan</small><b>{quantityText(card.notComparable + card.held)}</b></span>
      <span><small>Eşleşmeyen</small><b>{quantityText(card.unmatched)}</b></span>
    </span>
    <span className="sdf-card-foot">{lastReadText(card)}{card.pending > 0 ? ` · ${quantityText(card.pending)} doğrulanıyor` : ''}</span>
  </button>
}

export function StockDifferences() {
  const [filters, setFilters] = useState<StockDifferenceFilters>(emptyStockDifferenceFilters)
  const [searchText, setSearchText] = useState('')
  const [page, setPage] = useState(1)
  useEffect(() => {
    const timeout = window.setTimeout(() => setFilters(current => current.search === searchText ? current : { ...current, search: searchText }), searchDelayMs)
    return () => window.clearTimeout(timeout)
  }, [searchText])
  useEffect(() => { setPage(1) }, [filters])
  const update = (patch: Partial<StockDifferenceFilters>) => setFilters(current => ({ ...current, ...patch }))
  const clear = () => { setSearchText(''); setFilters(current => ({ ...emptyStockDifferenceFilters, view: current.view })) }
  const apply = () => setFilters(current => current.search === searchText ? current : { ...current, search: searchText })

  const summary = useQuery({
    queryKey: queryKeys.stockDifferences('summary'),
    queryFn: ({ signal }) => hubPoll<StockDifferenceCard[]>('/stock-differences/summary', { signal }),
    refetchInterval: pollMs
  })
  const unmatchedView = filters.view === 'unmatched'
  const list = useQuery({
    queryKey: queryKeys.stockDifferences('list', filters, page),
    queryFn: ({ signal }) => unmatchedView
      ? hubPoll<StockUnmatchedPage>(`/stock-differences/unmatched${queryString(stockDifferenceQuery(filters, page, jobListPageSize))}`, { signal })
      : hubPoll<StockDifferencePage>(`/stock-differences${queryString(stockDifferenceQuery(filters, page, jobListPageSize))}`, { signal }),
    placeholderData: keepPreviousData,
    refetchInterval: pollMs
  })
  const cards = summary.data ?? []
  const totals = stockDifferenceTotals(cards)
  const connectionOptions = [{ value: '', label: 'Tüm Pazaryerleri' }, ...cards.map(card => ({ value: card.connectionId, label: card.connectionName || marketplacePlatformLabel(card.platformCode) }))]
  const filterCount = stockDifferenceFilterCount({ ...filters, search: searchText })
  const total = list.data?.totalCount ?? 0

  return <div className="sdf">
    <p className="sdf-intro">Pazaryerlerindeki stok birkaç saatte bir okunur ve panelin göndereceği stokla karşılaştırılır. Bir fark, art arda iki okumada görülünce <strong>Farklı</strong> sayılır; ilk kez görülen fark <strong>Doğrulanıyor</strong> olarak gösterilir. Bu ekran yalnız gösterir: pazaryerine stok göndermez, panel stoğunu değiştirmez.</p>
    <div className="sdf-totals" aria-label="Stok farkı özeti">
      <span>Karşılaştırılan <strong>{quantityText(totals.compared)}</strong></span>
      <span className="is-danger">Pazaryeri Fazla <strong>{quantityText(totals.higher)}</strong></span>
      <span className="is-warning">Pazaryeri Az <strong>{quantityText(totals.lower)}</strong></span>
      <span>Doğrulanıyor <strong>{quantityText(totals.pending)}</strong></span>
      <span>Karşılaştırılamayan <strong>{quantityText(totals.notComparable)}</strong></span>
      <span>Eşleşmeyen İlan <strong>{quantityText(totals.unmatched)}</strong></span>
    </div>
    {summary.isLoading ? <Busy text="Stok farkı özeti yükleniyor…" /> : cards.length === 0
      ? <EmptyState title="Bağlantı Yok">Etkin bir pazaryeri bağlantısı olduğunda her biri için kart burada görünür.</EmptyState>
      : <div className="sdf-cards">{cards.map(card => <SummaryCard key={card.connectionId} card={card} selected={filters.connectionId === card.connectionId}
        onSelect={() => update({ connectionId: filters.connectionId === card.connectionId ? '' : card.connectionId })} />)}</div>}
    <OpsFilterCard label="Stok farkı filtreleri" active={stockDifferenceFilterCount(filters)} clearCount={filterCount} onClear={clear} onApply={apply}>
      <SearchField label="Ürün Ara" ariaLabel="Stok farklarında ara" placeholder="Model kodu, stok kodu, barkod veya ürün adı" value={searchText} onChange={value => setSearchText(value.slice(0, 100))} onEnter={apply} />
      <ChoiceField name="Pazaryeri" value={filters.connectionId} options={connectionOptions} onChange={value => update({ connectionId: value })} />
      <ChoiceField name="Yön" value={filters.direction} options={[...stockDirectionOptions]} onChange={value => update({ direction: value as StockDifferenceFilters['direction'] })} />
    </OpsFilterCard>
    <div className="jobs-reference-toolbar sdf-toolbar">
      <div className="sdf-views" role="tablist" aria-label="Stok farkı listesi">
        {stockDifferenceViews.map(view => <button key={view.value} type="button" role="tab" aria-selected={filters.view === view.value} className={`sdf-view${filters.view === view.value ? ' is-on' : ''}`} onClick={() => update({ view: view.value as StockDifferenceView })}>{view.label}</button>)}
      </div>
      <div className="jobs-reference-toolbar-actions">
        <ExcelExportButton path="/stock-differences/export.xlsx" query={stockDifferenceQuery(unmatchedView ? { ...filters, view: 'differences' } : filters)} fallbackName="stok-farklari.xlsx" />
        <button type="button" className="jobs-reference-refresh" title="Yenile" aria-label="Stok farklarını yenile" onClick={() => { void list.refetch(); void summary.refetch() }}><UiIcon name="refresh" size={16} /></button>
      </div>
    </div>
    {list.isLoading ? <Busy text="Stok farkları yükleniyor…" /> : list.isError && !list.data
      ? <div role="alert" className="jobs-reference-state jobs-reference-state-error">Stok farkları alınamadı.{list.error instanceof Error && list.error.message ? ` ${list.error.message}` : ''}</div>
      : <>
        <div className="sdf-table-scroll">{unmatchedView ? <UnmatchedTable page={list.data as StockUnmatchedPage | undefined} /> : <DifferenceTable page={list.data as StockDifferencePage | undefined} view={filters.view} filtered={filterCount > 0} />}</div>
        {total > 0 && <JobListPager page={page} total={total} onPage={setPage} shown={list.data?.items.length} />}
      </>}
  </div>
}

function DifferenceTable({ page, view, filtered }: { page: StockDifferencePage | undefined; view: StockDifferenceView; filtered: boolean }) {
  const rows = page?.items ?? []
  return <table className="sdf-table">
    <thead><tr><th>Pazaryeri</th><th>Ürün</th><th>Durum</th><th className="is-num">Panel</th><th className="is-num">Pazaryeri</th><th className="is-num">Fark</th><th>Fark Başlangıcı</th><th>Son Gönderim</th></tr></thead>
    <tbody>
      {rows.map(row => {
        const store = row.connectionName || marketplacePlatformLabel(row.platformCode)
        return <tr key={`${row.connectionId}:${row.variantId}`} className={`sdf-row is-${directionTone(row.direction)}`}>
          <td className="sdf-platform"><PlatformSquareMark code={row.platformCode} name={store} size="sm" /><span title={store}>{store}</span></td>
          <td className="sdf-product"><strong title={row.title}>{row.title}</strong><small>{[row.modelCode, row.sku, row.barcode].filter(Boolean).join(' · ')}</small></td>
          <td className="sdf-state" data-label="Durum"><span className={`sdf-pill is-${row.state === 'DIFFERENT' ? directionTone(row.direction) : 'muted'}`}>{row.directionLabel || row.stateLabel}</span><small>{row.reasonLabel || row.stateLabel}</small></td>
          <td className="is-num" data-label="Panel">{quantityText(row.panelQuantity)}</td>
          <td className="is-num" data-label="Pazaryeri">{quantityText(row.marketplaceQuantity)}</td>
          <td className={`is-num sdf-diff is-${directionTone(row.direction)}`} data-label="Fark">{differenceText(row.difference)}</td>
          <td data-label="Fark Başlangıcı">{row.differentSince ? formatIstanbul(row.differentSince, dayTime) : '—'}<small>Okuma: {formatIstanbul(row.observedAt, dayTime)}</small></td>
          <td data-label="Son Gönderim">{row.lastSentAt ? `${quantityText(row.lastSentQuantity)} · ${formatIstanbul(row.lastSentAt, dayTime)}` : 'Hiç gönderilmedi'}</td>
        </tr>
      })}
      {rows.length === 0 && <tr><td className="sdf-empty" colSpan={8}>{filtered
        ? <EmptyState title="Kayıt Bulunamadı">Seçili filtrelerle eşleşen satır yok.</EmptyState>
        : view === 'differences'
          ? <EmptyState title="Fark Yok">Son okumada panelin göndereceği stokla pazaryerindeki stok arasında fark bulunmadı ya da henüz okuma yapılmadı.</EmptyState>
          : <EmptyState title="Kayıt Yok">Bu listede satır yok.</EmptyState>}</td></tr>}
    </tbody>
  </table>
}

function UnmatchedTable({ page }: { page: StockUnmatchedPage | undefined }) {
  const rows = page?.items ?? []
  return <table className="sdf-table">
    <thead><tr><th>Pazaryeri</th><th>İlan</th><th>Pazaryeri Kodu</th><th className="is-num">Pazaryeri Stoğu</th><th>Neden</th><th>Okuma</th></tr></thead>
    <tbody>
      {rows.map(row => {
        const store = row.connectionName || marketplacePlatformLabel(row.platformCode)
        return <tr key={`${row.connectionId}:${row.externalCode}`} className="sdf-row is-muted">
          <td className="sdf-platform"><PlatformSquareMark code={row.platformCode} name={store} size="sm" /><span title={store}>{store}</span></td>
          <td className="sdf-product"><strong title={row.title ?? undefined}>{row.title ?? 'Başlık yok'}</strong><small>{[row.sku, row.barcode].filter(Boolean).join(' · ')}</small></td>
          <td data-label="Pazaryeri Kodu">{row.externalCode}</td>
          <td className="is-num" data-label="Pazaryeri Stoğu">{quantityText(row.quantity)}</td>
          <td data-label="Neden">{unmatchedReasonLabel(row.reason)}</td>
          <td data-label="Okuma">{formatIstanbul(row.observedAt, dayTime)}</td>
        </tr>
      })}
      {rows.length === 0 && <tr><td className="sdf-empty" colSpan={6}><EmptyState title="Eşleşmeyen İlan Yok">Okunan her ilan bir panel varyantına bağlandı.</EmptyState></td></tr>}
    </tbody>
  </table>
}

export default StockDifferences
