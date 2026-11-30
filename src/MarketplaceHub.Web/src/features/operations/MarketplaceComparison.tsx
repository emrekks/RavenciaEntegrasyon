import { useEffect, useRef, useState } from 'react'
import { keepPreviousData, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi, hubPoll } from '../../shared/api'
import { queryKeys } from '../../shared/api/query-keys'
import { Button, EmptyState, UiIcon } from '../../shared/components'
import { Busy } from '../../shared/components/AsyncState'
import { newIdempotencyKey } from '../../shared/idempotency'
import { PlatformSquareMark } from '../../shared/platform-square-mark'
import { RrError, RrModal } from '../../shared/ui/rr-components'
import { StockResendDialog } from '../catalog/products/StockResendDialog'
import { marketplacePlatformLabel } from '../marketplace/marketplace-platform-support'
import { ChoiceField, OpsFilterCard, SearchField } from './filter-fields'
import { ExcelExportButton } from './job-list-paging'
import {
  comparisonRowQuery, countParts, countText, differenceText, orderedSections, outcomeShortLabel, quantityText, rowTone, directionTone, emptyComparisonFilters, isOpen, outcomeChips, progressText, queryString, resendProductIds, runTime, startableConnections, valueText,
  type ComparisonColourGroup, type ComparisonCounts, type ComparisonFilters, type ComparisonGroups, type ComparisonOption, type ComparisonOutcomeFilter, type ComparisonRow, type ComparisonRun, type ComparisonStarted
} from './marketplace-comparison'
import './marketplace-comparison.css'

// İşlem Takibi › Pazaryeri Karşılaştırması (owner, 30 Nov 2026): a comparison the owner starts here by hand. It reads the
// chosen marketplace's listings once in the background and compares them with the panel (slice 1: the stock the panel
// would send). Nothing is sent or changed; from a stock difference the existing "Stoğu Pazaryerlerine Yeniden Gönder"
// window can be opened for its models.
const pollMs = 5_000
const searchDelayMs = 350

export function MarketplaceComparison() {
  const [starting, setStarting] = useState(false)
  const [selected, setSelected] = useState<string | null>(null)
  const runs = useQuery({
    queryKey: queryKeys.marketplaceComparison('runs'),
    queryFn: ({ signal }) => hubPoll<ComparisonRun[]>('/marketplace-comparisons', { signal }),
    refetchInterval: query => (query.state.data ?? []).some(isOpen) ? pollMs : 60_000
  })
  const list = runs.data ?? []
  const current = list.find(run => run.id === selected) ?? null
  if (current) return <ComparisonResult run={current} onBack={() => setSelected(null)} />
  return <div className="mpc">
    <div className="mpc-head">
      <p>Pazaryerindeki ilanları panelle karşılaştırın: seçtiğiniz pazaryeri bir kez okunur, panelin göndereceği değerle yan yana konur. Karşılaştırma yalnız siz başlattığınızda yapılır; hiçbir şey göndermez, panelde hiçbir şeyi değiştirmez.</p>
      <Button onClick={() => setStarting(true)}><UiIcon name="refresh" size={14} />Karşılaştırma Başlat</Button>
    </div>
    {runs.isLoading ? <Busy text="Karşılaştırmalar yükleniyor…" /> : list.length === 0
      ? <EmptyState title="Henüz Karşılaştırma Yok">Karşılaştırma Başlat ile bir pazaryerinin stoğunu panelle karşılaştırın.</EmptyState>
      : <div className="mpc-runs">{list.map(run => <RunCard key={run.id} run={run} onOpen={() => setSelected(run.id)} />)}</div>}
    {starting && <StartDialog onClose={() => setStarting(false)} onStarted={started => { setStarting(false); if (started.runs[0]) setSelected(started.runs[0].id) }} />}
  </div>
}

function RunCard({ run, onOpen }: { run: ComparisonRun; onOpen: () => void }) {
  const name = run.connectionName || marketplacePlatformLabel(run.platformCode)
  return <button type="button" className="mpc-run" onClick={onOpen} title="Sonucu aç">
    <span className="mpc-run-head"><PlatformSquareMark code={run.platformCode} name={name} size="sm" /><strong>{name}</strong><span className={`mpc-status is-${run.status.toLowerCase()}`}>{run.statusLabel}</span></span>
    <span className="mpc-run-meta">{runTime(run.createdAt)} · Stok · {isOpen(run) ? progressText(run) : `${run.listingsRead.toLocaleString('tr-TR')} ilan okundu`}</span>
    {!isOpen(run) && <span className="mpc-run-counts"><span className="is-danger">Farklı <b>{run.different.toLocaleString('tr-TR')}</b></span><span>Gönderim Atlıyor <b>{run.skipped.toLocaleString('tr-TR')}</b></span><span>Aynı <b>{run.same.toLocaleString('tr-TR')}</b></span><span>Eşleşmeyen <b>{run.unmatched.toLocaleString('tr-TR')}</b></span><span>Pazaryerinde Yok <b>{countText(run.missing)}</b></span><span>Okunamadı <b>{run.unreadable.toLocaleString('tr-TR')}</b></span></span>}
    {run.error && <span className="mpc-run-error">{run.error}</span>}
  </button>
}

function StartDialog({ onClose, onStarted }: { onClose: () => void; onStarted: (started: ComparisonStarted) => void }) {
  const requestKey = useRef(newIdempotencyKey('marketplace-comparison'))
  const options = useQuery({ queryKey: queryKeys.marketplaceComparison('options'), queryFn: ({ signal }) => hubApi<ComparisonOption[]>('/marketplace-comparisons/options', { signal }), staleTime: 0 })
  const queryClient = useQueryClient()
  const [connections, setConnections] = useState<string[]>([])
  const [fields, setFields] = useState<string[]>(['STOCK'])
  const [sending, setSending] = useState(false)
  const [error, setError] = useState('')
  const all = options.data ?? []
  const startable = startableConnections(all)
  // Trendyol is ticked once when the choices arrive; unticking it afterwards stays unticked.
  const preselected = useRef(false)
  useEffect(() => {
    if (preselected.current || startable.length === 0) return
    preselected.current = true
    setConnections(startable.filter(option => option.platformCode === 'TRENDYOL').map(option => option.connectionId))
  }, [startable])
  const fieldList = all[0]?.fields ?? []
  const toggle = (list: string[], value: string) => list.includes(value) ? list.filter(item => item !== value) : [...list, value]
  async function start() {
    setSending(true); setError('')
    try {
      const started = await hubApi<ComparisonStarted>('/marketplace-comparisons', { method: 'POST', headers: { 'Idempotency-Key': requestKey.current }, body: JSON.stringify({ connectionIds: connections, fields }) })
      await queryClient.invalidateQueries({ queryKey: queryKeys.marketplaceComparison('runs') })
      onStarted(started)
    } catch (reason) { setError(reason instanceof Error ? reason.message : 'Karşılaştırma başlatılamadı.') } finally { setSending(false) }
  }
  const foot = <><span className="rr-note" role="status">{error}</span><button type="button" className="rr-btn" onClick={onClose} disabled={sending}>Vazgeç</button><button type="button" className="rr-btn rr-primary" onClick={() => void start()} disabled={sending || connections.length === 0 || fields.length === 0}>{sending ? 'Başlatılıyor…' : 'Karşılaştırmayı Başlat'}</button></>
  return <RrModal crumb="İşlem Takibi" title="Pazaryeri Karşılaştırması" desc="Seçtiğiniz pazaryerlerinin ilanları bir kez okunur ve seçtiğiniz alanlar panelle karşılaştırılır. Hiçbir şey gönderilmez." size="lg" modalClass="mpc-modal" locked={sending} onClose={onClose} foot={foot}>
    {options.isLoading ? <Busy text="Pazaryerleri okunuyor…" /> : <div className="mpc-start">
      <section><h3>Pazaryerleri</h3>
        <div className="mpc-choices">{all.map(option => {
          const usable = startable.includes(option)
          const name = option.connectionName || marketplacePlatformLabel(option.platformCode)
          return <label key={option.connectionId} className={`mpc-choice${usable ? '' : ' is-off'}`} title={option.running ? 'Bu pazaryerinde bir karşılaştırma sürüyor.' : usable ? undefined : 'Bu pazaryeri seçilen alanlar için henüz karşılaştırılamıyor.'}>
            <input type="checkbox" className="rr-cb" disabled={!usable} checked={usable && connections.includes(option.connectionId)} onChange={() => setConnections(current => toggle(current, option.connectionId))} />
            <PlatformSquareMark code={option.platformCode} name={name} size="sm" /><span>{name}</span>{option.running ? <small>Sürüyor</small> : !usable ? <small>Yakında</small> : null}
          </label>
        })}</div>
      </section>
      <section><h3>Karşılaştırılacak Alanlar</h3>
        <div className="mpc-choices">{fieldList.map(field => <label key={field.field} className="mpc-choice"><input type="checkbox" className="rr-cb" checked={fields.includes(field.field)} onChange={() => setFields(current => toggle(current, field.field))} /><span>{field.label}</span></label>)}</div>
        <p className="mpc-help">Stok: panelin bu pazaryerine göndereceği miktar (kullanılabilir stok eksi güvenlik stoğu) ile pazaryerindeki stok. Okunamayan değer 0 sayılmaz, “Okunamadı” olarak gösterilir.</p>
      </section>
    </div>}
  </RrModal>
}

function ComparisonResult({ run, onBack }: { run: ComparisonRun; onBack: () => void }) {
  const [filters, setFilters] = useState<ComparisonFilters>(emptyComparisonFilters)
  const [searchText, setSearchText] = useState('')
  const [chosen, setChosen] = useState<Record<string, ComparisonRow>>({})
  const [resend, setResend] = useState<string[] | null>(null)
  // Groups the owner opened or closed against their default (a group with a difference opens by itself).
  const [toggled, setToggled] = useState<ReadonlySet<string>>(new Set())
  const queryClient = useQueryClient()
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
  async function cancel() {
    setCancelError('')
    try {
      await hubApi(`/marketplace-comparisons/${run.id}/cancel`, { method: 'POST' })
      await queryClient.invalidateQueries({ queryKey: queryKeys.marketplaceComparison('runs') })
    } catch (reason) { setCancelError(reason instanceof Error ? reason.message : 'Karşılaştırma durdurulamadı.') }
  }
  const toggle = (key: string) => setToggled(current => { const next = new Set(current); if (next.has(key)) next.delete(key); else next.add(key); return next })
  const pick = (row: ComparisonRow) => setChosen(current => { const next = { ...current }; if (next[row.id]) delete next[row.id]; else next[row.id] = row; return next })
  const data = groups.data
  const sections = data ? orderedSections(data) : []
  const marketplaceName = marketplacePlatformLabel(run.platformCode)
  return <div className="mpc">
    <div className="mpc-result-head">
      <button type="button" className="mpc-back" onClick={onBack}><UiIcon name="arrowLeft" size={14} />Karşılaştırmalar</button>
      <div className="mpc-result-title"><PlatformSquareMark code={run.platformCode} name={name} size="sm" /><strong>{name}</strong><span className={`mpc-status is-${run.status.toLowerCase()}`}>{run.statusLabel}</span></div>
      <small>{runTime(run.createdAt)} · Tüm Ürünler · Alan: Stok · {progressText(run)}</small>
      {isOpen(run) && <Button variant="secondary" size="sm" onClick={() => void cancel()} disabled={run.cancelRequested}>{run.cancelRequested ? 'Durduruluyor…' : 'Durdur'}</Button>}
    </div>
    {cancelError && <div role="alert" className="jobs-reference-state jobs-reference-state-error">{cancelError}</div>}
    {run.error && <div role="alert" className="jobs-reference-state jobs-reference-state-error">{run.error}</div>}
    <div className="mpc-chips" role="tablist" aria-label="Karşılaştırma sonucu">
      <button type="button" role="tab" aria-selected={filters.outcome === 'differences'} className={`mpc-chip${filters.outcome === 'differences' ? ' is-on' : ''}`} onClick={() => update({ outcome: 'differences' })}>Yalnız Farklılar</button>
      {outcomeChips(run).map(chip => <button key={chip.value} type="button" role="tab" aria-selected={filters.outcome === chip.value} className={`mpc-chip is-${chip.tone}${filters.outcome === chip.value ? ' is-on' : ''}`} onClick={() => update({ outcome: chip.value as ComparisonOutcomeFilter })}>{chip.label} <b>{countText(chip.count)}</b></button>)}
    </div>
    <OpsFilterCard label="Karşılaştırma filtreleri" active={(filters.direction ? 1 : 0) + (filters.search.trim() ? 1 : 0)} clearCount={(filters.direction ? 1 : 0) + (searchText.trim() ? 1 : 0)} onClear={() => { setSearchText(''); update({ direction: '', search: '' }) }} onApply={() => update({ search: searchText })}>
      <SearchField label="Ürün Ara" ariaLabel="Karşılaştırmada ara" placeholder="Model kodu, stok kodu, barkod veya ürün adı" value={searchText} onChange={value => setSearchText(value.slice(0, 100))} onEnter={() => update({ search: searchText })} />
      <ChoiceField name="Stok Farkı" value={filters.direction} options={directionOptions} onChange={value => update({ direction: value as ComparisonFilters['direction'] })} />
    </OpsFilterCard>
    <div className="jobs-reference-toolbar mpc-toolbar">
      <span className="mpc-selected">{chosenRows.length > 0 ? `${chosenRows.length.toLocaleString('tr-TR')} satır seçildi` : 'Stok farkı olan satırları seçip yeniden gönderebilirsiniz.'}</span>
      <div className="jobs-reference-toolbar-actions">
        <Button variant="secondary" size="sm" disabled={resendIds.length === 0} onClick={() => setResend(resendIds)} title="Seçili satırların modellerini Stoğu Pazaryerlerine Yeniden Gönder penceresinde açar.">Stoğu Pazaryerlerine Yeniden Gönder</Button>
        <ExcelExportButton path={`/marketplace-comparisons/${run.id}/export.xlsx`} query={comparisonRowQuery(filters)} fallbackName="pazaryeri-karsilastirma.xlsx" disabled={!data?.rowCount} />
      </div>
    </div>
    {data?.truncated && <div role="status" className="jobs-reference-state">Sonuç çok büyük; ilk 50.000 satır gruplandı. Excel ile ya da arama ile daraltın.</div>}
    {groups.isLoading ? <Busy text="Sonuç yükleniyor…" /> : groups.isError && !data ? <RrError error={groups.error} onRetry={() => void groups.refetch()} /> : <>
      <div className="mpc-table-scroll"><table className="mpc-table mpc-grouped">
        <thead><tr><th><span className="sr-only">Seç</span></th><th>Varyant</th><th>Barkod</th><th>Sonuç</th><th className="is-num">Panel</th><th className="is-num">{marketplaceName}</th><th className="is-num">Fark</th><th>Not</th></tr></thead>
        {sections.map(({ group, unmatched }) => {
          const open = group.hasDifference !== toggled.has(group.key)
          return <tbody key={group.key} className={`mpc-model${group.hasDifference ? ' has-difference' : ''}${unmatched ? ' is-unmatched' : ''}`}>
            <tr className="mpc-model-head"><td colSpan={8}>
              <button type="button" className="mpc-toggle" aria-expanded={open} onClick={() => toggle(group.key)}>
                <UiIcon name={open ? 'chevronDown' : 'chevronRight'} size={14} />
                <span className="mpc-model-name">{unmatched ? <em>Eşleşmeyen</em> : null}<strong>{group.modelCode ?? 'Model kodu yok'}</strong>{group.brand ? <small>{group.brand}</small> : null}</span>
                <CountsLine counts={group.counts} />
                <span className="mpc-totals">{unmatched ? null : <>Panel <b>{quantityText(group.panelTotal)}</b> · </>}{marketplaceName} <b>{quantityText(group.marketplaceTotal)}</b></span>
              </button>
            </td></tr>
            {open && group.colours.map(colour => <ColourRows key={colour.key} colour={colour} unmatched={unmatched} marketplaceName={marketplaceName} chosen={chosen} onPick={pick} />)}
          </tbody>
        })}
        {sections.length === 0 && <tbody><tr><td className="mpc-empty" colSpan={8}>{isOpen(run) ? <Busy text="Pazaryeri okunuyor…" /> : <EmptyState title="Satır Yok">Bu süzgeçle eşleşen satır yok.</EmptyState>}</td></tr></tbody>}
      </table></div>
      {data && data.rowCount > 0 && <small className="mpc-count">Toplam {data.rowCount.toLocaleString('tr-TR')} satır · {sections.length.toLocaleString('tr-TR')} model</small>}
    </>}
    {resend && <StockResendDialog productIds={resend} onClose={() => setResend(null)} onDone={() => setResend(null)} />}
  </div>
}

const directionOptions = [{ value: '', label: 'Tüm Farklar' }, { value: 'MARKETPLACE_HIGHER', label: 'Pazaryeri Fazla' }, { value: 'MARKETPLACE_LOWER', label: 'Pazaryeri Az' }, { value: 'MARKETPLACE_ON_SALE', label: 'Pazaryerinde Satışta, Panelde Yok' }]

function CountsLine({ counts }: { counts: ComparisonCounts }) {
  return <span className="mpc-counts">{countParts(counts).map(part => <span key={part.label} className={`is-${part.tone}`}>{part.label} <b>{part.count.toLocaleString('tr-TR')}</b></span>)}</span>
}

function ColourRows({ colour, unmatched, marketplaceName, chosen, onPick }: { colour: ComparisonColourGroup; unmatched: boolean; marketplaceName: string; chosen: Record<string, ComparisonRow>; onPick: (row: ComparisonRow) => void }) {
  return <>
    <tr className="mpc-colour-head"><td colSpan={8}>
      <span className="mpc-colour-name"><strong>{colour.colour ?? colour.title ?? 'Renk bilgisi yok'}</strong>{colour.colour && colour.title ? <small>{colour.title}</small> : null}</span>
      <CountsLine counts={colour.counts} />
      <span className="mpc-totals">{unmatched ? null : <>Panel <b>{quantityText(colour.panelTotal)}</b> · </>}{marketplaceName} <b>{quantityText(colour.marketplaceTotal)}</b></span>
    </td></tr>
    {colour.rows.map(row => <tr key={row.id} className={`mpc-row is-${rowTone(row)}`}>
      <td className="mpc-pick"><input type="checkbox" className="rr-cb" aria-label={`${row.sku ?? row.externalCode ?? ''} satırını seç`} checked={Boolean(chosen[row.id])} onChange={() => onPick(row)} /></td>
      <td className="mpc-variant" data-label="Varyant"><strong>{row.size ?? '—'}</strong><small>{row.sku ?? row.externalCode ?? '—'}</small></td>
      <td className="mpc-code" data-label="Barkod">{row.barcode ?? '—'}</td>
      <td data-label="Sonuç"><span className={`mpc-pill is-${rowTone(row)}`}>{outcomeShortLabel(row.outcome, row.direction)}</span></td>
      <td className="is-num" data-label="Panel">{valueText(row.panelValue)}</td>
      <td className="is-num" data-label={marketplaceName}>{valueText(row.marketplaceValue)}</td>
      <td className={`is-num mpc-diff is-${directionTone(row.direction)}`} data-label="Fark">{differenceText(row.difference)}</td>
      <td className="mpc-note" data-label="Not">{row.note ?? ''}</td>
    </tr>)}
  </>
}
export default MarketplaceComparison
