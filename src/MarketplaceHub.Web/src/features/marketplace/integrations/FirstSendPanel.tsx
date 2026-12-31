import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Link } from 'react-router'
import { hubApi, hubPoll } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import type { ConnectionView, FirstSendItemView } from '../../../shared/api/generated/api-types'
import { queryKeys } from '../../../shared/api/query-keys'
import { ErrorBox } from '../../../shared/components'
import { formatMoney } from '../../../shared/format-money'
import { newIdempotencyKey } from '../../../shared/idempotency'
import { failureNotice } from '../../../shared/notifications'
import type { IntegrationFeedback } from '../shared'
import { firstSendTime } from './connection-opening'
import './first-send.css'

const count = (value: number) => value.toLocaleString('tr-TR')

// The value the marketplace has now, struck through, and the one that goes; one value where nothing changes.
function Change({ before, after, text }: { before: number | null | undefined; after: number | null | undefined; text: (value: number) => string }) {
  if (after == null) return <>—</>
  if (before === after) return <>{text(after)}</>
  return <>{before == null ? null : <del>{text(before)}</del>}<b>{text(after)}</b></>
}

function Items({ items, more }: { items: FirstSendItemView[]; more: number }) {
  return <>
    {/* eslint-disable-next-line jsx-a11y/no-noninteractive-tabindex -- a scrolling list a keyboard has to reach */}
    <div className="first-send-list" role="region" aria-label="İlk gönderimde değişecek ürünler" tabIndex={0}><table>
      <thead><tr><th scope="col">Ürün</th><th scope="col">Fiyat</th><th scope="col">Stok</th></tr></thead>
      <tbody>{items.map(item => <tr key={item.variantId}>
        <td title={item.productName}>{item.productName}<small>{item.sku}</small></td>
        <td><Change before={item.priceBefore} after={item.price} text={value => formatMoney(value)} /></td>
        <td><Change before={item.stockBefore} after={item.stock} text={count} /></td>
      </tr>)}</tbody>
    </table></div>
    {more > 0 && <p>Listede ilk {count(items.length)} beden var; {count(more)} beden daha değişecek.</p>}
  </>
}

/**
 * A new store's automatic price and stock sends wait for its first read (owner, 31 Dec 2026): what they wait for and, once everything is
 * read, which products the first send changes, with the two things its owner can do about it.
 */
export function FirstSendPanel({ item, storeTo, onFeedback, onSwitchOff, switchingOff }: { item: ConnectionView; storeTo: string; onFeedback: (feedback: IntegrationFeedback) => void; onSwitchOff: () => void; switchingOff: boolean }) {
  const client = useQueryClient()
  const { id, firstSendState: state } = item
  const ready = state === 'SCHEDULED'
  const preview = useQuery({
    queryKey: queryKeys.firstSend(id),
    queryFn: ({ signal }) => hubPoll<ApiAnswer<'getConnectionsByIdFirstSend'>>(`/connections/${id}/first-send`, { signal }),
    enabled: ready,
    refetchInterval: 60_000,
    refetchIntervalInBackground: false
  })
  const start = useMutation({
    mutationFn: () => hubApi<ApiAnswer<'postConnectionsByIdFirstSend'>>(`/connections/${id}/first-send`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() } }),
    onSuccess: () => onFeedback({ kind: 'success', title: 'İlk Gönderim Başladı', message: `Fiyat ve stok ${storeTo} gönderiliyor; bundan sonraki değişiklikler kendiliğinden gider.` }),
    onError: reason => onFeedback(failureNotice(reason, 'İlk gönderim başlatılamadı.')),
    onSettled: () => Promise.all([queryKeys.connection(id), queryKeys.connections(), queryKeys.syncPolicies(id), queryKeys.priceStockMonitor(), queryKeys.writePermission(id)].map(queryKey => client.invalidateQueries({ queryKey })))
  })
  if (!state) return null
  const changes = ready ? preview.data : undefined
  const busy = start.isPending || switchingOff
  return <section className="panel" aria-label="İlk fiyat ve stok gönderimi">
    <h2>İlk Fiyat ve Stok Gönderimi</h2>
    {state === 'ORDERS' && <p>{item.opensItself ? 'Mağaza açılınca siparişleri okunmaya başlar.' : 'Mağazanın siparişleri ilk kez okunuyor.'} Sipariş ve ürün okuması bitmeden {storeTo} kendiliğinden fiyat ve stok gitmez.</p>}
    {state === 'PRODUCTS' && <p>Siparişler okundu, sıra ürünlerde. <Link to="/products">Ürünler</Link> sayfasından mağazanın ürünlerini çekip eşleyin; ne değişeceği burada görünür. O zamana kadar {storeTo} kendiliğinden fiyat ve stok gitmez.</p>}
    {ready && <p>İlk okuma bitti. {item.firstSendAt ? `Gönderim saat ${firstSendTime(item.firstSendAt)} kendiliğinden başlar.` : 'Gönderim siz başlatınca başlar.'} Eşleşen üründe paneldeki fiyat ve stok gider; istemiyorsanız kapatın.</p>}
    {Boolean(changes?.farOffProducts) && <p><b>{count(changes!.farOffProducts)} ürünün fiyatı yarıdan aza düşüyor ya da iki katını aşıyor; listenin başındalar.</b>{' '}
       {item.firstSendAt ? '' : 'Doğruysa Hemen Başlat, yanlışsa önce paneldeki fiyatı düzeltin.'}</p>}
    {ready && preview.isError && <ErrorBox error={preview.error} onRetry={() => void preview.refetch()} />}
    {changes && <dl className="first-send-counts">{([['Değişecek Ürün', changes.products], ['Fiyatı Değişecek', changes.priceProducts], ['Stoğu Değişecek', changes.stockProducts], ['Bedeni Tükenecek', changes.soldOutProducts]] as const)
      .map(([label, value]) => <div key={label}><dt>{label}</dt><dd>{count(value)}</dd></div>)}</dl>}
    {changes?.items?.length ? <Items items={changes.items} more={changes.moreItems} /> : null}
    <div className="first-send-foot">
      <button data-write type="button" className="secondary" disabled={busy} onClick={onSwitchOff}>Otomatik Gönderimi Kapat</button>
      {ready && <button data-write type="button" disabled={busy || !preview.data} onClick={() => start.mutate()}>{start.isPending ? 'Başlatılıyor…' : 'Hemen Başlat'}</button>}
    </div>
  </section>
}
