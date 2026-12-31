import { formatIstanbul } from '../../../shared/format-date'
import type { ConnectionCheckView, ConnectionView } from '../../../shared/api/generated/api-types'
import { isMarketplaceCode } from '../../../shared/platform-names'
import { connectionAuthProblem } from './connection-problem'
import { connectionStatusLabel } from './integration-helpers'
import type { ExternalWriteGroupState } from '../external-write-group-state'

// A connection is tested and opened by the panel itself (owner, 31 Dec 2026), and the automatic price and stock sends of a new
// store wait for its first read. What the screens say while either is going on.

type Opening = Pick<ConnectionView, 'status' | 'hasCredential' | 'lastErrorCode' | 'opensItself'>

/** Where a connection that opens by itself stands; any other connection keeps its own status label. */
export function connectionStateLabel(item: Opening): string | null {
  if (!item.opensItself) return connectionStatusLabel(item.status)
  if (!item.hasCredential) return 'API Bilgisi Bekleniyor'
  if (item.lastErrorCode) return 'Henüz Açılmadı'
  return item.status === 'VERIFIED' ? 'Açılıyor' : 'Deneniyor'
}

/** How the panel goes on by itself after a test that did not pass: a refusal for a day after the keys were saved, a fault every quarter hour. */
export function retryText(check: Pick<ConnectionCheckView, 'code' | 'fields' | 'retriesItself'>): string {
  if (!check.retriesItself) return ''
  const problem = connectionAuthProblem(check.code)
  const refused = check.fields.length > 0 || problem === 'credentials' || problem === 'access'
  return refused ? 'Panel ilk 24 saat kendisi de yeniden dener.' : 'Panel 15 dakikada bir kendisi yeniden dener; mağaza doğrulanınca açılır.'
}

const reads = (platformCode: string) => isMarketplaceCode(platformCode) ? ' Siparişler okunmaya başladı; ürünleri Ürünler sayfasından çekebilirsiniz.' : ''

/** The notice after Bağlantıyı Oluştur: opened, waiting for its keys, or kept with the marketplace's own answer. */
export function connectionCreatedFeedback(platformName: string, created: Pick<ConnectionView, 'status' | 'hasCredential' | 'platformCode' | 'check'>) {
  const { check } = created
  if (!created.hasCredential)
    return { kind: 'success' as const, title: 'Bağlantı Oluşturuldu', message: 'Şimdi API bilgilerini girip kaydedin; bilgiler doğruysa mağaza kendiliğinden açılır.' }
  if (!check || check.passed)
    return created.status === 'ACTIVE'
      ? { kind: 'success' as const, title: 'Mağaza Bağlandı', message: `${platformName} bilgileri doğrulandı, bağlantı açıldı.${reads(created.platformCode)}` }
      : { kind: 'success' as const, title: 'Bilgiler Doğrulandı', message: `${platformName} bilgileri doğrulandı; mağaza birazdan kendiliğinden açılır.` }
  const next = check.fields.length ? 'İşaretli kutuları kontrol edin; yanlışsa düzeltip kaydedin.' : ''
  return {
    kind: 'warning' as const,
    title: 'Kaydedildi, Mağaza Açılmadı',
    message: [check.message, next, retryText(check)].filter(Boolean).join(' '),
    context: { code: check.code ?? undefined }
  }
}

type FirstSend = Pick<ConnectionView, 'firstSendState' | 'firstSendAt'>

/** Whether a new store's first price and stock send still waits; OFF: its owner switched it off before that. */
export const firstSendWaits = (item: Pick<ConnectionView, 'firstSendState'>) => Boolean(item.firstSendState) && item.firstSendState !== 'OFF'

/** What switching the sends of such a store on again does: nothing at once, the first read is waited for as before. */
export const firstSendAgainMessage = 'Açıldığı anda hiçbir şey gönderilmez. Bu mağazada ilk gönderim henüz yapılmadı: sipariş ve ürün okuması bitince değişecek ürünler bu sayfada görünür, gönderim ondan 1 saat sonra kendiliğinden başlar.'

export const firstSendTime = (at: string) => formatIstanbul(at, { hour: '2-digit', minute: '2-digit', hourCycle: 'h23' })

/** What the automatic price and stock sends of a new store wait for, as their switch says it; null: nothing waits. */
export function firstSendLabel(item: FirstSend): string | null {
  if (!firstSendWaits(item)) return null
  return item.firstSendState === 'SCHEDULED' && item.firstSendAt ? `Saat ${firstSendTime(item.firstSendAt)} başlar` : 'İlk okuma bitince başlar'
}

/** The switch of the waiting sends: on for the store's owner, who can switch it off at any time. */
export function waitingWriteState(state: ExternalWriteGroupState, label: string | null): ExternalWriteGroupState {
  return label && !state.configuredEnabled ? { ...state, configuredEnabled: true, enabled: true, partiallyEnabled: false, blocked: false, disabled: false, label } : state
}
