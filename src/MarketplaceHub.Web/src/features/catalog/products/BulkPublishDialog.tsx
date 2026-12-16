import type { ApiAnswer } from '../../../shared/api/api-answer'
import { Suspense, lazy, useMemo, useRef, useState } from 'react'
import { createPortal } from 'react-dom'
import { useQueryClient } from '@tanstack/react-query'
import { hubApi } from '../../../shared/api'
import { DialogSurface, TitleHint, UiIcon } from '../../../shared/components'
import { newIdempotencyKey, newSendCorrelationId, sendCorrelationHeader } from '../../../shared/idempotency'
import { followJobOutcomes, groupedOutcomeFeedback, outcomeTarget, type FollowedJob } from '../../../shared/job-outcome'
import { followedOutcomeNotice } from '../../../shared/job-outcome-notice'
import type { NotificationDetail } from '../../../shared/notifications'
import { DraftLeaveDialog, useUnsavedChangesGuard } from '../../../shared/draft-edits'
import type { MarketplaceConnection, Product } from '../shared'
import { addBulkPublicationResult, bulkPublishFailureDetails, bulkPublishMissingVat, bulkPublishRequestBody, bulkPublishResultMessage, type BulkPublicationResult } from './bulk-publish-run'
import { bulkPublishPlan } from './bulk-publish-readiness'
import { useBulkPublicationReadiness } from './use-bulk-readiness'
import { bulkPublishModelTooltip, bulkPublishPlatformName, summarizeBulkPublishModels, summarizeBulkPublishStatus } from './bulk-publish-status'
import { BulkPublishPlatformCard, allRecordsBlocked } from './BulkPublishPlatformCard'
import { BulkPublishTabs, type BulkPublishTab } from './BulkPublishTabs'
import { productFamilyKey } from './product-family-key'
import { collectPublishGaps, noGaps, productsFilter, readyRecords, type GapFilter } from './publish-gaps/collect-gaps'
import { modelCodesText } from './publish-gaps/gap-texts'
import { useGapChoices } from './publish-gaps/use-gap-choices'
import './bulk-publish-model-tip.css'
import './bulk-publish-window.css'
import '../product-editor/product-editor-design-system.css'
import '../product-editor/product-editor-hydration.css'
import { queryKeys } from '../../../shared/api/query-keys'

export type BulkPublishNotice = { title: string; message: string; kind: 'success' | 'error' | 'info' | 'warning'; details?: NotificationDetail[]; lines?: string[]; persistent?: boolean; record?: boolean }

const PublishGapsTab = lazy(() => import('./publish-gaps/PublishGapsTab'))

const emptyResult: BulkPublicationResult = { queued: 0, skipped: 0, failed: [] }

// Product list "Platformlara Yayınla" for several cards: the same popup as a single product's "Platformlarda Yayınla"
// (the editor's publish step), one card per connection with an on/off switch. Cards already on a marketplace (matched,
// live or still in progress) are skipped by the server; a missing marketplace price is filled from the general price, as
// the editor does, with the VAT of the product card (its KDV Oranı), else of the record's offer elsewhere; the popup
// asks for no VAT. `products` (the selected records the list holds) feeds each card's "Yayın Durumu" summary, keeps a
// model family in one slice and counts the records with no VAT anywhere. Refused records reach the notification center
// with their reason.
// Its second tab, "Eksikleri Gider", lists what holds the records back by cause and for every store at once, and maps it in place
// (publish-gaps). What was chosen there stays while the tabs change and is asked about before the window closes.
export function BulkPublishDialog({ productIds, cardCount, connections, products, onClose, onDone }: {
  productIds: string[]
  cardCount: number
  connections: MarketplaceConnection[]
  products?: Product[]
  onClose: () => void
  onDone: (notice: BulkPublishNotice) => void
}) {
  const client = useQueryClient()
  const [pickedIds, setPickedIds] = useState<string[]>([])
  const [tab, setTab] = useState<BulkPublishTab>('stores')
  const [gapFilter, setGapFilter] = useState<GapFilter>('')
  const [confirmClose, setConfirmClose] = useState(false)
  const [running, setRunning] = useState(false)
  const [progress, setProgress] = useState(0)
  const [result, setResult] = useState<BulkPublicationResult | null>(null)
  const [error, setError] = useState<string | null>(null)
  // The slices of the run and the first one not sent yet: a run cut short (network, server) goes on from there. Each
  // slice names its stores: a store with records that have required gaps gets only its ready records.
  const planRef = useRef<{ chunks: Array<{ productIds: string[]; connectionIds: string[] }>; total: number } | null>(null)
  const runIdRef = useRef<string | null>(null)
  const [resumeAt, setResumeAt] = useState<number | null>(null)
  // A selected id the list no longer holds counts as unknown in the summary instead of being dropped from the total.
  const selectedRecords = useMemo(() => {
    if (!products) return null
    const byId = new Map(products.map(product => [product.id, product]))
    return productIds.map(id => byId.get(id) ?? null)
  }, [productIds, products])
  const modelTips = useMemo(() => new Map(connections.map(connection => [connection.id, selectedRecords?.length ? bulkPublishModelTooltip(summarizeBulkPublishModels(selectedRecords, connection)) : null])), [connections, selectedRecords])
  // Records with no KDV Oranı on the card and no offer to take one from: the server refuses them, so the popup says so.
  const missingVat = useMemo(() => bulkPublishMissingVat(selectedRecords), [selectedRecords])
  const knownRecords = useMemo(() => (selectedRecords ?? []).filter((record): record is Product => record !== null), [selectedRecords])
  // The editor's publish checks on every selected record; the cards stay masked until all are checked.
  const readiness = useBulkPublicationReadiness(productIds, connections, selectedRecords)
  const checking = !readiness.done || readiness.rechecking.size > 0
  // The gaps by cause. A store the checks hold back entirely is not published to, also when it was picked before they said so.
  const gaps = useMemo(() => readiness.done ? collectPublishGaps(readiness.byConnection, connections) : noGaps, [connections, readiness.byConnection, readiness.done])
  const gapWork = useGapChoices(gaps, readiness)
  const connectionIds = pickedIds.filter(id => !allRecordsBlocked(readiness.byConnection.get(id)))
  const ready = useMemo(() => readyRecords(readiness.byConnection, gaps, connections), [connections, gaps, readiness.byConnection])
  const stores = useMemo(() => connections.map(connection => {
    const name = bulkPublishPlatformName(connection.platformCode)
    const shared = connections.filter(other => other.platformCode === connection.platformCode).length > 1
    return { id: connection.id, platformCode: connection.platformCode, name: shared ? connection.displayName || name : name }
  }), [connections])
  useUnsavedChangesGuard(gapWork.count > 0)
  const models = modelCodesText(knownRecords.map(record => ({ key: productFamilyKey(record), code: record.modelCode?.trim() || record.variants.map(variant => variant.modelCode?.trim()).find(Boolean) || record.title })))
  // A record the list has no status for, and whose publication status says it is not out there, counts as not published.
  const summaries = useMemo(() => new Map(connections.map(connection => {
    if (!selectedRecords) return [connection.id, null]
    const notPublished = new Set((readiness.byConnection.get(connection.id)?.entries ?? []).filter(entry => entry.notPublished).map(entry => entry.productId))
    const records = selectedRecords.map((record, index) => notPublished.has(productIds[index]) ? { platformStatuses: [{ platform: connection.displayName, platformCode: connection.platformCode, status: 'UNLINKED' }] } as Pick<Product, 'platformStatuses'> : record)
    return [connection.id, summarizeBulkPublishStatus(records, connection)]
  })), [connections, productIds, readiness.byConnection, selectedRecords])
  const resumable = resumeAt !== null
  const locked = running || Boolean(result) || resumable
  const close = () => {
    if (running || gapWork.progress) return
    if (gapWork.count) setConfirmClose(true)
    else onClose()
  }
  // A store's red pill: its own decisions, or the product gaps when only those hold it back.
  const showGaps = (connectionId: string) => { setGapFilter(gaps.byStore.has(connectionId) ? connectionId : productsFilter); setTab('gaps') }

  function toggle(connectionId: string) {
    setPickedIds(ids => ids.includes(connectionId) ? ids.filter(id => id !== connectionId) : [...ids, connectionId])
  }

  async function publish(resume: boolean) {
    const plan = resume && planRef.current ? planRef.current : bulkPublishPlan(productIds, knownRecords, connectionIds, readiness.byConnection)
    planRef.current = plan
    // One id for the whole run, its resumed rest included: İşlem Takibi lists a model's cards of it as one row.
    if (!resume || !runIdRef.current) runIdRef.current = newSendCorrelationId()
    const runHeaders = sendCorrelationHeader(runIdRef.current)
    const first = resume ? resumeAt ?? 0 : 0
    let index = first
    let total = resume ? result ?? emptyResult : emptyResult
    // What this call sent, for its notification: a resumed run does not report the first part's refusals again.
    let sent = emptyResult
    setRunning(true); setError(null); setResumeAt(null)
    if (!resume) { setResult(null); setProgress(0) }
    try {
      for (; index < plan.chunks.length; index++) {
        const chunk = plan.chunks[index]
        const part = await hubApi<ApiAnswer<'postProductsBulkPublicationJobs'>>('/products/bulk-publication-jobs', { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey('bulk-publication'), ...runHeaders }, body: bulkPublishRequestBody(chunk.productIds, chunk.connectionIds) })
        total = addBulkPublicationResult(total, part); sent = addBulkPublicationResult(sent, part)
        setResult(total)
        setProgress(plan.chunks.slice(0, index + 1).reduce((count, item) => count + item.productIds.length, 0))
      }
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : 'Yayın işleri oluşturulamadı.')
      // Nothing sent yet: the popup stays as it was and Yayınla starts again; otherwise the rest can be sent.
      if (index === 0) { setResult(null); planRef.current = null }
      else setResumeAt(index)
    } finally {
      setRunning(false)
    }
    if (index === first) return
    const interrupted = index < plan.chunks.length
    await Promise.all([client.invalidateQueries({ queryKey: queryKeys.products() }), client.invalidateQueries({ queryKey: queryKeys.publicationStatus() })])
    const refused = sent.failed.length > 0
    onDone({
      title: interrupted ? 'Toplu Yayın Yarıda Kesildi' : !refused ? 'Toplu Aktarım Başladı' : sent.queued ? 'Toplu Aktarım Kısmen Başladı' : 'Toplu Yayın Gönderilemedi',
      message: bulkPublishResultMessage(sent, interrupted),
      // Queued is not done (the cards show each result); a refusal next to queued cards is still a refusal.
      kind: interrupted || refused ? 'error' : 'info',
      details: refused ? bulkPublishFailureDetails(sent.failed, connections, knownRecords) : undefined
    })
    // The queued cards are followed to their result (aktarıldı / aktarılamadı with the reason), which reaches the
    // notification center even after this popup is closed; nothing reads as published before the jobs say so.
    const followed: FollowedJob[] = (sent.jobs ?? []).map(job => ({
      jobId: job.jobId,
      platformName: bulkPublishPlatformName(connections.find(connection => connection.id === job.connectionId)?.platformCode ?? ''),
      what: 'ürün',
      label: knownRecords.find(record => record.id === job.productId)?.title
    }))
    if (followed.length) {
      const target = outcomeTarget(followed)
      void followJobOutcomes(followed, target, (outcome, interim) => onDone(followedOutcomeNotice(outcome, interim)), {
        summarize: outcomes => groupedOutcomeFeedback(followed, outcomes, target),
        pollMs: 5_000
      })
    }
  }

  const selectedCount = connectionIds.length
  // "Tümünü Seç" picks every platform a card can be selected on: one where the selected records are not all live yet and
  // not all held back by required gaps.
  const selectableIds = connections.filter(connection => !summaries.get(connection.id)?.allLive && !allRecordsBlocked(readiness.byConnection.get(connection.id))).map(connection => connection.id)
  const partlyHeldBack = connectionIds.some(id => (readiness.byConnection.get(id)?.blocked.length ?? 0) > 0)
  const allSelectableSelected = selectableIds.length > 0 && selectableIds.every(id => connectionIds.includes(id))
  const toggleAll = () => setPickedIds(allSelectableSelected ? [] : selectableIds)
  return createPortal(
    <div className="workspace-modal-backdrop product-publish-popup-backdrop" role="presentation" onMouseDown={event => { if (event.target === event.currentTarget) close() }}>
      <DialogSurface as="section" onClose={close} className="workspace-modal product-publish-popup-modal bulk-publish-window" aria-labelledby="bulk-publish-title" onMouseDown={event => event.stopPropagation()}>
        <header>
          <div>
            <h2 id="bulk-publish-title">Platformlarda Yayınla<TitleHint label="Platformlarda Yayınla">Seçili ürün kartları seçtiğiniz pazar yerlerine gönderilir. Zaten yayında ya da işlemde olanlar atlanır.</TitleHint></h2>
            <p title={models || undefined}>{models || `Seçili ${cardCount.toLocaleString('tr-TR')} ürün kartı (${productIds.length.toLocaleString('tr-TR')} katalog kaydı)`}</p>
          </div>
          <button type="button" className="modal-close" onClick={close} disabled={running} aria-label="Yayın penceresini kapat"><UiIcon name="close" /></button>
        </header>
        {connections.length > 0 && <BulkPublishTabs value={tab} gapCount={readiness.done ? gaps.total : null} onChange={setTab} />}
        <div className="product-publish-popup-body" role={connections.length ? 'tabpanel' : undefined} id="bulk-publish-panel" aria-labelledby={connections.length ? `bulk-publish-tab-${tab}` : undefined}>
          <div className="product-add-page product-publish-popup"><section className="product-publish-step" aria-label="Toplu ürün yayınlama"><div className="product-publish-layout"><div className="product-publish-main">
          {tab === 'gaps' ? <Suspense fallback={null}><PublishGapsTab gaps={gaps} stores={stores} work={gapWork} filter={gapFilter} onFilter={setGapFilter} ready={ready}
            checking={readiness.done ? null : { checked: readiness.checked, total: readiness.total }} busy={Boolean(gapWork.progress) || readiness.rechecking.size > 0}
            onBack={() => setTab('stores')} onClose={close} /></Suspense> : <>
          {connections.length
            ? <div className="publish-platform-grid" role="group" aria-label="Yayın platformları">{connections.map(connection => <BulkPublishPlatformCard key={connection.id} connection={connection}
              summary={summaries.get(connection.id) ?? null} modelTip={modelTips.get(connection.id) ?? null} selected={connectionIds.includes(connection.id)} locked={locked}
              readiness={!readiness.done || readiness.rechecking.has(connection.id) ? null : readiness.byConnection.get(connection.id) ?? null}
              onToggle={() => toggle(connection.id)} onShowGaps={() => showGaps(connection.id)} onMappingsSaved={() => void gapWork.recheckStore(connection.id)} />)}</div>
            : <div className="publish-connections-empty"><strong>Aktif Bağlantı Bulunamadı</strong><p>Yayınlama için önce Entegrasyonlar sayfasından aktif bir bağlantı oluşturun.</p></div>}
          {error && <div className="publish-platform-warning" role="alert"><UiIcon name="alert" /><div><strong>Yayın İşleri Oluşturulamadı</strong><p>{error}</p></div></div>}
          {missingVat > 0 && !result && <div className="bulk-publish-vat" role="note">
            <UiIcon name="alert" />
            <small>{missingVat.toLocaleString('tr-TR')} kaydın ürün kartında KDV oranı yok; mağazanın varsayılan KDV oranı yoksa gönderilmez. Ürünü açıp KDV Oranı seçip kaydedin.</small>
          </div>}
          <div className="publish-selection-footer">
            <div><strong>{result ? `${result.queued} kuyruğa alındı · ${result.skipped} atlandı · ${result.failed.length} gönderilemedi` : selectedCount ? `${selectedCount} platform seçildi` : 'Yayın platformu seçilmedi'}</strong><small>{running ? `${progress.toLocaleString('tr-TR')} / ${(planRef.current?.total ?? productIds.length).toLocaleString('tr-TR')} kayıt işlendi` : resumable ? `${progress.toLocaleString('tr-TR')} / ${(planRef.current?.total ?? productIds.length).toLocaleString('tr-TR')} kayıt gönderildi; kalanları yeniden gönderebilirsiniz.` : result ? (result.failed.length ? 'Gönderilemeyenler ve nedenleri bildirimlerde.' : 'Sonuçlar ürün listesinde güncellenir.') : checking && readiness.done ? 'Yeniden kontrol ediliyor…' : checking ? `Yayın hazırlığı kontrol ediliyor: ${readiness.checked.toLocaleString('tr-TR')} / ${readiness.total.toLocaleString('tr-TR')} ürün kontrol edildi` : partlyHeldBack ? 'Zorunlu eksiği olan ürünler gönderilmez; yalnız hazır olanlar gönderilir.' : selectedCount ? '' : 'Yayınlanacak mağazaları kartların üstünden seçin.'}</small></div>
            {!selectedCount && !result && <span className="publish-selection-warning"><UiIcon name="alert" /> En az bir platform seçin</span>}
            {!result && (checking || selectableIds.length > 0) && <button type="button" className="secondary publish-select-all" disabled={locked || checking} onClick={toggleAll}>{allSelectableSelected ? 'Seçimi Kaldır' : 'Tümünü Seç'}</button>}
            {resumable
              ? <button type="button" disabled={running} onClick={() => void publish(true)}>{running ? 'Kuyruğa Alınıyor…' : 'Kalanları Gönder'}</button>
              : result && !running ? <button type="button" onClick={close}>Kapat</button> : <button type="button" disabled={running || checking || !selectedCount} onClick={() => void publish(false)}>{running ? 'Kuyruğa Alınıyor…' : 'Yayınla'}</button>}
          </div>
          </>}
        </div></div></section></div></div>
        {confirmClose && <DraftLeaveDialog count={gapWork.count} onStay={() => setConfirmClose(false)} onLeave={onClose} />}
      </DialogSurface>
    </div>,
    document.querySelector('main') ?? document.body)
}
