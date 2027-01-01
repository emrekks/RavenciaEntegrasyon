// Ürünler › seçim çubuğu › Durum › "Satış Durumunu Güncelle", and a row's İşlemler › "Satış Durumunu
// Güncelle…" (close left out: both directions are offered with their counts, none is chosen for the owner): which
// marketplaces, and what the request would do there (POST /products/sale-status/preview): how many of the selected models change,
// are there already, are not linked, and how many colour cards come along. Nothing is sent before its own button; each store gets
// its own job.
import { useRef, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { newIdempotencyKey } from '../../../shared/idempotency'
import { queryKeys } from '../../../shared/api/query-keys'
import { saleStatusPlatformNames } from '../../../shared/platform-names'
import { RrError, RrIcon, RrLoading, RrLogo, RrModal } from '../../../shared/ui/rr-components'
import { readSalePreview, requestSale, type QueuedSale } from './sale-api'
import { saleChanges, saleRow, saleRowUnchosen, saleSendLabel } from './sale-flow-text'
import type { SaleStore } from './sale-request'
import type { BulkScope } from './bulk-actions'
import './sale-status.css'
import { messageOf } from '../../../shared/message-of'

// scope: over a filter (the list head's Toplu İşlemler) the line under the title says so.
type Props = { productIds: string[]; close?: boolean; platformCode?: string; scope?: BulkScope; onClose: () => void; onQueued: (queued: QueuedSale[], close: boolean) => void }

export function SaleStatusDialog({ productIds, close: asked, platformCode, scope = 'selection', onClose, onQueued }: Props) {
  const windowId = useRef(newIdempotencyKey())
  // The stores the owner ticked off (from the selection bar every store that would change starts ticked) or, asked from a row
  // where nothing is chosen for him, the ones he ticked on.
  const [toggled, setToggled] = useState<ReadonlySet<string>>(() => new Set())
  const [sending, setSending] = useState(false)
  const [failures, setFailures] = useState<Record<string, string>>({})
  const queued = useRef<QueuedSale[]>([])
  const preview = useQuery({
    queryKey: queryKeys.productSaleStatusPreview([...productIds].sort().join(',')),
    queryFn: ({ signal }) => readSalePreview(productIds, signal),
    staleTime: 0, gcTime: 0, retry: false
  })
  const stores = (preview.data?.connections ?? []).filter(store => !platformCode || store.platformCode === platformCode)
  const [picked, setPicked] = useState<boolean>()
  // Asked from a row, nothing is chosen for the owner: the direction is his pick, and until then nothing can be sent.
  const direction = asked ?? picked
  const close = direction ?? false
  const choosing = asked === undefined
  // From a mark's card the marketplace is already chosen: its store starts ticked as soon as a direction is picked.
  const preset = choosing && Boolean(platformCode)
  const ticked = (id: string) => choosing && !preset ? toggled.has(id) : !toggled.has(id)
  const open = (store: SaleStore) => direction !== undefined && saleChanges(store, close) > 0 && !queued.current.some(item => item.store.connectionId === store.connectionId)
  // The stores a direction would change something on; the models stand on each store's row (one model is on several stores).
  const changing = (closing: boolean) => stores.filter(store => saleChanges(store, closing) > 0).length
  const chosen = stores.filter(store => open(store) && ticked(store.connectionId))
  const toggle = (id: string) => setToggled(previous => { const next = new Set(previous); if (next.has(id)) next.delete(id); else next.add(id); return next })

  // Each store is its own request: one that is refused stays in the window with its reason, the others go on.
  async function send() {
    if (sending || !chosen.length) return
    setSending(true)
    setPicked(close)
    const refused: Record<string, string> = {}
    for (const store of chosen) {
      try {
        const job = await requestSale(productIds, store, close, windowId.current)
        queued.current.push({ jobId: job.jobId, store, label: `${saleChanges(store, close).toLocaleString('tr-TR')} model` })
      } catch (error) {
        refused[store.connectionId] = messageOf(error, 'İstek gönderilemedi.')
      }
    }
    setSending(false)
    setFailures(refused)
    if (!Object.keys(refused).length) onQueued(queued.current, close)
    // What was refused is counted again: the next press confirms what the store says now.
    else void preview.refetch()
  }
  const leave = () => queued.current.length ? onQueued(queued.current, close) : onClose()
  // Another direction is another question: the stores ticked for the first one are not taken over.
  const pick = (closing: boolean) => { if (closing !== picked) setToggled(new Set()); setPicked(closing); setFailures({}) }

  const title = direction === undefined ? 'Satış Durumunu Güncelle' : `Pazaryerinde Satışa ${close ? 'Kapat' : 'Aç'}`
  const modelCount = preview.data?.modelCount.toLocaleString('tr-TR')
  const desc = scope === 'filter' ? (modelCount ? `Filtredeki ${modelCount} model` : 'Filtredeki modeller okunuyor…') : modelCount ? `${modelCount} model seçili` : 'Seçili modeller okunuyor…'
  return <RrModal crumb="Ürünler" title={title} desc={desc} size="md" modalClass="rr-sale-modal" locked={sending} onClose={leave} foot={<>
    <span className="rr-note" role="status">{Object.keys(failures).length ? 'Gönderilemeyen mağazanın nedeni satırında yazıyor.' : 'Sonucu bildirimlerde görürsünüz.'}</span>
    <button type="button" className="rr-btn" onClick={leave} disabled={sending}>Vazgeç</button>
    <button data-write type="button" className={`rr-btn ${direction ? 'rr-danger' : 'rr-primary'}`} onClick={() => void send()} disabled={sending || !chosen.length}>
      {sending ? 'Gönderiliyor…' : direction === undefined ? 'İşlem Seçin' : choosing && !chosen.length ? 'Mağaza Seçin' : saleSendLabel(chosen, close)}</button>
  </>}>
    {preview.isLoading ? <RrLoading text="Pazaryerlerindeki durum okunuyor…" /> : preview.isError ? <RrError error={preview.error} onRetry={() => void preview.refetch()} /> : <>
      {choosing && <div className="rr-seg" role="radiogroup" aria-label="Yapılacak işlem">
        {[false, true].map(closing => <button key={String(closing)} type="button" role="radio" aria-checked={direction === closing} className={direction === closing ? 'rr-on' : undefined}
          disabled={sending || queued.current.length > 0 || !changing(closing)} onClick={() => pick(closing)}>Satışa {closing ? 'Kapat' : 'Aç'}<span className="rr-sale-dir-count">{changing(closing).toLocaleString('tr-TR')} mağaza</span></button>)}
      </div>}
      <div className="rr-callout" role="note"><RrIcon name="info" /><span>Yalnız seçtiğiniz pazaryerinde {direction === undefined ? 'açılır ya da kapanır' : close ? 'kapanır' : 'açılır'}; diğerleri ve paneldeki durum değişmez.</span></div>
      {stores.length === 0 && <p className="rr-lead">Bu işlemi alan bir mağaza bağlantısı ({saleStatusPlatformNames}) yok.</p>}
      <ul className="rr-sale-stores" aria-label="Pazaryerleri">{stores.map(store => {
        const row = direction === undefined ? saleRowUnchosen(store) : saleRow(store, close)
        const enabled = open(store)
        return <li key={store.connectionId} className={enabled ? undefined : 'rr-sale-off'}>
          <label className="rr-sale-pick">
            <input type="checkbox" className="rr-cb" disabled={!enabled || sending} checked={enabled && ticked(store.connectionId)} onChange={() => toggle(store.connectionId)} />
            <RrLogo code={store.platformCode} />
            <span className="rr-sale-store"><span className="rr-sale-name">{store.displayName}</span><span className="rr-sale-line">{row.main}{row.detail && ` (${row.detail})`}</span></span>
          </label>
          {row.facts.length > 0 && <div className="rr-sale-facts">{row.facts.map(([label, value]) => <span key={label}>{label} <span className="rr-sale-count">{value.toLocaleString('tr-TR')}</span></span>)}</div>}
          {row.note && <div className="rr-sale-note">{row.note}</div>}
          {failures[store.connectionId] && <div className="rr-sale-fail" role="alert">{failures[store.connectionId]}</div>}
        </li>
      })}</ul>
    </>}
  </RrModal>
}
