// Ürünler › seçim çubuğu › Durum › "Pazaryerinde Satışa Aç" / "Pazaryerinde Satışa Kapat", and a row's İşlemler › "Pazaryerinde
// Satışa Aç/Kapat…" (close left out: the window offers both directions, one at a time): which marketplaces, and what the
// request would do there (POST /products/sale-status/preview): how many of the selected models change, are there already, are
// not linked, and how many colour cards come along. Nothing is sent before its own button; each store gets its own job.
import { useRef, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { newIdempotencyKey } from '../../../shared/idempotency'
import { queryKeys } from '../../../shared/api/query-keys'
import { saleStatusPlatformNames } from '../../../shared/platform-names'
import { RrError, RrIcon, RrLoading, RrLogo, RrModal } from '../../../shared/ui/rr-components'
import { readSalePreview, requestSale, type QueuedSale } from './sale-api'
import { saleChanges, saleRow, saleSendLabel } from './sale-flow-text'
import type { SaleStore } from './sale-request'
import './sale-status.css'

type Props = { productIds: string[]; close?: boolean; platformCode?: string; onClose: () => void; onQueued: (queued: QueuedSale[], close: boolean) => void }

export function SaleStatusDialog({ productIds, close: asked, platformCode, onClose, onQueued }: Props) {
  const windowId = useRef(newIdempotencyKey())
  const [excluded, setExcluded] = useState<ReadonlySet<string>>(() => new Set())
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
  // Asked from a row: the owner's pick, else closing where only closing changes something, else opening.
  const close = asked ?? picked ?? (!stores.some(store => saleChanges(store, false)) && stores.some(store => saleChanges(store, true)))
  const choosing = asked === undefined
  const open = (store: SaleStore) => saleChanges(store, close) > 0 && !queued.current.some(item => item.store.connectionId === store.connectionId)
  const chosen = stores.filter(store => open(store) && !excluded.has(store.connectionId))
  const toggle = (id: string) => setExcluded(previous => { const next = new Set(previous); if (next.has(id)) next.delete(id); else next.add(id); return next })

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
        refused[store.connectionId] = error instanceof Error ? error.message : 'İstek gönderilemedi.'
      }
    }
    setSending(false)
    setFailures(refused)
    if (!Object.keys(refused).length) onQueued(queued.current, close)
    // What was refused is counted again: the next press confirms what the store says now.
    else void preview.refetch()
  }
  const leave = () => queued.current.length ? onQueued(queued.current, close) : onClose()
  const pick = (closing: boolean) => { setPicked(closing); setFailures({}) }

  const title = choosing ? 'Pazaryerinde Satışa Aç veya Kapat' : `Pazaryerinde Satışa ${close ? 'Kapat' : 'Aç'}`
  return <RrModal crumb="Ürünler" title={title} desc={preview.data ? `${preview.data.modelCount.toLocaleString('tr-TR')} model seçili` : 'Seçili modeller okunuyor…'} size="md" modalClass="rr-sale-modal" locked={sending} onClose={leave} foot={<>
    <span className="rr-note" role="status">{Object.keys(failures).length ? 'Gönderilemeyen mağazanın nedeni satırında yazıyor.' : 'Sonucu bildirimlerde görürsünüz.'}</span>
    <button type="button" className="rr-btn" onClick={leave} disabled={sending}>Vazgeç</button>
    <button type="button" className={`rr-btn ${close ? 'rr-danger' : 'rr-primary'}`} onClick={() => void send()} disabled={sending || !chosen.length}>{sending ? 'Gönderiliyor…' : saleSendLabel(chosen, close)}</button>
  </>}>
    {preview.isLoading ? <RrLoading text="Pazaryerlerindeki durum okunuyor…" /> : preview.isError ? <RrError error={preview.error} onRetry={() => void preview.refetch()} /> : <>
      {choosing && <div className="rr-seg" role="radiogroup" aria-label="Yapılacak işlem">
        {[false, true].map(closing => <button key={String(closing)} type="button" role="radio" aria-checked={close === closing} className={close === closing ? 'rr-on' : undefined}
          disabled={sending || queued.current.length > 0} onClick={() => pick(closing)}>Satışa {closing ? 'Kapat' : 'Aç'}</button>)}
      </div>}
      <div className="rr-callout" role="note"><RrIcon name="info" /><span>Yalnız seçtiğiniz pazaryerinde {close ? 'kapanır' : 'açılır'}; diğerleri ve paneldeki durum değişmez.</span></div>
      {stores.length === 0 && <p className="rr-lead">Bu işlemi alan bir mağaza bağlantısı ({saleStatusPlatformNames}) yok.</p>}
      <ul className="rr-sale-stores" aria-label="Pazaryerleri">{stores.map(store => {
        const row = saleRow(store, close)
        const enabled = open(store)
        return <li key={store.connectionId} className={enabled ? undefined : 'rr-sale-off'}>
          <label className="rr-sale-pick">
            <input type="checkbox" className="rr-cb" disabled={!enabled || sending} checked={enabled && !excluded.has(store.connectionId)} onChange={() => toggle(store.connectionId)} />
            <RrLogo code={store.platformCode} />
            <span className="rr-sale-store"><span className="rr-sale-name">{store.displayName}</span><span className="rr-sale-line">{row.main}{row.detail && ` · ${row.detail}`}</span></span>
          </label>
          {row.facts.length > 0 && <div className="rr-sale-facts">{row.facts.map(([label, value]) => <span key={label}>{label} <span className="rr-sale-count">{value.toLocaleString('tr-TR')}</span></span>)}</div>}
          {row.note && <div className="rr-sale-note">{row.note}</div>}
          {failures[store.connectionId] && <div className="rr-sale-fail" role="alert">{failures[store.connectionId]}</div>}
        </li>
      })}</ul>
    </>}
  </RrModal>
}
