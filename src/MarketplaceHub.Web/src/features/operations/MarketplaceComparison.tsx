import { Fragment, useEffect, useRef, useState } from 'react'
import { createPortal } from 'react-dom'
import { keepPreviousData, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi, hubPoll } from '../../shared/api'
import { queryKeys } from '../../shared/api/query-keys'
import { Button, EmptyState, UiIcon } from '../../shared/components'
import { Busy } from '../../shared/components/AsyncState'
import { useToastStack } from '../../shared/components/toast-stack-context'
import { appendNotification, noticeRecord } from '../../shared/notifications'
import { newIdempotencyKey, sendWindowRequest } from '../../shared/idempotency'
import { PlatformSquareMark } from '../../shared/platform-square-mark'
import { RrError, RrModal } from '../../shared/ui/rr-components'
import { StockResendDialog, type StockResendNotice } from '../catalog/products/StockResendDialog'
import { stockResendMenuLabel } from '../catalog/products/stock-resend'
import { marketplacePlatformLabel } from '../marketplace/marketplace-platform-support'
import { ChoiceField, OpsFilterCard, SearchField } from './filter-fields'
import { ExcelExportButton } from './job-list-paging'
import {
  colourIsLevel, colourOpenKey, everythingOpen, netDifference, rowResultLabel, secondaryVariantCode, sharedProductTitle, cellText, deltaText, figureSlots, latestPerConnection, retentionText, rowsPurgedText, shareBar, comparisonFieldLabels, comparisonRowQuery, countParts, countText, differenceText, differingCells, fieldsText, orderedSections, quantityText, rowTone, directionTone, emptyComparisonFilters, isOpen, outcomeChips, progressText, queryString, resendProductIds, runTime, startFields, startableConnections, valueText,
  type ComparisonColourGroup, type ComparisonCounts, type ComparisonFilters, type ComparisonGroups, type ComparisonOption, type ComparisonOutcomeFilter, type ComparisonRow, type ComparisonRun, type ComparisonStarted
} from './marketplace-comparison'
import './marketplace-comparison.css'

// İşlem Takibi › Pazaryeri Karşılaştırması (owner, 30 Nov 2026): a comparison the owner starts here by hand. It reads the
// chosen marketplace's listings once in the background and compares the chosen fields with what the panel would send
// (one row per variant, a chip per differing field). Nothing is sent or changed; from a stock difference the existing
// "Stoğu Pazaryerlerine Yeniden Gönder" window can be opened for its models. Ürünler › Pazaryeriyle Karşılaştır opens the
// same start window for the chosen products' models (StartComparisonDialog with productIds).
const pollMs = 5_000
const searchDelayMs = 350

// headSlot: the page heading's action area (İşlem Takibi shows the primary action at the top right, like the other pages).
// undefined renders the button inline; null waits for the slot to mount.
export function MarketplaceComparison({ headSlot }: { headSlot?: HTMLElement | null } = {}) {
  const [starting, setStarting] = useState(false)
  const [selected, setSelected] = useState<string | null>(null)
  const runs = useQuery({
    queryKey: queryKeys.marketplaceComparison('runs'),
    queryFn: ({ signal }) => hubPoll<ComparisonRun[]>('/marketplace-comparisons', { signal }),
    refetchInterval: query => (query.state.data ?? []).some(isOpen) ? pollMs : 60_000
  })
  const list = runs.data ?? []
  const current = list.find(run => run.id === selected) ?? null
  const startButton = <Button onClick={() => setStarting(true)}><UiIcon name="refresh" size={14} />Karşılaştırma Başlat</Button>
  if (current) return <ComparisonResult run={current} onBack={() => setSelected(null)} />
  return <div className="mpc">
    {headSlot === undefined ? <div className="mpc-head">{startButton}</div> : headSlot ? createPortal(startButton, headSlot) : null}
    {runs.isLoading ? <Busy text="Karşılaştırmalar yükleniyor…" /> : runs.isError && list.length === 0 ? <RrError error={runs.error} onRetry={() => void runs.refetch()} /> : list.length === 0
      ? <EmptyState title="Henüz Karşılaştırma Yok">Karşılaştırma Başlat ile bir pazaryerinin ilanlarını panelle karşılaştırın.</EmptyState>
      : <>
        <div className="mpc-runs">{latestPerConnection(list).map(({ run, history }) => <RunCard key={run.id} run={run} history={history} onOpen={setSelected} />)}</div>
        {retentionText(list[0]) && <small className="mpc-retention">{retentionText(list[0])}</small>}
      </>}
    {starting && <StartComparisonDialog onClose={() => setStarting(false)} onStarted={started => { setStarting(false); if (started.runs[0]) setSelected(started.runs[0].id) }} />}
  </div>
}

// A marketplace's current state: its newest run (owner, 2 Dec 2026: "prof dursun"). Fixed figure slots in a fixed order,
// the change against the previous comparable run beside each figure, a share bar, one line for the run's state (a warning
// or the read's progress), and the actions in a footer. The whole card opens the result; its buttons do their own thing.
function RunCard({ run, history, onOpen }: { run: ComparisonRun; history: ComparisonRun[]; onOpen: (runId: string) => void }) {
  const [showHistory, setShowHistory] = useState(false)
  const name = run.connectionName || marketplacePlatformLabel(run.platformCode)
  const meta = `${runTime(run.createdAt)} · ${scopeText(run)} · ${fieldsText(run.fields)}`
  const running = isOpen(run)
  const share = shareBar(run)
  // "Sonucu Aç" stretches over the whole card (CSS), so a click anywhere on it opens the result; the footer's other
  // buttons sit above that layer.
  return <><article className={`mpc-card${running ? ' is-running' : ''}`} aria-label={name}>
    <header className="mpc-card-head">
      <PlatformSquareMark code={run.platformCode} name={name} size="sm" /><strong>{name}</strong>
      <span className={`mpc-status is-${run.status.toLowerCase()}`}>{run.statusLabel}</span>
    </header>
    <div className="mpc-card-meta"><span title={meta}>{meta}</span><b>{run.listingsRead.toLocaleString('tr-TR')} ilan okundu</b></div>
    <div className={`mpc-card-bar${running ? ' is-progress' : ''}`} aria-hidden="true">
      {!running && <><i className="is-same" style={{ width: `${share.same}%` }} /><i className="is-different" style={{ width: `${share.different}%` }} /><i className="is-other" style={{ width: `${share.other}%` }} /></>}
    </div>
    <p className={`mpc-card-state${run.error ? ' is-warning' : ''}`} title={run.error ?? undefined}>{run.error ?? (running ? `Okunuyor: ${progressText(run)}` : run.rowsPurged ? rowsPurgedText : run.previous && run.status === 'COMPLETED' ? `Önceki sonuca göre (${runTime(run.previous.createdAt)})` : ' ')}</p>
    <dl className="mpc-card-figures">{figureSlots(run).map(slot => <div key={slot.key} className={`is-${slot.tone}`}>
      <dt>{slot.label}</dt>
      <dd><b>{countText(slot.value)}</b>{slot.delta != null && <small className={`is-${slot.deltaTone}`}>{deltaText(slot.delta)}</small>}</dd>
    </div>)}</dl>
    <footer className="mpc-card-foot">
      <button type="button" className="mpc-card-open" onClick={() => onOpen(run.id)} aria-label={`${name} sonucunu aç`}>Sonucu Aç</button>
      <ExcelExportButton path={`/marketplace-comparisons/${run.id}/export.xlsx`} query={{}} fallbackName="pazaryeri-karsilastirma.xlsx" disabled={running || run.rowsPurged} />
      {history.length > 0 && <button type="button" className="mpc-card-history" onClick={() => setShowHistory(true)}>Geçmiş ({history.length.toLocaleString('tr-TR')})</button>}
    </footer>
  </article>
    {showHistory && <RrModal crumb={name} title="Önceki Sonuçlar" size="lg" modalClass="mpc-history-modal" onClose={() => setShowHistory(false)}>
      <ul className="mpc-history">{history.map(entry => <li key={entry.id}>
        <button type="button" onClick={() => { setShowHistory(false); onOpen(entry.id) }}>
          <span className="mpc-history-when"><strong>{runTime(entry.createdAt)}</strong><small>{scopeText(entry)} · {fieldsText(entry.fields)}</small></span>
          <span className="mpc-history-figures"><span className="is-danger"><small>Farklı</small><b>{countText(entry.different)}</b></span><span><small>Aynı</small><b>{countText(entry.same)}</b></span><span><small>Eşleşmeyen</small><b>{countText(entry.unmatched)}</b></span></span>
          <span className={`mpc-status is-${entry.status.toLowerCase()}`}>{entry.rowsPurged ? 'Özet' : entry.statusLabel}</span>
        </button>
      </li>)}</ul>
    </RrModal>}
  </>
}

const scopeText = (run: Pick<ComparisonRun, 'scope' | 'scopeModelCount'>) => run.scope === 'MODELS' ? `${run.scopeModelCount.toLocaleString('tr-TR')} Model` : 'Tüm Ürünler'

/** The start window. productIds: Ürünler › Pazaryeriyle Karşılaştır, the chosen products (their models are compared). */
export function StartComparisonDialog({ onClose, onStarted, productIds }: { onClose: () => void; onStarted: (started: ComparisonStarted) => void; productIds?: string[] }) {
  // This opening of the window: a second press with the same choices starts nothing twice; changed choices or a press
  // after a refusal (a run under way) is a new request (sendWindowRequest).
  const windowId = useRef(newIdempotencyKey())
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
  const fieldList = startFields(all, connections)
  // A marketplace is offered when it can compare one of the chosen fields; a chosen field it lacks is left out of its run.
  const usableFor = (option: ComparisonOption) => startable.includes(option) && option.fields.some(field => field.available && fields.includes(field.field))
  const chosenUsable = all.filter(option => connections.includes(option.connectionId) && usableFor(option)).map(option => option.connectionId)
  const toggle = (list: string[], value: string) => list.includes(value) ? list.filter(item => item !== value) : [...list, value]
  async function start() {
    setSending(true); setError('')
    try {
      const body = JSON.stringify({ connectionIds: chosenUsable, fields, productIds: productIds?.length ? productIds : null })
      const started = await sendWindowRequest('marketplace-comparison', windowId.current, body, key => hubApi<ComparisonStarted>('/marketplace-comparisons', { method: 'POST', headers: { 'Idempotency-Key': key }, body }))
      await queryClient.invalidateQueries({ queryKey: queryKeys.marketplaceComparison('runs') })
      onStarted(started)
    } catch (reason) { setError(reason instanceof Error ? reason.message : 'Karşılaştırma başlatılamadı.') } finally { setSending(false) }
  }
  const foot = <><span className="rr-note" role="status">{error}</span><button type="button" className="rr-btn" onClick={onClose} disabled={sending}>Vazgeç</button><button type="button" className="rr-btn rr-primary" onClick={() => void start()} disabled={sending || chosenUsable.length === 0 || fields.length === 0}>{sending ? 'Başlatılıyor…' : 'Karşılaştırmayı Başlat'}</button></>
  const desc = productIds?.length
    ? `Seçtiğiniz ${productIds.length.toLocaleString('tr-TR')} ürünün modelleri (tüm renkleriyle) seçtiğiniz pazaryerlerinde panelle karşılaştırılır. Hiçbir şey gönderilmez.`
    : 'Seçtiğiniz pazaryerlerinin ilanları bir kez okunur ve seçtiğiniz alanlar panelle karşılaştırılır. Hiçbir şey gönderilmez.'
  return <RrModal crumb={productIds?.length ? 'Ürünler' : 'İşlem Takibi'} title="Pazaryeri Karşılaştırması" desc={desc} size="lg" modalClass="mpc-modal" locked={sending} onClose={onClose} foot={foot}>
    {options.isLoading ? <Busy text="Pazaryerleri okunuyor…" /> : <div className="mpc-start">
      <section><h3>Pazaryerleri</h3>
        <div className="mpc-choices">{all.map(option => {
          const usable = usableFor(option)
          const name = option.connectionName || marketplacePlatformLabel(option.platformCode)
          return <label key={option.connectionId} className={`mpc-choice${usable ? '' : ' is-off'}`} title={option.running ? 'Bu pazaryerinde bir karşılaştırma sürüyor.' : usable ? undefined : 'Bu pazaryeri seçilen alanların hiçbirini karşılaştıramıyor.'}>
            <input type="checkbox" className="rr-cb" disabled={!usable} checked={usable && connections.includes(option.connectionId)} onChange={() => setConnections(current => toggle(current, option.connectionId))} />
            <PlatformSquareMark code={option.platformCode} name={name} size="sm" /><span>{name}</span>{option.running ? <small>Sürüyor</small> : !usable ? <small>Alan Yok</small> : null}
          </label>
        })}</div>
      </section>
      <section><h3>Karşılaştırılacak Alanlar</h3>
        <div className="mpc-choices">{fieldList.map(field => {
          const reason = field.unavailable.map(item => `${item.name}: ${item.reason}`).join('\n')
          return <label key={field.field} className={`mpc-choice${field.enabled ? '' : ' is-off'}`} title={reason || undefined}>
            <input type="checkbox" className="rr-cb" disabled={!field.enabled} checked={field.enabled && fields.includes(field.field)} onChange={() => setFields(current => toggle(current, field.field))} />
            <span>{field.label}</span>{field.unavailable.length > 0 && <small>{field.enabled ? `${field.unavailable.map(item => item.name).join(', ')} için yok` : 'Seçili pazaryerlerinde yok'}</small>}
          </label>
        })}</div>
        <p className="mpc-help">Her alan panelin o pazaryerine göndereceği değerle karşılaştırılır: fiyat Özel Fiyat ya da panel fiyatı (pazaryerinin KDV ve yuvarlamasıyla), stok kullanılabilir stok eksi güvenlik stoğu (Shopify'da gönderimin yazdığı tek etkin konumun stoğu). Ad ve açıklama boşluklar sadeleştirilip (açıklama HTML'siz) birebir, kod ve marka adı büyük-küçük harf ayırmadan karşılaştırılır. Okunamayan değer 0 ya da boş sayılmaz, “Okunamadı” olarak gösterilir.</p>
      </section>
    </div>}
  </RrModal>
}

function ComparisonResult({ run, onBack }: { run: ComparisonRun; onBack: () => void }) {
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
  async function cancel() {
    setCancelError('')
    try {
      await hubApi(`/marketplace-comparisons/${run.id}/cancel`, { method: 'POST' })
      await queryClient.invalidateQueries({ queryKey: queryKeys.marketplaceComparison('runs') })
    } catch (reason) { setCancelError(reason instanceof Error ? reason.message : 'Karşılaştırma durdurulamadı.') }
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
  // The note reads under its row across the table (owner, 2 Dec 2026: it wrapped into four lines in its own column).
  const columns = hasStock ? 8 : 5
  const fieldOptions = [{ value: '', label: 'Tüm Alanlar' }, ...run.fields.map(field => ({ value: field, label: comparisonFieldLabels[field] ?? field }))]
  const resultMeta = `${runTime(run.createdAt)} · ${scopeText(run)} · Alan: ${fieldsText(run.fields)} · ${progressText(run)}`
  const activeFilters = (filters.direction ? 1 : 0) + (filters.field ? 1 : 0) + (filters.search.trim() ? 1 : 0)
  return <div className="mpc">
    <div className="mpc-result-head">
      <button type="button" className="mpc-back" onClick={onBack}><UiIcon name="arrowLeft" size={14} />Karşılaştırmalar</button>
      <div className="mpc-result-title"><PlatformSquareMark code={run.platformCode} name={name} size="sm" /><strong>{name}</strong><span className={`mpc-status is-${run.status.toLowerCase()}`}>{run.statusLabel}</span></div>
      <small className="mpc-result-meta" title={resultMeta}>{resultMeta}</small>
      {isOpen(run) && <Button variant="secondary" size="sm" onClick={() => void cancel()} disabled={run.cancelRequested}>{run.cancelRequested ? 'Durduruluyor…' : 'Durdur'}</Button>}
    </div>
    {cancelError && <div role="alert" className="jobs-reference-state jobs-reference-state-error">{cancelError}</div>}
    {run.error && <div role="alert" className="jobs-reference-state jobs-reference-state-error">{run.error}</div>}
    <div className="mpc-chips" role="tablist" aria-label="Karşılaştırma sonucu">
      <button type="button" role="tab" aria-selected={filters.outcome === 'differences'} className={`mpc-chip${filters.outcome === 'differences' ? ' is-on' : ''}`} onClick={() => update({ outcome: 'differences' })}>Yalnız Farklılar</button>
      {outcomeChips(run).map(chip => <button key={chip.value} type="button" role="tab" aria-selected={filters.outcome === chip.value} className={`mpc-chip is-${chip.tone}${filters.outcome === chip.value ? ' is-on' : ''}`} title={chip.title} onClick={() => update({ outcome: chip.value as ComparisonOutcomeFilter })}>{chip.label} <b>{countText(chip.count)}</b></button>)}
    </div>
    <OpsFilterCard label="Karşılaştırma filtreleri" active={activeFilters} clearCount={(filters.direction ? 1 : 0) + (filters.field ? 1 : 0) + (searchText.trim() ? 1 : 0)} onClear={() => { setSearchText(''); update({ direction: '', field: '', search: '' }) }} onApply={() => update({ search: searchText })}>
      <SearchField label="Ürün Ara" ariaLabel="Karşılaştırmada ara" placeholder="Model kodu, stok kodu, barkod veya ürün adı" value={searchText} onChange={value => setSearchText(value.slice(0, 100))} onEnter={() => update({ search: searchText })} />
      {run.fields.length > 1 && <ChoiceField name="Farklı Alan" value={filters.field} options={fieldOptions} onChange={value => update({ field: value })} />}
      {hasStock && <ChoiceField name="Stok Farkı" value={filters.direction} options={directionOptions} onChange={value => update({ direction: value as ComparisonFilters['direction'] })} />}
    </OpsFilterCard>
    <div className="jobs-reference-toolbar mpc-toolbar">
      {chosenRows.length > 0 && <span className="mpc-selected">{`${chosenRows.length.toLocaleString('tr-TR')} satır seçildi`}</span>}
      <div className="jobs-reference-toolbar-actions">
        <Button variant="secondary" size="sm" className="mpc-open-all" disabled={sections.length === 0} aria-pressed={everyOpen} onClick={openAll}>{everyOpen ? 'Tümünü Kapat' : 'Tümünü Aç'}</Button>
        <Button variant="secondary" size="sm" disabled={resendIds.length === 0} onClick={() => setResend(resendIds)} title="Seçili satırların modellerini Stoğu Pazaryerlerine Yeniden Gönder penceresinde açar.">Stoğu Pazaryerlerine Yeniden Gönder</Button>
        <ExcelExportButton path={`/marketplace-comparisons/${run.id}/export.xlsx`} query={comparisonRowQuery(filters)} fallbackName="pazaryeri-karsilastirma.xlsx" disabled={!data?.rowCount} />
      </div>
    </div>
    {data?.truncated && <div role="status" className="jobs-reference-state">Sonuç çok büyük; ilk 50.000 satır gruplandı. Excel ile ya da arama ile daraltın.</div>}
    {run.rowsPurged ? <div role="status" className="jobs-reference-state">{rowsPurgedText}</div> : groups.isLoading ? <Busy text="Sonuç yükleniyor…" /> : groups.isError && !data ? <RrError error={groups.error} onRetry={() => void groups.refetch()} /> : <>
      <div className="mpc-table-scroll"><table className="mpc-table mpc-grouped">
        <colgroup>{hasStock ? <><col className="mpc-col-gutter" /><col className="mpc-col-pick" /><col className="mpc-col-variant" /><col className="mpc-col-code" /><col className="mpc-col-result" /><col className="mpc-col-stock" /><col className="mpc-col-stock-mp" /><col className="mpc-col-diff" /><col /><col className="mpc-col-gutter" /></> : <><col className="mpc-col-gutter" /><col className="mpc-col-pick" /><col className="mpc-col-variant" /><col className="mpc-col-code" /><col className="mpc-col-result" /><col /><col className="mpc-col-gutter" /></>}</colgroup>
        <thead><tr><th className="mpc-gutter" aria-hidden="true" /><th><span className="sr-only">Seç</span></th><th>Varyant</th><th>Barkod</th><th>Sonuç</th>{hasStock && <><th className="is-num">Panel Stok</th><th className="is-num">{marketplaceName} Stok</th><th className="is-num">Fark</th></>}<th title={`Her çipte ilk değer panelin, ikinci değer ${marketplaceName} değeridir.`}>Farklı Alanlar (Panel → Pazaryeri)</th><th className="mpc-gutter" aria-hidden="true" /></tr></thead>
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
                  <span className="mpc-model-name"><strong>{group.modelCode ?? 'Model kodu yok'}</strong>{shownTitle ? <span className="mpc-model-title" title={shownTitle}>{shownTitle}</span> : null}{group.colours.length === 1 && group.colours[0].colour ? <small>{group.colours[0].colour}</small> : null}{group.brand ? <small>{group.brand}</small> : null}</span>
                  {hasStock && <span className="mpc-totals">{unmatched ? null : <>Panel <b>{quantityText(group.panelTotal)}</b> · </>}{marketplaceName} <b>{quantityText(group.marketplaceTotal)}</b></span>}
                </button>
              </td>
              {/* The summary sits under the "Sonuç" column; the totals below sit under their own number columns. */}
              <td className="mpc-head-result" colSpan={hasStock ? 1 : 3}>{unmatched ? <em className="mpc-unmatched-badge">Eşleşmeyen</em> : null}<CountsLine counts={group.counts} /></td>
              {hasStock && <><TotalCells panel={group.panelTotal} marketplace={group.marketplaceTotal} unmatched={unmatched} /><td className="mpc-col-fill" colSpan={2} /></>}
            </tr>
            {open && group.colours.length > 0 && <>
              {group.colours.map(colour => <ColourRows key={colour.key} colour={colour} modelTitle={modelTitle} level={colourIsLevel(group)} open={opened.has(colourOpenKey(group.key, colour.key))} onToggle={() => toggle(colourOpenKey(group.key, colour.key))} unmatched={unmatched} marketplaceName={marketplaceName} hasStock={hasStock} columns={columns} chosen={chosen} onPick={pick} />)}
              <tr className="mpc-spacer is-end" aria-hidden="true"><td colSpan={columns + 2} /></tr>
            </>}
            <tr className="mpc-model-gap" aria-hidden="true"><td colSpan={columns + 2} /></tr>
          </tbody>
        })}
        {sections.length === 0 && <tbody><tr><td className="mpc-empty" colSpan={columns}>{isOpen(run) ? <Busy text="Pazaryeri okunuyor…" /> : <EmptyState title="Satır Yok">Bu süzgeçle eşleşen satır yok.</EmptyState>}</td></tr></tbody>}
      </table></div>
      {data && data.rowCount > 0 && <small className="mpc-count">Toplam {data.rowCount.toLocaleString('tr-TR')} satır · {sections.length.toLocaleString('tr-TR')} model</small>}
    </>}
    {resend && <StockResendDialog productIds={resend} onClose={() => setResend(null)} onDone={reportResend} />}
  </div>
}

const directionOptions = [{ value: '', label: 'Tüm Farklar' }, { value: 'MARKETPLACE_HIGHER', label: 'Pazaryeri Fazla' }, { value: 'MARKETPLACE_LOWER', label: 'Pazaryeri Az' }, { value: 'MARKETPLACE_ON_SALE', label: 'Pazaryerinde Satışta, Panelde Yok' }]

function CountsLine({ counts }: { counts: ComparisonCounts }) {
  return <span className="mpc-counts">{countParts(counts).map(part => <span key={part.label} className={`is-${part.tone}`}>{part.label} <b>{part.count.toLocaleString('tr-TR')}</b></span>)}</span>
}

// The three number cells of a header row, under the Panel Stok / <Pazaryeri> Stok / Fark columns of the rows below it
// (owner, 2 Dec 2026): the totals sit on the same right edge as the sizes' figures; Fark is the net difference.
function TotalCells({ panel, marketplace, unmatched }: { panel: number; marketplace: number; unmatched: boolean }) {
  const net = unmatched ? null : netDifference(panel, marketplace)
  const tone = net == null || net === 0 ? 'muted' : net > 0 ? 'danger' : 'warning'
  return <>
    <td className="is-num mpc-total-cell">{unmatched ? '' : quantityText(panel)}</td>
    <td className="is-num mpc-total-cell">{quantityText(marketplace)}</td>
    <td className={`is-num mpc-total-cell mpc-diff is-${tone}`}>{net == null ? '' : differenceText(net)}</td>
  </>
}

// A colour is one block (head bar and, when open, its sizes) inside the open model, with its own frame and a gap above.
function ColourRows({ colour, modelTitle, level, open, onToggle, unmatched, marketplaceName, hasStock, columns, chosen, onPick }: { colour: ComparisonColourGroup; modelTitle: string | null; level: boolean; open: boolean; onToggle: () => void; unmatched: boolean; marketplaceName: string; hasStock: boolean; columns: number; chosen: Record<string, ComparisonRow>; onPick: (row: ComparisonRow) => void }) {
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
    {hasStock && <span className="mpc-totals">{unmatched ? null : <>Panel <b>{quantityText(colour.panelTotal)}</b> · </>}{marketplaceName} <b>{quantityText(colour.marketplaceTotal)}</b></span>}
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
      {hasStock && <><TotalCells panel={colour.panelTotal} marketplace={colour.marketplaceTotal} unmatched={unmatched} /><td className="mpc-edge-r mpc-col-fill" /></>}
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
        <td className="mpc-fields mpc-edge-r" data-label="Farklı Alanlar (Panel → Pazaryeri)">{differingCells(row, hasStock).map(cell => <span key={cell.field} className="mpc-field-chip" title={`${cell.fieldLabel}: panel ${cellText(cell.panel)} · ${marketplaceName} ${cellText(cell.marketplace)}`}>
          <b>{cell.fieldLabel}</b><span>{cellText(cell.panel)} → {cellText(cell.marketplace)}</span>
        </span>)}{row.note ? <small className="mpc-row-note">{row.note}</small> : null}</td>
        {/* On a phone the row is a card and the note one of its lines; on a wider screen it reads under the row. */}
        <td className="mpc-note" data-label="Not">{row.note ?? ''}</td>
        <td className="mpc-gutter" />
      </tr>
      </Fragment>
    })}
  </>
}
export default MarketplaceComparison
