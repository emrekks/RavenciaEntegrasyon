import { useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import type { ApiAnswer } from '../../shared/api/api-answer'
import { hubApi } from '../../shared/api'
import { queryKeys } from '../../shared/api/query-keys'
import { UiIcon } from '../../shared/components/UiIcon'
import { comparePlatformCodes } from '../../shared/platform-names'
import { PlatformSquareMark } from '../../shared/platform-square-mark'
import { count } from './tenant-problem-text'
import { cellText, flows, storeName, storeStateText, type TenantStore } from './tenant-problems'
import './tenant-window.css'

type StoreDay = ApiAnswer<'getPlatformTenantsByIdStoresByConnectionIdToday'>

/** Mağazalar: when each kind of transfer last passed; a row opens to what was done today, which is read only then. */
export function TenantStores({ tenantId, stores }: { tenantId: string; stores: readonly TenantStore[] }) {
  const [opened, setOpened] = useState('')
  return <div className="tw-stores"><table>
    <thead><tr><th scope="col"><span>Mağaza</span></th>{flows.map(([key, label]) => <th key={key} scope="col"><span>{label}</span></th>)}<th scope="col" aria-label="Ayrıntı" /></tr></thead>
    {[...stores].sort((a, b) => comparePlatformCodes(a.platformCode, b.platformCode)).map(store => {
      const [name, open, { cells }, whole] = [storeName(store, stores), store.id === opened, store, storeStateText(store)]
      return <tbody key={store.id}>
        <tr className="tw-store-row">
          <th scope="row"><span className="tw-store"><PlatformSquareMark code={store.platformCode} size="sm" />{name}</span></th>
          {!cells ? <td colSpan={flows.length} className={`tw-whole${whole.bad ? ' is-bad' : ''}`}>{whole.text}</td> : flows.map(([key, label]) => {
            const cell = cellText(cells[key])
            return <td key={key} data-l={label} className={cell.bad ? 'is-bad' : undefined}>{cell.text}</td>
          })}
          <td className="tw-end"><button type="button" className={`tw-chev${open ? ' is-up' : ''}`} aria-expanded={open} aria-label={`${name}, bugün`} onClick={() => setOpened(open ? '' : store.id)}><UiIcon name="chevronDown" /></button></td>
        </tr>
        {open && <tr className="tw-more"><td colSpan={flows.length + 2}><h5>Bugün</h5><StoreToday tenantId={tenantId} storeId={store.id} /></td></tr>}
      </tbody>
    })}
  </table></div>
}

function StoreToday({ tenantId, storeId }: { tenantId: string; storeId: string }) {
  const query = useQuery({ queryKey: queryKeys.platformTenant(tenantId, 'today', storeId), queryFn: ({ signal }) => hubApi<StoreDay>(`/platform/tenants/${tenantId}/stores/${storeId}/today`, { signal }), retry: false })
  if (query.isPending) return <p className="tw-quiet">Yükleniyor…</p>
  if (!query.data) return <p className="tw-quiet">Bugünün sayıları alınamadı.</p>
  return <dl>{dayLines(query.data).map(([label, text]) => <div key={label}><dt>{label}</dt><dd>{text}</dd></div>)}</dl>
}

type Line = [label: string, text: string]
/** What passed since midnight in Istanbul; of the sends, what the marketplace took. A marketplace whose questions the panel does not read has no such line. */
export function dayLines(today: StoreDay): Line[] {
  const some = (value: number, text: string, none: string) => value > 0 ? `${count(value)} ${text}` : none
  const noSend = 'Tamamlanan gönderim yok'
  return [
    ['Sipariş', some(today.orders, 'yeni sipariş', 'Yeni sipariş yok')],
    ['İade', some(today.returns, 'yeni iade', 'Yeni iade yok')],
    ...(today.questions == null ? [] : [['Soru', some(today.questions, 'yeni soru', 'Yeni soru yok')] satisfies Line]),
    ['Ürün', some(today.products, 'ürün gönderimi yapıldı', 'Gönderilen yok')],
    ['Stok', some(today.stockSent - today.stockRejected, 'beden gönderildi', noSend)],
    ['Fiyat', some(today.priceSent - today.priceRejected, 'fiyat gönderildi', noSend)],
    ['Fatura', some(today.invoices, 'fatura iletildi', 'İletilen yok')]
  ]
}
