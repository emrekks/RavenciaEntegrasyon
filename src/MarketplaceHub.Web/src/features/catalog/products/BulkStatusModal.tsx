// Ürünler › Satışa Aç / Satışa Kapat's confirmation (a row's, the selection bar's and the list head's over a filter): how many
// products it reaches, the first six, what stays as it is. The page runs it (bulkSetProductStatus) and keeps it locked meanwhile.
import { productStatusLabel } from '../../../shared/status-labels'
import { RrBadge, RrIcon, RrModal, RrThumb, titleTr } from '../../../shared/ui/rr-components'
import type { Product } from '../shared'
import type { BulkScope } from './bulk-actions'
import { groupByFamily } from './product-family-key'
import { productGroupImage } from './product-group-image'

// records: the cards it was asked for (over a filter, the filter's read), else the page's copies (recordOf) stand in.
export type BulkStatusRequest = { productIds: string[]; status: 'ACTIVE' | 'ARCHIVED'; skippedCount?: number; draftCount?: number; scope?: BulkScope; records?: readonly Product[] }

// The line under the title: how many products it reaches (over a filter, the filter's).
export function statusRequestText(count: number, status: 'ACTIVE' | 'ARCHIVED', scope: BulkScope = 'selection', unit: 'model' | 'renk kartı' = 'model') {
  const amount = count.toLocaleString('tr-TR')
  if (scope === 'filter') return `Filtredeki ${amount} ${unit} ${status === 'ACTIVE' ? 'satışa açılacak' : 'satışa kapatılacak'}.`
  return `${amount} ${unit} ${status === 'ACTIVE' ? 'satışa açılacak' : 'arşive alınacak'}.`
}

type Props = { request: BulkStatusRequest; recordOf: (id: string) => Product | undefined; progress: { done: number; total: number } | null; onClose: () => void; onConfirm: () => void }
export function BulkStatusModal({ request, recordOf, progress, onClose, onConfirm }: Props) {
  const opening = request.status === 'ACTIVE'
  const asked = new Map((request.records ?? []).map(product => [product.id, product]))
  const known = request.productIds.map(id => asked.get(id) ?? recordOf(id)).filter((product): product is Product => Boolean(product))
  const groups = groupByFamily(known).map(({ id, members }) => ({ id, primary: members[0], products: members, variantCount: members.reduce((sum, product) => sum + product.variants.length, 0) }))
  const busy = progress != null
  const foot = <><span className="rr-note" role="status">{progress ? `${progress.done.toLocaleString('tr-TR')} / ${progress.total.toLocaleString('tr-TR')} renk kartı güncellendi` : ''}</span>
    <button type="button" className="rr-btn" onClick={onClose} disabled={busy}>Vazgeç</button>
    <button data-write type="button" className={`rr-btn ${opening ? 'rr-primary' : 'rr-danger'}`} disabled={busy} onClick={onConfirm}>{progress ? 'Uygulanıyor…' : opening ? 'Satışa Aç' : 'Satışa Kapat'}</button></>
  // Models when the records are known; with none known only the cards can be counted.
  const desc = groups.length ? statusRequestText(groups.length, request.status, request.scope)
    : statusRequestText(request.productIds.length, request.status, request.scope, 'renk kartı')
  return <RrModal crumb="Toplu İşlem" title={opening ? 'Satışa Aç' : 'Satışa Kapat'} desc={desc} size="sm" locked={busy} onClose={onClose} foot={foot}>
    <div className="rr-sum">{groups.slice(0, 6).map(group => <div key={group.id}><RrThumb src={productGroupImage(group)} alt={group.primary.title} />
      <span>{group.primary.title}<small>{group.primary.modelCode || '—'}, {group.variantCount} varyant</small></span>
      <RrBadge label={group.products.every(product => product.status === 'ACTIVE') ? 'Satışa Açık' : titleTr(productStatusLabel(group.primary.status))} /></div>)}</div>
    {groups.length > 6 && <p className="rr-lead">ve {(groups.length - 6).toLocaleString('tr-TR')} model daha</p>}
    {(request.skippedCount ?? 0) > 0 && <p className="rr-lead">{(request.skippedCount ?? 0).toLocaleString('tr-TR')} kayıt zaten {opening ? 'satışa açık' : 'satışa kapalı'}; bu kayıtlar gönderilmez.</p>}
    {(request.draftCount ?? 0) > 0 && <p className="rr-lead">{(request.draftCount ?? 0).toLocaleString('tr-TR')} taslak kayıt değişmez; taslaklar ürün düzenleme ekranında tamamlanıp Kaydet ile satışa açılır.</p>}
    {opening && <p className="rr-lead">Zorunlu alanı eksik kartlar atlanır ve bildirimlerde eksik alanlarıyla listelenir; diğerleri satışa açılır.</p>}
    {!opening && <div className="rr-callout rr-warn"><RrIcon name="alert" /><span>Pazaryerlerindeki ilanlar bu işlemle kapanmaz; onları Durum › Satış Durumunu Güncelle ile kapatın.</span></div>}
  </RrModal>
}
