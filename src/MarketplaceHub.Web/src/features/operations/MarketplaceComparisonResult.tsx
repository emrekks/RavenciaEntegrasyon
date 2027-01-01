import { Fragment, useEffect, useRef, useState } from 'react'
import { keepPreviousData, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi, hubPoll } from '../../shared/api'
import { newIdempotencyKey } from '../../shared/idempotency'
import { queryKeys } from '../../shared/api/query-keys'
import { Button, EmptyState, UiIcon } from '../../shared/components'
import { Busy } from '../../shared/components/AsyncState'
import { useToastStack } from '../../shared/components/toast-stack-context'
import { appendNotification, noticeRecord } from '../../shared/notifications'
import { PlatformSquareMark } from '../../shared/platform-square-mark'
import { RrError } from '../../shared/ui/rr-components'
import { StockResendDialog, type StockResendNotice } from '../catalog/products/StockResendDialog'
import { stockResendMenuLabel } from '../catalog/products/stock-resend'
import { marketplacePlatformLabel } from '../marketplace/marketplace-platform-support'
import { ChoiceField, OpsFilterCard, SearchField } from './filter-fields'
import { ExcelExportButton } from './job-list-paging'
import {
  colourIsLevel,
  colourOpenKey,
  everythingOpen,
  netDifference,
  rowResultLabel,
  secondaryVariantCode,
  sharedProductTitle,
  cellText,
  comparisonFieldLabels,
  comparisonRowQuery,
  countParts,
  countText,
  differenceText,
  differingCells,
  fieldsText,
  orderedSections,
  quantityText,
  rowTone,
  directionTone,
  emptyComparisonFilters,
  isOpen,
  outcomeChips,
  progressText,
  queryString,
  resendProductIds,
  runTime,
  rowsPurgedText,
  sameRowsDroppedText,
  scopeText,
  valueText,
  type ComparisonColourGroup, type ComparisonCounts, type ComparisonFilters, type ComparisonGroups, type ComparisonOutcomeFilter, type ComparisonRow, type ComparisonRun
} from './marketplace-comparison'
import './marketplace-comparison-result.css'
import { messageOf } from '../../shared/message-of'

// The result screen of a comparison (grouped table, chips, filters). Its own chunk and stylesheet: the run list, the start
// window and the Ürünler entry load without it.
const pollMs = 5_000
const searchDelayMs = 350

export function ComparisonResult({ run, onBack }: { run: ComparisonRun; onBack: () => void }) {
  const [filters, setFilters] = useState<ComparisonFilters>(emptyComparisonFilters)
  const [searchText, setSearchText] = useState('')
  const [chosen, setChosen] = useState<Record<string, ComparisonRow>>({})
  const [resend, setResend] = useState<string[] | null>(null)
  // The groups the owner opened (owner, 2 Dec 2026: "Default kapalı gelsin"): every group starts closed, the ones with a
  // difference first with their counts on the closed row. Kept while filtering within this result.
  const [opened, setOpened] = useState<ReadonlySet<string>>(new Set())
  const queryClient = useQueryClient()
  const toastStack = useToastStack()
  // The resend's outcome stays in the history and as a toast, as on Ürünler (the window stays open on its result).
  const reportResend = (notice: StockResendNotice) => {
    appendNotification({ operation: stockResendMenuLabel, title: notice.title, message: notice.message, kind: notice.kind, record: noticeRecord(true, `${notice.title} ${notice.message}`, notice.kind, notice.kind !== 'success') })
    toastStack.show({ kind: notice.kind, title: notice.title, message: notice.message, lines: notice.lines, durationMs: notice.kind !== 'success' ? undefined : notice.lines.length ? 8000 : 4000 })
  }
  useEffect(() => {
    const timeout = window.setTimeout(() => setFilters(current => current.search === searchText ? current : { ...current, search: searchText }), searchDelayMs)
    return () => window.clearTimeout(timeout)
  }, [searchText])
  const groups = useQuery({
    queryKey: queryKeys.marketplaceComparison('groups', run.id, filters, run.status, run.pagesRead),
    queryFn: ({ signal }) => hubPoll<ComparisonGroups>(`/marketplace-comparisons/${run.id}/groups${queryString(comparisonRowQuery(filters))}`, { signal }),
    placeholderData: keepPreviousData,
    refetchInterval: isOpen(run) ? pollMs : false
  })
  const name = run.connectionName || marketplacePlatformLabel(run.platformCode)
  const update = (patch: Partial<ComparisonFilters>) => setFilters(current => ({ ...current, ...patch }))
  const chosenRows = Object.values(chosen)
  const resendIds = resendProductIds(chosenRows)
  const [cancelError, setCancelError] = useState('')
  // Durdur locks at the first press (until the run list says the stop was asked for). A press after a failed one carries a
  // new key: the server keeps answering a key whose outcome it could not tell with 409.
  const [cancelling, setCancelling] = useState(false)
  const cancelSent = useRef(false)
  const stopping = run.cancelRequested || cancelling
  async function cancel() {
    if (stopping || cancelSent.current) return
    cancelSent.current = true
    setCancelling(true)
    setCancelError('')
    try {
      await hubApi(`/marketplace-comparisons/${run.id}/cancel`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey('cancel-comparison') } })
      const message = `${name} karşılaştırması durduruluyor; durum birkaç saniye içinde güncellenir.`
      appendNotification({ operation: 'Pazaryeri Karşılaştırması', title: 'Durdurma İstendi', message, kind: 'info' })
      toastStack.show({ kind: 'info', title: 'Durdurma İstendi', message, durationMs: 4000 })
      await queryClient.invalidateQueries({ queryKey: queryKeys.marketplaceComparison('runs') })
    } catch (reason) {
      cancelSent.current = false
      setCancelling(false)
      setCancelError(messageOf(reason, 'Karşılaştırma durdurulamadı.'))
    }
  }
  const toggle = (key: string) => setOpened(current => { const next = new Set(current); if (next.has(key)) next.delete(key); else next.add(key); return next })
  const pick = (row: ComparisonRow) => setChosen(current => { const next = { ...current }; if (next[row.id]) delete next[row.id]; else next[row.id] = row; return next })
  const data = groups.data
  const sections = data ? orderedSections(data) : []
  const marketplaceName = marketplacePlatformLabel(run.platformCode)
  const everyOpen = everythingOpen(sections, opened)
  // Tümünü Aç / Kapat covers the models and their colour levels (owner, 2 Dec 2026: colours open and close too).
  const openAll = () => setOpened(current => {
    const keys = sections.flatMap(({ group }) => [group.key, ...group.colours.map(colour => colourOpenKey(group.key, colour.key))])
    return everyOpen ? new Set([...current].filter(key => !keys.includes(key))) : new Set([...current, ...keys])
  })
  // The stock keeps its own columns (panel, marketplace, difference) and totals; every other field is a chip.
  const hasStock = run.fields.includes('STOCK')
  // An hourly check's read keeps no "same" rows (PRF-011): a group's stock totals would miss them, so none is shown.
  const showTotals = hasStock && !run.sameRowsDropped
  // The note reads under its row across the table (owner, 2 Dec 2026: it wrapped into four lines in its own column).
  const columns = hasStock ? 8 : 5
  const fieldOptions = [{ value: '', label: 'Tüm Alanlar' }, ...run.fields.map(field => ({ value: field, label: comparisonFieldLabels[field] ?? field }))]
  const resultMeta = `${runTime(run.createdAt)}, ${scopeText(run)}, Alan: ${fieldsText(run.fields)}, ${progressText(run)}`
  const activeFilters = (filters.direction ? 1 : 0) + (filters.field ? 1 : 0) + (filters.search.trim() ? 1 : 0)
  return <div className="mpc">
    <div className="mpc-result-head">
      <button type="button" className="mpc-back" onClick={onBack}><UiIcon name="arrowLeft" size={14} />Karşılaştırmalar</button>
      <div className="mpc-result-title"><PlatformSquareMark code={run.platformCode} name={name} size="sm" /><strong>{name}</strong><span className={`mpc-status is-${run.status.toLowerCase()}`}>{run.statusLabel}</span></div>
      <small className="mpc-result-meta" title={resultMeta}>{resultMeta}</small>
      {isOpen(run) && <Button data-write variant="secondary" size="sm" onClick={() => void cancel()} disabled={stopping}>{stopping ? 'Durduruluyor…' : 'Durdur'}</Button>}
    </div>
    {cancelError && <div role="alert" className="jobs-reference-state jobs-reference-state-error">{cancelError}</div>}
    {run.error && <div role="alert" className="jobs-reference-state jobs-reference-state-error">{run.error}</div>}
    <div className="mpc-chips" role="tablist" aria-label="Karşılaştırma sonucu">
      <button type="button" role="tab" aria-selected={filters.outcome === 'differences'} className={`mpc-chip${filters.outcome === 'differences' ? ' is-on' : ''}`} onClick={() => update({ outcome: 'differences' })}>Yalnız Farklılar</button>
      {
        outcomeChips(run).map(chip => <button key={
          chip.value
        }
          type="button"
          role="tab"
          aria-selected={
          filters.outcome === chip.value
        }
          className={
          `mpc-chip is-${chip.tone}${filters.outcome === chip.value ? ' is-on' : ''}`
        }
          title={
          chip.title
        }
          disabled={
          chip.disabled
        }
          onClick={
          () => update({ outcome: chip.value as ComparisonOutcomeFilter })
        }>
          {chip.label} <b>{countText(chip.count)}</b>
        </button>)
      }
    </div>
    <OpsFilterCard label="Karşılaştırma filtreleri"
      active={
      activeFilters
    }
      clearCount={
      (filters.direction ? 1 : 0) + (filters.field ? 1 : 0) + (searchText.trim() ? 1 : 0)
    }
      onClear={
      () => { setSearchText(''); update({ direction: '', field: '', search: '' }) }
    }
      onApply={
      () => update({ search: searchText })
    }>
      <SearchField label="Ürün Ara" ariaLabel="Karşılaştırmada ara" placeholder="Model kodu, stok kodu, barkod veya ürün adı" value={searchText} onChange={value => setSearchText(value.slice(0, 100))} onEnter={() => update({ search: searchText })} />
      {run.fields.length > 1 && <ChoiceField name="Farklı Alan" value={filters.field} options={fieldOptions} onChange={value => update({ field: value })} />}
      {hasStock && <ChoiceField name="Stok Farkı" value={filters.direction} options={directionOptions} onChange={value => update({ direction: value as ComparisonFilters['direction'] })} />}
    </OpsFilterCard>
    <div className="jobs-reference-toolbar mpc-toolbar">
      {chosenRows.length > 0 && <span className="mpc-selected">{`${chosenRows.length.toLocaleString('tr-TR')} satır seçildi`}</span>}
      <div className="jobs-reference-toolbar-actions">
        <Button variant="secondary" size="sm" className="mpc-open-all" disabled={sections.length === 0} aria-pressed={everyOpen} onClick={openAll}>{everyOpen ? 'Tümünü Kapat' : 'Tümünü Aç'}</Button>
        <Button variant="secondary"
          size="sm"
          disabled={
          resendIds.length === 0
        }
          onClick={
          () => setResend(resendIds)
        }
          title="Seçili satırların modellerini Stok ve Fiyatı Gönder penceresinde açar.">Stok ve Fiyatı Gönder</Button>
        <ExcelExportButton path={`/marketplace-comparisons/${run.id}/export.xlsx`} query={comparisonRowQuery(filters)} fallbackName="pazaryeri-karsilastirma.xlsx" disabled={!data?.rowCount} />
      </div>
    </div>
    {run.sameRowsDropped && <div role="status" className="jobs-reference-state">{sameRowsDroppedText}</div>}
    {data?.truncated && <div role="status" className="jobs-reference-state">Sonuç çok büyük; ilk 50.000 satır gruplandı. Excel ile ya da arama ile daraltın.</div>}
    {
      run.rowsPurged ? <div role="status"
        className="jobs-reference-state">
        {rowsPurgedText}
      </div> : groups.isLoading ? <Busy text="Sonuç yükleniyor…" /> : groups.isError && !data ? <RrError error={
        groups.error
      }
        onRetry={
        () => void groups.refetch()
      } /> : <>
      <div className="mpc-table-scroll"><table className="mpc-table mpc-grouped">
        <colgroup>
          {
            hasStock ? <>
              <col className="mpc-col-gutter" />
              <col className="mpc-col-pick" />
              <col className="mpc-col-variant" />
              <col className="mpc-col-code" />
              <col className="mpc-col-result" />
              <col className="mpc-col-stock" />
              <col className="mpc-col-stock-mp" />
              <col className="mpc-col-diff" />
              <col />
              <col className="mpc-col-gutter" />
            </> : <>
              <col className="mpc-col-gutter" />
              <col className="mpc-col-pick" />
              <col className="mpc-col-variant" />
              <col className="mpc-col-code" />
              <col className="mpc-col-result" />
              <col />
              <col className="mpc-col-gutter" />
            </>
          }
        </colgroup>
        <thead>
          <tr>
            <th scope="col" className="mpc-gutter" aria-hidden="true" />
            <th scope="col"><span className="sr-only">Seç</span></th>
            <th scope="col">Varyant</th>
            <th scope="col">Barkod</th>
            <th scope="col">Sonuç</th>
            {hasStock && <><th scope="col" className="is-num">Panel Stok</th><th scope="col" className="is-num">{marketplaceName} Stok</th><th scope="col" className="is-num">Fark</th></>}
            <th scope="col" title={`Her çipte ilk değer panelin, ikinci değer ${marketplaceName} değeridir.`}>Farklı Alanlar (Panel → Pazaryeri)</th>
            <th scope="col" className="mpc-gutter" aria-hidden="true" />
          </tr>
        </thead>
        {sections.map(({ group, unmatched }) => {
          const open = opened.has(group.key)
          const modelTitle = sharedProductTitle(group.colours)
          const shownTitle = modelTitle && modelTitle !== group.modelCode ? modelTitle : null
          return <tbody key={group.key} className={`mpc-model${open ? ' is-open' : ''}${unmatched ? ' is-unmatched' : ''}`}>
            <tr className="mpc-model-head" onClick={() => toggle(group.key)}>
              <td className="mpc-head-pad" colSpan={2} aria-hidden="true" />
              <td className="mpc-head-main" colSpan={2}>
                <button type="button" className="mpc-toggle" aria-expanded={open}>
                  <UiIcon name={open ? 'chevronDown' : 'chevronRight'} size={14} />
                  <span className="mpc-model-name">
                    <strong>{group.modelCode ?? 'Model kodu yok'}</strong>
                    {shownTitle ? <span className="mpc-model-title" title={shownTitle}>{shownTitle}</span> : null}
                    {group.colours.length === 1 && group.colours[0].colour ? <small>{group.colours[0].colour}</small> : null}
                    {group.brand ? <small>{group.brand}</small> : null}
                  </span>
                  {showTotals && <span className="mpc-totals">{unmatched ? null : <>Panel <b>{quantityText(group.panelTotal)}</b>, </>}{marketplaceName} <b>{quantityText(group.marketplaceTotal)}</b></span>}
                </button>
              </td>
              {/* The summary sits under the "Sonuç" column; the totals below sit under their own number columns. */}
              <td className="mpc-head-result" colSpan={hasStock ? 1 : 3}>{unmatched ? <em className="mpc-unmatched-badge">Eşleşmeyen</em> : null}<CountsLine counts={group.counts} /></td>
              {hasStock && <><TotalCells panel={group.panelTotal} marketplace={group.marketplaceTotal} unmatched={unmatched} shown={showTotals} /><td className="mpc-col-fill" colSpan={2} /></>}
            </tr>
            {open && group.colours.length > 0 && <>
              {
                group.colours.map(colour => <ColourRows key={
                  colour.key
                }
                  colour={
                  colour
                }
                  modelTitle={
                  modelTitle
                }
                  level={
                  colourIsLevel(group)
                }
                  open={
                  opened.has(colourOpenKey(group.key, colour.key))
                }
                  onToggle={
                  () => toggle(colourOpenKey(group.key, colour.key))
                }
                  unmatched={
                  unmatched
                }
                  marketplaceName={
                  marketplaceName
                }
                  hasStock={
                  hasStock
                }
                  showTotals={
                  showTotals
                }
                  columns={
                  columns
                }
                  chosen={
                  chosen
                }
                  onPick={
                  pick
                } />)
              }
              <tr className="mpc-spacer is-end" aria-hidden="true"><td colSpan={columns + 2} /></tr>
            </>}
            <tr className="mpc-model-gap" aria-hidden="true"><td colSpan={columns + 2} /></tr>
          </tbody>
        })}
        {sections.length === 0 && <tbody><tr><td className="mpc-empty" colSpan={columns + 2}>{isOpen(run) ? <Busy text="Pazaryeri okunuyor…" /> : <EmptyState title="Satır Yok">Bu süzgeçle eşleşen satır yok.</EmptyState>}</td></tr></tbody>}
      </table></div>
      {data && data.rowCount > 0 && <small className="mpc-count">Toplam {data.rowCount.toLocaleString('tr-TR')} satır, {sections.length.toLocaleString('tr-TR')} model</small>}
    </>}
    {resend && <StockResendDialog productIds={resend} onClose={() => setResend(null)} onDone={reportResend} />}
  </div>
}

const directionOptions = [
  { value: '', label: 'Tüm Farklar' },
  { value: 'MARKETPLACE_HIGHER', label: 'Pazaryeri Fazla' },
  { value: 'MARKETPLACE_LOWER', label: 'Pazaryeri Az' },
  { value: 'MARKETPLACE_ON_SALE', label: 'Pazaryerinde Satışta, Panelde Yok' }
]

function CountsLine({ counts }: { counts: ComparisonCounts }) {
  return <span className="mpc-counts">{countParts(counts).map(part => <span key={part.label} className={`is-${part.tone}`}>{part.label} <b>{part.count.toLocaleString('tr-TR')}</b></span>)}</span>
}

// The three number cells of a header row, under the Panel Stok / <Pazaryeri> Stok / Fark columns of the rows below it
// (owner, 2 Dec 2026): the totals sit on the same right edge as the sizes' figures; Fark is the net difference.
// shown false: the cells stay (the columns line up) but empty.
function TotalCells({ panel, marketplace, unmatched, shown }: { panel: number; marketplace: number; unmatched: boolean; shown: boolean }) {
  const net = unmatched || !shown ? null : netDifference(panel, marketplace)
  const tone = net == null || net === 0 ? 'muted' : net > 0 ? 'danger' : 'warning'
  return <>
    <td className="is-num mpc-total-cell">{unmatched || !shown ? '' : quantityText(panel)}</td>
    <td className="is-num mpc-total-cell">{shown ? quantityText(marketplace) : ''}</td>
    <td className={`is-num mpc-total-cell mpc-diff is-${tone}`}>{net == null ? '' : differenceText(net)}</td>
  </>
}

// A colour is one block (head bar and, when open, its sizes) inside the open model, with its own frame and a gap above.
function ColourRows({
  colour,
  modelTitle,
  level,
  open,
  onToggle,
  unmatched,
  marketplaceName,
  hasStock,
  showTotals,
  columns,
  chosen,
  onPick
}: {
  colour: ComparisonColourGroup;
  modelTitle: string | null;
  level: boolean;
  open: boolean;
  onToggle: () => void;
  unmatched: boolean;
  marketplaceName: string;
  hasStock: boolean;
  showTotals: boolean;
  columns: number;
  chosen: Record<string,
  ComparisonRow>;
  onPick: (row: ComparisonRow) => void
}) {
  // Rows picked inside a closed colour stay picked; the head says how many.
  const picked = colour.rows.reduce((count, row) => count + (chosen[row.id] ? 1 : 0), 0)
  // The product name reads once, in the model header; a colour names it only when it is another product card's name.
  const ownTitle = colour.title && colour.title !== modelTitle ? colour.title : null
  const showRows = open || !level
  const headClass = `mpc-block is-first${showRows && colour.rows.length > 0 ? '' : ' is-last'}`
  const head = <>
    <span className="mpc-colour-name"><strong>{colour.colour ?? ownTitle ?? 'Renk bilgisi yok'}</strong>{colour.colour && ownTitle ? <small title={ownTitle}>{ownTitle}</small> : null}</span>
    <CountsLine counts={colour.counts} />
    {picked > 0 && <span className="mpc-picked">{picked.toLocaleString('tr-TR')} seçili</span>}
    {showTotals && <span className="mpc-totals">{unmatched ? null : <>Panel <b>{quantityText(colour.panelTotal)}</b>, </>}{marketplaceName} <b>{quantityText(colour.marketplaceTotal)}</b></span>}
  </>
  const lastRowId = colour.rows[colour.rows.length - 1]?.id
  return <>
    <tr className="mpc-spacer" aria-hidden="true"><td colSpan={columns + 2} /></tr>
    {level && <tr className={`mpc-colour-head ${headClass}${level ? ' is-level' : ''}`} onClick={level ? onToggle : undefined}>
      <td className="mpc-gutter" />
      <td className={`mpc-edge-l${hasStock ? '' : ' mpc-edge-r'}`} colSpan={hasStock ? 4 : columns}>
        {level ? <button type="button" className="mpc-toggle mpc-colour-toggle" aria-expanded={open}>
          <UiIcon name={open ? 'chevronDown' : 'chevronRight'} size={14} />
          {head}
        </button> : <div className="mpc-toggle mpc-colour-toggle">{head}</div>}
      </td>
      {hasStock && <><TotalCells panel={colour.panelTotal} marketplace={colour.marketplaceTotal} unmatched={unmatched} shown={showTotals} /><td className="mpc-edge-r mpc-col-fill" /></>}
      <td className="mpc-gutter" />
    </tr>}
    {showRows && colour.rows.map(row => {
      const secondary = secondaryVariantCode(row)
      const last = row.id === lastRowId
      return <Fragment key={row.id}><tr className={`mpc-row mpc-block is-${rowTone(row)}${!level && row.id === colour.rows[0]?.id ? ' is-first' : ''}${last ? ' is-last' : ''}`}>
        <td className="mpc-gutter" />
        <td className="mpc-pick mpc-edge-l"><input type="checkbox" className="rr-cb" aria-label={`${row.sku ?? row.externalCode ?? ''} satırını seç`} checked={Boolean(chosen[row.id])} onChange={() => onPick(row)} /></td>
        <td className="mpc-variant" data-label="Varyant"><strong>{row.size ?? secondary ?? row.externalCode ?? "—"}</strong>{row.size && secondary ? <small>{secondary}</small> : null}</td>
        <td className="mpc-code" data-label="Barkod">{row.barcode ?? (row.size ? "—" : "")}</td>
        <td data-label="Sonuç"><span className={`mpc-pill is-${rowTone(row)}`}>{rowResultLabel(row)}</span></td>
        {hasStock && <>
          <td className="is-num" data-label="Panel Stok">{valueText(row.panelValue)}</td>
          <td className="is-num" data-label={`${marketplaceName} Stok`}>{valueText(row.marketplaceValue)}</td>
          <td className={`is-num mpc-diff is-${directionTone(row.direction)}`} data-label="Fark">{differenceText(row.difference)}</td>
        </>}
        <td className="mpc-fields mpc-edge-r"
          data-label="Farklı Alanlar (Panel → Pazaryeri)">
          {differingCells(row, hasStock).map(cell => <span key={cell.field} className="mpc-field-chip" title={`${cell.fieldLabel}: panel ${cellText(cell.field, cell.panel)}, ${marketplaceName} ${cellText(cell.field, cell.marketplace)}`}>
          <b>{cell.fieldLabel}</b><span>{cellText(cell.field, cell.panel)} → {cellText(cell.field, cell.marketplace)}</span>
        </span>)}{row.note ? <small className="mpc-row-note">{row.note}</small> : null}</td>
        {/* On a phone the row is a card and the note one of its lines; on a wider screen it reads under the row. */}
        <td className="mpc-note" data-label="Not">{row.note ?? ''}</td>
        <td className="mpc-gutter" />
      </tr>
      </Fragment>
    })}
  </>
}
export default ComparisonResult
