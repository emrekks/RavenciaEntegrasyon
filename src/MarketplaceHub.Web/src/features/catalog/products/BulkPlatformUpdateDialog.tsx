import { useCallback, useEffect, useMemo, useState } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { useConfirmDialog } from '../../../shared/components'
import { useSubmitLock } from '../../../shared/hooks/useSubmitLock'
import { newIdempotencyKey, newSendCorrelationId, sendCorrelationHeader } from '../../../shared/idempotency'
import { followJobOutcomes, groupedOutcomeFeedback, outcomeTarget, type FollowedJob } from '../../../shared/job-outcome'
import { followedOutcomeNotice, isRunningNote, listInCalisanlar } from '../../../shared/job-outcome-notice'
import type { NotificationDetail } from '../../../shared/notifications'
import { PlatformUpdateDialog, isPlatformUpdateSelectable, isPlatformUpdateWritable, type PlatformUpdateTarget } from '../product-editor/PlatformUpdateDialog'
import { platformUpdatePreferencesFrom, platformUpdateStoresFrom, productInformationLabel, type PlatformUpdateField, type PlatformUpdatePreferences } from '../product-editor/platform-update-fields'
import { usePlatformUpdateChoice } from '../product-editor/use-platform-update-choice'
import { usePttAvmManualWrites } from '../use-pttavm-manual-writes'
import { isProductUpdateConnection, productUpdateCapabilities } from '../platform-update-targets'
import type { MarketplaceConnection, Product } from '../shared'
import { bulkPlatformUpdateRequests, bulkUpdateCardsOn, bulkUpdateConfirmation, isOnMarketplace, onMarketplaceCount, picturesGoTo, type BulkUpdateRecord } from './bulk-platform-update'
import { sendBulkUpdates } from './bulk-update-send'
import { useBulkUpdateChecks } from './use-bulk-update-checks'
import { productFamilyKey } from './product-family-key'
import type { BulkScope } from './bulk-actions'
import { bulkPublishPlatformName } from './bulk-publish-status'
import { updateLeftOutLines, updateSkippedVariantLines, type ProductUpdateSkippedVariant } from '../product-publication-submit'
import '../product-editor/product-editor-design-system.css'
import '../product-editor/product-editor-hydration.css'
import './bulk-platform-update.css'
import { queryKeys } from '../../../shared/api/query-keys'

export type BulkPlatformUpdateNotice = { title: string; message: string; kind: 'success' | 'error' | 'info' | 'warning'; details?: NotificationDetail[]; lines?: string[]; persistent?: boolean; record?: boolean; settledJobIds?: string[] }

const shownProducts = 8
const format = (value: number) => value.toLocaleString('tr-TR')

// One row per reason, with the products and stores it stopped (the first few named).
function bulkUpdateFailureDetails(failures: ReadonlyMap<string, string[]>): NotificationDetail[] {
  return [...failures.entries()].map(([reason, items]) => ({ label: reason, value: items.length > 3 ? `${items.slice(0, 3).join(', ')} ve ${items.length - 3} iş daha` : items.join(', '), tone: 'error' as const }))
}

// Product list "Platformlara Güncelle": the editor's "Platformlarda Güncelle" window for the selected products, or for every product
// of the list's filter (scope filter, owner 19 Dec 2026). Their readiness is checked in bulk (use-bulk-update-checks.ts: a draft or a
// card missing a required field is held back) and, where the pick sends pictures, their pictures (a card with a variant without a
// picture of its colour waits on those stores, as the editor's send waits); the window lists them with their state, offers only the
// stores at least one of them is on, and sends nothing until Gönder. Over a filter Gönder asks first, with the count; the jobs go in
// bulk requests (bulk-update-send.ts).
export function BulkPlatformUpdateDialog({ productIds, cardCount, scope = 'selection', connections, products, onClose, onDone }: {
  productIds: string[]
  cardCount: number
  scope?: BulkScope
  connections: MarketplaceConnection[]
  products: Product[]
  onClose: () => void
  onDone: (notice: BulkPlatformUpdateNotice) => void
}) {
  const client = useQueryClient()
  const [confirm, confirmDialog] = useConfirmDialog()
  // The editor's saved Hızlı Güncelle choice (server, per tenant) is where the window starts; a change here is not saved.
  const choice = usePlatformUpdateChoice()
  const [editedPreferences, setEditedPreferences] = useState<PlatformUpdatePreferences | null>(null)
  const preferences = editedPreferences ?? platformUpdatePreferencesFrom(choice.record)
  const [submitting, setSubmitting] = useState(false)
  const sendLock = useSubmitLock()
  const [progress, setProgress] = useState<{ done: number; total: number } | null>(null)
  const listRecords = useMemo(() => new Map(products.map(product => [product.id, product])), [products])
  const modelOf = useCallback((id: string) => productFamilyKey(listRecords.get(id), id), [listRecords])
  // Products as the list counts them: models (a model's colour cards are one row).
  const modelCount = (list: ReadonlyArray<{ id: string }>) => new Set(list.map(record => modelOf(record.id))).size
  const [picturesWanted, setPicturesWanted] = useState<readonly string[]>([])
  const checks = useBulkUpdateChecks(productIds, modelOf, picturesWanted)

  // The list's record holds the title and the marketplace standing; the readiness check the status and the required gaps.
  const records = useMemo(() => productIds.map(id => {
    const listed = listRecords.get(id)
    const card = checks.cards.get(id)
    const read = card && card !== 'failed' ? card : null
    return {
      id,
      title: listed?.title ?? 'Ürün kartı',
      modelCode: listed?.modelCode ?? null,
      status: read?.status ?? listed?.status ?? '',
      platformStatuses: listed?.platformStatuses ?? null,
      gaps: read?.gaps ?? [],
      read: Boolean(card),
      failed: card === 'failed'
    }
  }), [checks.cards, listRecords, productIds])
  const checking = records.some(record => !record.read)

  const updateConnections = useMemo(() => connections.filter(isProductUpdateConnection), [connections])
  const manualWrites = usePttAvmManualWrites(updateConnections)
  const targets: PlatformUpdateTarget[] = useMemo(() => updateConnections.map(connection => {
    const count = onMarketplaceCount(records, connection)
    return {
      connection,
      capabilities: productUpdateCapabilities(connection.platformCode),
      blockReason: count ? undefined : `${scope === 'filter' ? 'Filtredeki' : 'Seçili'} ürünlerin hiçbiri bu mağazada yayında değil`,
      detail: count ? `${format(count)}/${format(records.length)} renk kartı bu mağazada yayında` : undefined,
      manualWritesEnabled: manualWrites.get(connection.id)
    }
  }), [manualWrites, records, scope, updateConnections])
  const selectableIds = targets.filter(isPlatformUpdateSelectable).map(target => target.connection.id)
  const writableIds = targets.filter(isPlatformUpdateWritable).map(target => target.connection.id)
  // The stores picked last in the update window, as the editor starts it; the first time, every store the products are
  // on whose writes are open. A store with its write switch closed can be picked, but Gönder waits for it.
  const [editedConnectionIds, setConnectionIds] = useState<string[] | null>(null)
  const connectionIds = editedConnectionIds ?? platformUpdateStoresFrom(choice.record, selectableIds, writableIds)
  // A store whose products turn out not to be there (the read came back) leaves the pick.
  const pickedIds = connectionIds.filter(id => selectableIds.includes(id))

  // Held back: a draft, an empty required field or a product that could not be read.
  const heldBack = records.filter(record => record.failed || record.gaps.length > 0 || record.status.trim().toUpperCase() === 'DRAFT')
  const sendable = records.filter(record => !heldBack.includes(record) && updateConnections.some(connection => isOnMarketplace(record, connection)))
  // The picked stores a card is on whose update the pick sends its pictures to; there a card with a variant without a picture of
  // its colour waits (the editor's rule), elsewhere it goes. 0: its pictures are all there.
  const pickedConnections = updateConnections.filter(connection => pickedIds.includes(connection.id))
  const pictureStores = (record: BulkUpdateRecord, fields: readonly PlatformUpdateField[]) => pickedConnections.filter(connection => isOnMarketplace(record, connection) && picturesGoTo(record, connection, fields))
  const wanted = checking ? [] : sendable.filter(record => pictureStores(record, preferences.fields).length > 0).map(record => record.id)
  const wantedKey = wanted.join(',')
  useEffect(() => { if (wantedKey) setPicturesWanted(current => { const added = wantedKey.split(',').filter(id => !current.includes(id)); return added.length ? [...current, ...added] : current }) }, [wantedKey])
  const pictureGap = (id: string) => checks.pictures.get(id)
  const waitsForPictures = (record: BulkUpdateRecord, connection: Pick<MarketplaceConnection, 'id' | 'platformCode' | 'displayName'>, fields: readonly PlatformUpdateField[]) =>
    picturesGoTo(record, connection, fields) && pictureGap(record.id) !== 0
  const picturesChecking = wanted.filter(id => !checks.pictures.has(id)).length
  const pictureHeld = sendable.filter(record => pictureStores(record, preferences.fields).length > 0 && pictureGap(record.id) !== undefined && pictureGap(record.id) !== 0)
  const sendBlocked = progress
    ? `${format(progress.done)} / ${format(progress.total)} iş kuyruğa alındı`
    : checking ? `Renk kartları kontrol ediliyor: ${format(records.filter(record => record.read).length)} / ${format(records.length)}`
      : picturesChecking ? `Görseller kontrol ediliyor: ${format(wanted.length - picturesChecking)} / ${format(wanted.length)} renk kartı`
        : !sendable.length ? 'Gönderilebilecek ürün yok: zorunlu eksikleri ürün sayfasında tamamlayın.' : ''

  const close = () => { if (!submitting) onClose() }

  async function send(fields: PlatformUpdateField[]) {
    if (checking || picturesChecking || submitting) return
    const ready: BulkUpdateRecord[] = sendable.map(record => ({ id: record.id, title: record.title, status: record.status, platformStatuses: record.platformStatuses, gaps: record.gaps }))
    const requests = bulkPlatformUpdateRequests(ready, updateConnections, pickedIds, fields, () => newIdempotencyKey('bulk-update-group'), (record, connection) => waitsForPictures(record, connection, fields))
    const waiting = ready.filter(record => pictureStores(record, fields).some(connection => waitsForPictures(record, connection, fields)))
    const titleOf = (productId: string) => records.find(record => record.id === productId)?.title ?? 'Ürün kartı'
    if (!requests.length) {
      onDone({ title: 'Gönderilecek Güncelleme Yok', message: waiting.length ? 'Seçilen ürünlerin görselleri eşlenmemiş; görselleri eşleyip yeniden gönderin.' : 'Seçilen mağazalara gidecek bir güncelleme yok.', kind: 'warning' })
      return
    }
    const models = (ids: readonly string[]) => modelCount(ids.map(id => ({ id })))
    if (scope === 'filter') {
      const codes = [...new Map(waiting.map(record => [modelOf(record.id), records.find(item => item.id === record.id)?.modelCode || record.title])).values()]
      const stores = new Set(requests.map(request => request.connectionId)).size
      const question = bulkUpdateConfirmation({ products: models(requests.map(request => request.productId)), stores, pictureCodes: codes, heldBack: models(heldBack.map(record => record.id)) })
      if (!await confirm({ title: question.title, confirmLabel: question.confirmLabel, message: <>{question.lines.map(line => <p key={line}>{line}</p>)}</> })) return
    }
    // One send per press: a second click before `submitting` is drawn queued every job again under new keys (write-flow review,
    // 20 Dec 2026; the server's dedup caught the jobs, the window still told two starts). The lock and the busy state go
    // when the send ends, failed or not.
    const outcomes = await sendLock.run(async () => {
      setSubmitting(true)
      setProgress({ done: 0, total: requests.length })
      try {
        // One id for this send: İşlem Takibi lists a model's cards of it as one row.
        return await sendBulkUpdates(requests, sendCorrelationHeader(newSendCorrelationId()), (done, total) => setProgress({ done, total }))
      } finally {
        setSubmitting(false)
        setProgress(null)
      }
    })
    if (!outcomes) return
    const followed: FollowedJob[] = []
    const failures = new Map<string, string[]>()
    // The variants the server left out of a card's update (a Hepsiburada size not on Hepsiburada yet), by store.
    const skipped = new Map<string, ProductUpdateSkippedVariant[]>()
    // The optional values an update went without (never sent there), by store: a warning beside the queued jobs.
    const leftOut = new Map<string, string[]>()
    // The fields that stayed behind for an empty required attribute, by store: the reason, with how many colour cards it held.
    const held = new Map<string, number>()
    const platformOf = (connectionId: string) => bulkPublishPlatformName(updateConnections.find(connection => connection.id === connectionId)?.platformCode ?? '')
    for (const outcome of outcomes) {
      const { request } = outcome
      if (!outcome.ok) { failures.set(outcome.message, [...(failures.get(outcome.message) ?? []), `${titleOf(request.productId)}, ${platformOf(request.connectionId)}`]); continue }
      const platformName = platformOf(request.connectionId)
      if (outcome.skippedVariants.length) skipped.set(platformName, [...(skipped.get(platformName) ?? []), ...outcome.skippedVariants])
      if (outcome.leftOutValues.length) leftOut.set(platformName, [...(leftOut.get(platformName) ?? []), ...outcome.leftOutValues])
      const heldFields = outcome.held?.fields ?? []
      if (outcome.held) held.set(`${platformName}: ${outcome.held.message}`, (held.get(`${platformName}: ${outcome.held.message}`) ?? 0) + 1)
      const what = request.kind === 'product' ? productInformationLabel(request.fields.filter(field => !heldFields.includes(field))) : request.price && request.stock ? 'fiyat-stok' : request.price ? 'fiyat' : 'stok'
      if (outcome.jobId) followed.push({ jobId: outcome.jobId, platformName, what, label: titleOf(request.productId), update: true })
    }
    await Promise.all([client.invalidateQueries({ queryKey: queryKeys.products() }), client.invalidateQueries({ queryKey: queryKeys.publicationStatus() })])
    const failedCount = [...failures.values()].reduce((sum, items) => sum + items.length, 0)
    const queuedCount = requests.length - failedCount
    // The models and stores the queued jobs are for: a held back card, a waiting picture and a refused job are not among them.
    const queued = outcomes.filter(outcome => outcome.ok).map(outcome => outcome.request)
    const lines = [
      `${format(queuedCount)} güncelleme işi kuyruğa alındı${queued.length ? ` (${format(models(queued.map(request => request.productId)))} model, ${format(new Set(queued.map(request => request.connectionId)).size)} mağaza)` : ''}.`,
      ...(heldBack.length ? [`${format(heldBack.length)} renk kartı zorunlu eksik ya da taslak olduğu için gönderilmedi.`] : []),
      ...(waiting.length ? [`${format(waiting.length)} renk kartının görseli eşlenmemiş; görsel giden mağazalara gönderilmedi.`] : []),
      ...(failedCount ? [`${format(failedCount)} iş oluşturulamadı; nedenleri bildirimlerde.`] : []),
      ...[...skipped].flatMap(([platformName, items]) => updateSkippedVariantLines(platformName, items)),
      ...[...leftOut].flatMap(([platformName, values]) => updateLeftOutLines(platformName, values)),
      ...[...held].map(([message, cards]) => `${message} (${format(cards)} renk kartı)`)
    ]
    onDone({
      title: !failedCount ? 'Toplu Güncelleme Başladı' : queuedCount ? 'Toplu Güncelleme Kısmen Başladı' : 'Toplu Güncelleme Gönderilemedi',
      message: lines.join(' '),
      lines,
      kind: failedCount ? 'error' : skipped.size || leftOut.size || held.size || waiting.length ? 'warning' : 'info',
      persistent: failedCount > 0 || skipped.size > 0 || leftOut.size > 0 || held.size > 0 || waiting.length > 0,
      details: failedCount ? bulkUpdateFailureDetails(failures) : undefined
    })
    onClose()
    if (followed.length) {
      const target = outcomeTarget(followed)
      // Çalışanlar lists them while they run (an automatic price/stock job a send got back too): no "still running" note.
      listInCalisanlar(followed)
      void followJobOutcomes(followed, target, (outcome, interim) => { if (!isRunningNote(outcome, interim)) onDone(followedOutcomeNotice(outcome, interim, followed)) }, {
        summarize: outcomes => groupedOutcomeFeedback(followed, outcomes, target),
        pollMs: 5_000
      })
    }
  }


  const stateOf = (record: typeof records[number]) => {
    if (!record.read) return { text: 'Kontrol ediliyor', tone: 'neutral' }
    if (record.failed) return { text: 'Ürün okunamadı, gönderilmez', tone: 'danger' }
    if (record.status.trim().toUpperCase() === 'DRAFT') return { text: 'Taslak, gönderilmez', tone: 'danger' }
    if (record.gaps.length) return { text: `Zorunlu eksik: ${record.gaps.join(', ')}`, tone: 'danger' }
    if (pictureStores(record, preferences.fields).length) {
      const gap = pictureGap(record.id)
      if (gap === undefined) return { text: 'Görseller kontrol ediliyor', tone: 'neutral' }
      if (gap === 'failed') return { text: 'Görseller okunamadı, gönderilmez', tone: 'danger' }
      if (gap > 0) return { text: `Görseli eşlenmemiş: ${format(gap)} varyant`, tone: 'danger' }
    }
    const stores = updateConnections.filter(connection => isOnMarketplace(record, connection)).length
    return stores ? { text: `Hazır, ${format(stores)} Mağazada Yayında`, tone: 'success' } : { text: 'Hiçbir mağazada yayında değil', tone: 'neutral' }
  }

  // The ones that do not go come first, so a long list shows them.
  const rank = (record: typeof records[number]) => stateOf(record).tone === 'danger' ? 0 : 1
  const shownRecords = [...records].sort((left, right) => rank(left) - rank(right)).slice(0, shownProducts)
  // Opened from one row's menu: the same window, worded for one product (its name and model code on one line).
  const single = productIds.length === 1 && cardCount === 1 && records.length === 1
  const only = single ? records[0] : undefined
  const onlyState = only ? stateOf(only) : undefined

  const retry = checks.failed > 0 && !submitting && <button type="button" className="secondary bulk-platform-update-retry" onClick={checks.retry}>Yeniden Dene</button>
  return <><PlatformUpdateDialog
    eyebrow={single ? '' : 'Toplu İşlem'}
    targets={targets}
    selectedIds={pickedIds}
    onSelectedIdsChange={setConnectionIds}
    fields={preferences.fields}
    onFieldsChange={fields => setEditedPreferences({ ...preferences, fields })}
    openGroups={preferences.openGroups}
    onOpenGroupsChange={openGroups => setEditedPreferences({ ...preferences, openGroups })}
    submitting={submitting}
    sendBlocked={sendBlocked}
    fromList
    previewCards={checking ? undefined : connection => bulkUpdateCardsOn(sendable, connection).filter(record => !waitsForPictures(record, connection, preferences.fields)).map(record => record.id)}
    onClose={close}
    onSend={fields => void send(fields)}>
    {only && onlyState ? <section className="platform-update-section bulk-platform-update-products" aria-label="Güncellenecek ürün">
      <ul>
        <li>
          <span><strong title={only.title}>{only.title}</strong>{only.modelCode && <small>{only.modelCode}</small>}</span>
          <span className={`publish-platform-status status-${onlyState.tone}`}><i aria-hidden="true" />{onlyState.text}</span>
          {retry}
        </li>
      </ul>
    </section> : <section className="platform-update-section bulk-platform-update-products" aria-labelledby="bulk-platform-update-products-title">
      <header className="platform-update-section-head">
        <div>
          <h3 id="bulk-platform-update-products-title">{scope === 'filter' ? 'Filtredeki Ürünler' : 'Seçili Ürünler'}</h3>
          <small>{checking ? `${format(modelCount(records.filter(record => record.read)))} / ${format(modelCount(records))} model kontrol edildi` : [`${format(modelCount(sendable.filter(record => !pictureHeld.includes(record))))} model hazır`,
            pictureHeld.length ? `${format(modelCount(pictureHeld))} görseli eşlenmemiş` : '', heldBack.length ? `${format(modelCount(heldBack))} gönderilmez` : ''].filter(Boolean).join(', ')}</small>
        </div>
        {retry}
      </header>
      <ul aria-label="Güncellenecek ürünler">
        {shownRecords.map(record => {
          const state = stateOf(record)
          return <li key={
            record.id
          }>
            <span><strong title={record.title}>{record.title}</strong>{record.modelCode && <small>{record.modelCode}</small>}</span>
            <span className={`publish-platform-status status-${state.tone}`}><i aria-hidden="true" />{state.text}</span>
          </li>
        })}
      </ul>
      {records.length > shownProducts && <small className="bulk-platform-update-more">ve {format(records.length - shownProducts)} renk kartı daha</small>}
    </section>}
  </PlatformUpdateDialog>{confirmDialog}</>
}
