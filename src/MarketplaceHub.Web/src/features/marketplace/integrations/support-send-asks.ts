// What the support view (Admin Paneli, Yönet, Paneline Gir) asks before a switch of a firm's store lets prices and stock go to its
// marketplace by themselves: how many sizes it is about. In the panel of the shop itself these answer at once; its own questions stay.
import type { ReactNode } from 'react'
import type { Connection } from '../shared'
import type { QueryClient } from '@tanstack/react-query'
import { hubApi } from '../../../shared/api'
import { inSupportView } from '../../../shared/support-view'
import { firstSendWaits } from './connection-opening'
import { readFullStockPreview } from './full-stock-flow'
import { panelPriceOffersPath, panelPriceOffersQueryKey, type PanelPriceOfferPreview } from './panel-price-offers'

type Confirm = (options: { title: string; message: ReactNode; confirmLabel?: string }) => Promise<boolean>

const count = (value: number) => value.toLocaleString('tr-TR')
const unread = 'Kaç bedenin gideceği şu an okunamadı.'

/** The store's sizes whose later price and stock changes the automatic sends carry. */
export const automaticScopeText = (preview: PanelPriceOfferPreview | null) => preview
  ? `Bu mağazadaki ${count(preview.following + preview.followingWithoutPanelPrice + preview.customPrice)} bedenin sonraki fiyat ve stok değişiklikleri kendiliğinden gider.`
  : unread

export const readPanelPriceOffers = (client: QueryClient, connectionId: string) => client
  .fetchQuery({ queryKey: panelPriceOffersQueryKey(connectionId), queryFn: ({ signal }) => hubApi<PanelPriceOfferPreview>(panelPriceOffersPath(connectionId), { signal }), staleTime: 0 })
  .catch(() => null)

/**
 * A store that opens: a passive one by hand; one not open yet (DRAFT, VERIFIED) by its next passed test (saved keys and a corrected
 * store number are tested too). Of any other a test opens nothing. With its first send waiting the opening also switches Dış Yazma on.
 */
export function beforeOpening(item: Pick<Connection, 'id' | 'status' | 'firstSendState'>, act: 'test' | 'activate', confirm: Confirm, client: QueryClient, go: () => void) {
  if (!inSupportView() || act === 'test' && item.status !== 'DRAFT' && item.status !== 'VERIFIED') return go()
  const message = firstSendWaits(item)
    ? Promise.resolve('Bilgiler doğruysa mağaza açılır: siparişleri okunur, Dış Yazma açılır ve okumalar bitince ilk fiyat ve stok gönderimi başlar.')
    : readPanelPriceOffers(client, item.id).then(preview => `Mağaza açılır, siparişler ve iadeler yeniden okunur. Otomatik fiyat ve stok gönderimi açık bırakıldıysa o da sürer. ${automaticScopeText(preview)}`)
  void message.then(text => confirm({ title: 'Firmanın Mağazası Açılsın mı?', message: text, confirmLabel: 'Aç' })).then(yes => { if (yes) go() })
}

/** The flows that send by themselves once they are on. */
const sendingFlows = ['STOCK_RECONCILE_SHORT', 'PRICE_WRITE', 'STOCK_WRITE']
export const sendsByItself = (resourceType: string) => sendingFlows.includes(resourceType)

export function supportSendAsks(connectionId: string, confirm: Confirm, client: QueryClient) {
  const controlText = async () => {
    const preview = await readFullStockPreview(connectionId).catch(() => null)
    const toSend = preview?.connections[0]?.toSend
    return toSend == null ? unread : `Şu an hiçbir şey gönderilmez; her çalışmada en çok ${count(toSend)} bedenin paneldeki fiyatı ve stoğu gider.`
  }
  return {
    /** Stok ve Fiyat Kontrolü by its own schedule. */
    control: async () => !inSupportView() || confirm({ title: 'Firmanın Stok ve Fiyat Kontrolü Açılsın mı?', message: await controlText(), confirmLabel: 'Aç' }),
    /** A flow that sends what waits or changes. */
    flow: async (label: string) => !inSupportView() || confirm({ title: `${label} Açılsın mı?`, message: automaticScopeText(await readPanelPriceOffers(client, connectionId)), confirmLabel: 'Aç' }),
    /** Dış Yazma off also closes the automatic sends, and they stay closed when it is switched on again. */
    masterOff: async () => !inSupportView() || confirm({
      title: 'Firmanın Dış Yazması Kapatılsın mı?',
      message: 'Otomatik fiyat ve stok gönderimi de kapanır. Dış Yazma yeniden açılınca kendiliğinden açılmaz; onu ayrıca açman gerekir.', confirmLabel: 'Kapat'
    })
  }
}
