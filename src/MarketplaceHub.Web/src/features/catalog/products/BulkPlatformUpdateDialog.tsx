import type { ApiAnswer } from '../../../shared/api/api-answer'
import { useEffect, useMemo, useState } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { hubApi } from '../../../shared/api'
import { newIdempotencyKey, newSendCorrelationId, sendCorrelationHeader } from '../../../shared/idempotency'
import { followJobOutcomes, groupedOutcomeFeedback, outcomeTarget, type FollowedJob } from '../../../shared/job-outcome'
import { followedOutcomeNotice } from '../../../shared/job-outcome-notice'
import type { NotificationDetail } from '../../../shared/notifications'
import { PlatformUpdateDialog, isPlatformUpdateSelectable, isPlatformUpdateWritable, type PlatformUpdateTarget } from '../product-editor/PlatformUpdateDialog'
import { platformUpdatePreferencesFrom, platformUpdateStoresFrom, productInformationLabel, type PlatformUpdateField, type PlatformUpdatePreferences } from '../product-editor/platform-update-fields'
import { usePlatformUpdateChoice } from '../product-editor/use-platform-update-choice'
import { usePttAvmManualWrites } from '../use-pttavm-manual-writes'
import { mapWithConcurrency } from '../product-editor/product-media-save'
import { isProductUpdateConnection, productUpdateCapabilities } from '../platform-update-targets'
import type { MarketplaceConnection, Product } from '../shared'
import { bulkPlatformUpdateRequests, bulkUpdateCardsOn, isOnMarketplace, onMarketplaceCount, productRequiredGaps, requiredGapText, type BulkUpdateRecord, type BulkUpdateRequest } from './bulk-platform-update'
import { bulkPublishPlatformName } from './bulk-publish-status'
import { updateLeftOutLines, updateSkippedVariantLines, type ProductUpdateSkippedVariant } from '../product-publication-submit'
import '../product-editor/product-editor-design-system.css'
import '../product-editor/product-editor-hydration.css'
import './bulk-platform-update.css'
import { queryKeys } from '../../../shared/api/query-keys'
import { rememberStartedSends } from '../../../shared/started-sends'

export type BulkPlatformUpdateNotice = { title: string; message: string; kind: 'success' | 'error' | 'info' | 'warning'; details?: NotificationDetail[]; lines?: string[]; persistent?: boolean; record?: boolean }

const checkConcurrency = 6
const sendConcurrency = 4
const shownProducts = 8

// One row per reason, with the products and stores it stopped (the first few named).
function bulkUpdateFailureDetails(failures: ReadonlyMap<string, string[]>): NotificationDetail[] {
  return [...failures.entries()].map(([reason, items]) => ({ label: reason, value: items.length > 3 ? `${items.slice(0, 3).join(', ')} ve ${items.length - 3} iş daha` : items.join(', '), tone: 'error' as const }))
}

type Checked = { product: Product | null; failed: boolean }

// Product list "Platformlara Güncelle": the editor's "Platformlarda Güncelle" window for the selected products. Each
// product is read once (its required fields, as the editor checks them before Hızlı Güncelle); the window lists them
// with their state, offers only the stores at least one of them is on, and sends nothing until Gönder.
export function BulkPlatformUpdateDialog({ productIds, cardCount, connections, products, onClose, onDone }: {
  productIds: string[]
  cardCount: number
  connections: MarketplaceConnection[]
  products: Product[]
  onClose: () => void
  onDone: (notice: BulkPlatformUpdateNotice) => void
}) {
  const client = useQueryClient()
  const [checked, setChecked] = useState<Map<string, Checked>>(new Map())
  // The editor's saved Hızlı Güncelle choice (server, per tenant) is where the window starts; a change here is not saved.
  const choice = usePlatformUpdateChoice()
  const [editedPreferences, setEditedPreferences] = useState<PlatformUpdatePreferences | null>(null)
  const preferences = editedPreferences ?? platformUpdatePreferencesFrom(choice.record)
  const [submitting, setSubmitting] = useState(false)
  const listRecords = useMemo(() => new Map(products.map(product => [product.id, product])), [products])

  useEffect(() => {
    let cancelled = false
    void mapWithConcurrency(productIds, checkConcurrency, async id => {
      let result: Checked
      try {
        result = { product: await client.query({ queryKey: queryKeys.product(id), queryFn: ({ signal }) => hubApi<ApiAnswer<'getProductsById'>>(`/products/${id}`, { signal }), staleTime: 15_000, retry: false }), failed: false }
      } catch {
        result = { product: null, failed: true }
      }
      if (!cancelled) setChecked(current => new Map(current).set(id, result))
    })
    return () => { cancelled = true }
  }, [client, productIds])

  // The list's record holds the marketplace standing; the product read holds the fields (and the standing when the list
  // does not hold the record).
  const records = useMemo(() => productIds.map(id => {
    const listed = listRecords.get(id)
    const read = checked.get(id)
    const product = read?.product ?? null
    return {
      id,
      title: product?.title ?? listed?.title ?? 'Ürün kartı',
      modelCode: product?.modelCode ?? listed?.modelCode ?? null,
      status: product?.status ?? listed?.status ?? '',
      platformStatuses: listed?.platformStatuses ?? product?.platformStatuses ?? null,
      gaps: product ? productRequiredGaps(product) : [],
      read: Boolean(read),
      failed: Boolean(read?.failed)
    }
  }), [checked, listRecords, productIds])
  const checking = records.some(record => !record.read)

  const updateConnections = useMemo(() => connections.filter(isProductUpdateConnection), [connections])
  const manualWrites = usePttAvmManualWrites(updateConnections)
  const targets: PlatformUpdateTarget[] = useMemo(() => updateConnections.map(connection => {
    const count = onMarketplaceCount(records, connection)
    return {
      connection,
      capabilities: productUpdateCapabilities(connection.platformCode),
      blockReason: count ? undefined : 'Seçili ürünlerin hiçbiri bu mağazada yayında değil',
      detail: count ? `${count.toLocaleString('tr-TR')}/${records.length.toLocaleString('tr-TR')} ürün bu mağazada yayında` : undefined,
      manualWritesEnabled: manualWrites.get(connection.id)
    }
  }), [manualWrites, records, updateConnections])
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
  const sendBlocked = checking
    ? `Ürünler kontrol ediliyor: ${records.filter(record => record.read).length.toLocaleString('tr-TR')} / ${records.length.toLocaleString('tr-TR')}`
    : !sendable.length ? 'Gönderilebilecek ürün yok: zorunlu eksikleri ürün sayfasında tamamlayın.' : ''

  const close = () => { if (!submitting) onClose() }

  async function send(fields: PlatformUpdateField[]) {
    if (checking || submitting) return
    const ready: BulkUpdateRecord[] = sendable.map(record => ({ id: record.id, title: record.title, status: record.status, platformStatuses: record.platformStatuses, gaps: record.gaps }))
    const requests = bulkPlatformUpdateRequests(ready, updateConnections, pickedIds, fields, () => newIdempotencyKey('bulk-update-group'))
    if (!requests.length) return
    setSubmitting(true)
    // One id for this send: İşlem Takibi lists a model's cards of it as one row.
    const sendHeaders = sendCorrelationHeader(newSendCorrelationId())
    const followed: FollowedJob[] = []
    const failures = new Map<string, string[]>()
    // The variants the server left out of a card's update (a Hepsiburada size not on Hepsiburada yet), by store.
    const skipped = new Map<string, ProductUpdateSkippedVariant[]>()
    // The optional values an update went without (never sent there), by store: a warning beside the queued jobs.
    const leftOut = new Map<string, string[]>()
    const platformOf = (connectionId: string) => bulkPublishPlatformName(updateConnections.find(connection => connection.id === connectionId)?.platformCode ?? '')
    const titleOf = (productId: string) => records.find(record => record.id === productId)?.title ?? 'Ürün kartı'
    await mapWithConcurrency(requests, sendConcurrency, async (request: BulkUpdateRequest) => {
      try {
        let accepted: { jobId?: string | null } | null | undefined
        if (request.kind === 'product') {
          const answer = await hubApi<ApiAnswer<'postProductsByIdUpdateJobs'>>(
            `/products/${request.productId}/update-jobs`,
            { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey(), ...sendHeaders }, body: JSON.stringify({ connectionId: request.connectionId, fields: request.fields, sendGroupId: request.sendGroupId }) }
          )
          if (answer?.skippedVariants?.length) {
            const platformName = platformOf(request.connectionId)
            skipped.set(platformName, [...(skipped.get(platformName) ?? []), ...answer.skippedVariants])
          }
          if (answer?.leftOutValues?.length) {
            const platformName = platformOf(request.connectionId)
            leftOut.set(platformName, [...(leftOut.get(platformName) ?? []), ...answer.leftOutValues])
          }
          accepted = answer
        } else accepted = await hubApi<ApiAnswer<'postProductsByProductIdConnectionsByConnectionIdPriceInventorySyncJobs'>>(
          `/products/${request.productId}/connections/${request.connectionId}/price-inventory-sync-jobs`,
          { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, body: JSON.stringify({ price: request.price, stock: request.stock }) }
        )
        const what = request.kind === 'product' ? productInformationLabel(request.fields) : request.price && request.stock ? 'fiyat-stok' : request.price ? 'fiyat' : 'stok'
        // A price/stock answer may be an automatic job that already waited with these values: Çalışanlar lists it here too.
        if (accepted?.jobId && request.kind !== 'product') rememberStartedSends([accepted.jobId])
        if (accepted?.jobId) followed.push({ jobId: accepted.jobId, platformName: platformOf(request.connectionId), what, label: titleOf(request.productId), update: true })
      } catch (reason) {
        const message = reason instanceof Error ? reason.message : 'Güncelleme işi oluşturulamadı.'
        failures.set(message, [...(failures.get(message) ?? []), `${titleOf(request.productId)} · ${platformOf(request.connectionId)}`])
      }
    })
    setSubmitting(false)
    await Promise.all([client.invalidateQueries({ queryKey: queryKeys.products() }), client.invalidateQueries({ queryKey: queryKeys.publicationStatus() })])
    const failedCount = [...failures.values()].reduce((sum, items) => sum + items.length, 0)
    const queuedCount = requests.length - failedCount
    const lines = [
      `${queuedCount.toLocaleString('tr-TR')} güncelleme işi kuyruğa alındı (${ready.length.toLocaleString('tr-TR')} ürün, ${pickedIds.length.toLocaleString('tr-TR')} mağaza).`,
      ...(heldBack.length ? [`${heldBack.length.toLocaleString('tr-TR')} ürün zorunlu eksik ya da taslak olduğu için gönderilmedi.`] : []),
      ...(failedCount ? [`${failedCount.toLocaleString('tr-TR')} iş oluşturulamadı; nedenleri bildirimlerde.`] : []),
      ...[...skipped].flatMap(([platformName, items]) => updateSkippedVariantLines(platformName, items)),
      ...[...leftOut].flatMap(([platformName, values]) => updateLeftOutLines(platformName, values))
    ]
    onDone({
      title: !failedCount ? 'Toplu Güncelleme Başladı' : queuedCount ? 'Toplu Güncelleme Kısmen Başladı' : 'Toplu Güncelleme Gönderilemedi',
      message: lines.join(' '),
      lines,
      kind: failedCount ? 'error' : skipped.size || leftOut.size ? 'warning' : 'info',
      persistent: failedCount > 0 || skipped.size > 0 || leftOut.size > 0,
      details: failedCount ? bulkUpdateFailureDetails(failures) : undefined
    })
    onClose()
    if (followed.length) {
      const target = outcomeTarget(followed)
      void followJobOutcomes(followed, target, (outcome, interim) => onDone(followedOutcomeNotice(outcome, interim)), {
        summarize: outcomes => groupedOutcomeFeedback(followed, outcomes, target),
        pollMs: 5_000
      })
    }
  }


  const format = (value: number) => value.toLocaleString('tr-TR')
  const stateOf = (record: typeof records[number]) => {
    if (!record.read) return { text: 'Kontrol ediliyor', tone: 'neutral' }
    if (record.failed) return { text: 'Ürün okunamadı · gönderilmez', tone: 'danger' }
    if (record.status.trim().toUpperCase() === 'DRAFT') return { text: 'Taslak · gönderilmez', tone: 'danger' }
    if (record.gaps.length) return { text: `Zorunlu eksik: ${requiredGapText(record.gaps)}`, tone: 'danger' }
    const stores = updateConnections.filter(connection => isOnMarketplace(record, connection)).length
    return stores ? { text: `Hazır · ${format(stores)} mağazada yayında`, tone: 'success' } : { text: 'Hiçbir mağazada yayında değil', tone: 'neutral' }
  }

  // Opened from one row's menu: the same window, worded for one product (its name and model code on one line).
  const single = productIds.length === 1 && cardCount === 1 && records.length === 1
  const only = single ? records[0] : undefined
  const onlyState = only ? stateOf(only) : undefined

  return <PlatformUpdateDialog
    eyebrow={single ? 'Ürün' : 'Toplu İşlem'}
    intro={single ? 'Ürün yalnız yayında olduğu mağazalarda güncellenir.' : `Seçili ${format(cardCount)} ürün kartı (${format(productIds.length)} katalog kaydı) yalnız yayında olduğu mağazalarda güncellenir.`}
    targets={targets}
    selectedIds={pickedIds}
    onSelectedIdsChange={setConnectionIds}
    fields={preferences.fields}
    onFieldsChange={fields => setEditedPreferences({ ...preferences, fields })}
    openGroups={preferences.openGroups}
    onOpenGroupsChange={openGroups => setEditedPreferences({ ...preferences, openGroups })}
    submitting={submitting}
    sendBlocked={sendBlocked}
    previewCards={checking ? undefined : connection => bulkUpdateCardsOn(sendable, connection).map(record => record.id)}
    onClose={close}
    onSend={fields => void send(fields)}>
    {only && onlyState ? <section className="platform-update-section bulk-platform-update-products" aria-label="Güncellenecek ürün">
      <ul>
        <li>
          <span><strong title={only.title}>{only.title}</strong>{only.modelCode && <small>{only.modelCode}</small>}</span>
          <span className={`publish-platform-status status-${onlyState.tone}`}><i aria-hidden="true" />{onlyState.text}</span>
        </li>
      </ul>
    </section> : <section className="platform-update-section bulk-platform-update-products" aria-labelledby="bulk-platform-update-products-title">
      <header className="platform-update-section-head">
        <div>
          <h3 id="bulk-platform-update-products-title">Seçili Ürünler</h3>
          <small>{checking ? `${format(records.filter(record => record.read).length)} / ${format(records.length)} ürün kontrol edildi` : `${format(sendable.length)} hazır${heldBack.length ? ` · ${format(heldBack.length)} gönderilmez` : ''}`}</small>
        </div>
      </header>
      <ul aria-label="Güncellenecek ürünler">
        {records.slice(0, shownProducts).map(record => {
          const state = stateOf(record)
          return <li key={
            record.id
          }>
            <span><strong title={record.title}>{record.title}</strong>{record.modelCode && <small>{record.modelCode}</small>}</span>
            <span className={`publish-platform-status status-${state.tone}`}><i aria-hidden="true" />{state.text}</span>
          </li>
        })}
      </ul>
      {records.length > shownProducts && <small className="bulk-platform-update-more">ve {format(records.length - shownProducts)} ürün daha</small>}
    </section>}
  </PlatformUpdateDialog>
}
