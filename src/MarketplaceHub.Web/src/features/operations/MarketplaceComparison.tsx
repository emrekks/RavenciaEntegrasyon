import { Suspense, useEffect, useRef, useState } from 'react'
import { lazyPage } from '../../shared/lazy-page'
import { createPortal } from 'react-dom'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi, hubPoll } from '../../shared/api'
import { queryKeys } from '../../shared/api/query-keys'
import { Button, EmptyState, UiIcon } from '../../shared/components'
import { Busy } from '../../shared/components/AsyncState'
import { newIdempotencyKey, sendWindowRequest } from '../../shared/idempotency'
import { PlatformSquareMark } from '../../shared/platform-square-mark'
import { RrError, RrModal } from '../../shared/ui/rr-components'
import { marketplacePlatformLabel } from '../marketplace/marketplace-platform-support'
import { ExcelExportButton } from './job-list-paging'
import {
  figureSlots, latestPerConnection, retentionText, rowsPurgedText, shareBar, fieldsText, scopeText, countText, deltaText, isOpen, progressText, runTime, startFields, startableConnections,
  type ComparisonOption, type ComparisonRun, type ComparisonStarted
} from './marketplace-comparison'
import './marketplace-comparison.css'

// İşlem Takibi › Pazaryeri Karşılaştırması (owner, 30 Nov 2026): a comparison the owner starts here by hand. It reads the
// chosen marketplace's listings once in the background and compares the chosen fields with what the panel would send
// (one row per variant, a chip per differing field). Nothing is sent or changed; from a stock difference the existing
// "Stok ve Fiyatı Yeniden Gönder" window can be opened for its models. Ürünler › Pazaryeriyle Karşılaştır opens the
// same start window for the chosen products' models (StartComparisonDialog with productIds).
const pollMs = 5_000
const ComparisonResult = lazyPage(() => import('./MarketplaceComparisonResult'))

// headSlot: the page heading's action area (İşlem Takibi shows the primary action at the top right, like the other pages).
// null (not mounted yet) shows no button.
export function MarketplaceComparison({ headSlot = null }: { headSlot?: HTMLElement | null } = {}) {
  const [starting, setStarting] = useState(false)
  const [selected, setSelected] = useState<string | null>(null)
  const runs = useQuery({
    queryKey: queryKeys.marketplaceComparison('runs'),
    queryFn: ({ signal }) => hubPoll<ComparisonRun[]>('/marketplace-comparisons', { signal }),
    refetchInterval: query => (query.state.data ?? []).some(isOpen) ? pollMs : 60_000
  })
  const list = runs.data ?? []
  const current = list.find(run => run.id === selected) ?? null
  const startButton = <Button aria-label="Karşılaştırma Başlat"
    onClick={
    () => setStarting(true)
  }>
    <UiIcon name="refresh" size={14} />
    <span className="jc-export-long">Karşılaştırma Başlat</span>
    <span className="jc-export-short" aria-hidden="true">Başlat</span>
  </Button>
  if (current) return <Suspense fallback={<Busy text="Sonuç yükleniyor…" />}><ComparisonResult run={current} onBack={() => setSelected(null)} /></Suspense>
  return <div className="mpc">
    {headSlot && createPortal(startButton, headSlot)}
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
  const meta = `${runTime(run.createdAt)}, ${scopeText(run)}, ${fieldsText(run.fields)}`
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
    <p className={
      `mpc-card-state${run.error ? ' is-warning' : ''}`
    }
      title={
      run.error ?? undefined
    }>
      {run.error ?? (running ? `Okunuyor: ${progressText(run)}` : run.rowsPurged ? rowsPurgedText : run.previous && run.status === 'COMPLETED' ? `Önceki sonuca göre (${runTime(run.previous.createdAt)})` : ' ')}
    </p>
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
          <span className="mpc-history-when"><strong>{runTime(entry.createdAt)}</strong><small>{scopeText(entry)}, {fieldsText(entry.fields)}</small></span>
          <span className="mpc-history-figures">
            <span className="is-danger"><small>Farklı</small><b>{countText(entry.different)}</b></span>
            <span><small>Aynı</small><b>{countText(entry.same)}</b></span>
            <span><small>Eşleşmeyen</small><b>{countText(entry.unmatched)}</b></span>
          </span>
          <span className={`mpc-status is-${entry.status.toLowerCase()}`}>{entry.rowsPurged ? 'Özet' : entry.statusLabel}</span>
        </button>
      </li>)}</ul>
    </RrModal>}
  </>
}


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
  const foot = <>
    <span className="rr-note" role="status">{error}</span>
    <button type="button" className="rr-btn" onClick={onClose} disabled={sending}>Vazgeç</button>
    <button type="button" className="rr-btn rr-primary" onClick={() => void start()} disabled={sending || chosenUsable.length === 0 || fields.length === 0}>{sending ? 'Başlatılıyor…' : 'Karşılaştırmayı Başlat'}</button>
  </>
  const desc = productIds?.length
    ? `Seçtiğiniz ${productIds.length.toLocaleString('tr-TR')} ürünün modelleri (tüm renkleriyle) seçtiğiniz pazaryerlerinde panelle karşılaştırılır. Hiçbir şey gönderilmez.`
    : 'Seçtiğiniz pazaryerlerinin ilanları bir kez okunur ve seçtiğiniz alanlar panelle karşılaştırılır. Hiçbir şey gönderilmez.'
  return <RrModal crumb={productIds?.length ? 'Ürünler' : 'İşlem Takibi'} title="Pazaryeri Karşılaştırması" desc={desc} size="lg" modalClass="mpc-modal" locked={sending} onClose={onClose} foot={foot}>
    {options.isLoading ? <Busy text="Pazaryerleri okunuyor…" /> : <div className="mpc-start">
      <section><h3>Pazaryerleri</h3>
        <div className="mpc-choices">{all.map(option => {
          const usable = usableFor(option)
          const name = option.connectionName || marketplacePlatformLabel(option.platformCode)
          return <label key={
            option.connectionId
          }
            className={
            `mpc-choice${usable ? '' : ' is-off'}`
          }
            title={
            option.running ? 'Bu pazaryerinde bir karşılaştırma sürüyor.' : usable ? undefined : 'Bu pazaryeri seçilen alanların hiçbirini karşılaştıramıyor.'
          }>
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

export default MarketplaceComparison
