// Ürünler › a mark's menu on a product the marketplace no longer finds (owner, 25 Dec 2026): "Eşleştirmeyi Dene" asks the marketplace
// once more by the links' own codes (the LISTING_LOOKUP job, which cuts what the marketplace does not hold; Geri Al in its result), "Bağlantıyı Kopar" removes the lost links in the panel
// (lost-links/unlink, the same as Sorunlar › Eşleştirmeyi Kaldır) after a question, with Geri Al in its toast. "Bağlantıyı Geri Al" gives
// the cut links back the state they had (lost-links/unlink/undo), whenever that was. Where variants were never matched, Eşleştirmeyi Dene
// ('match') asks first, then looks for them by the panel's codes and links what Ürün Eşleme's rules link (unmatched-variants/lookup). None writes to the marketplace. Each acts on the
// product's links that are lost, or cut, now, as the server lists them, never on a healthy one.
import { useEffect, useRef } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { hubApi, hubPoll } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { connectionQueries, queryKeys } from '../../../shared/api/query-keys'
import { useConfirmDialog } from '../../../shared/components'
import { useToastStack } from '../../../shared/components/toast-stack-context'
import { formatDate, formatIstanbul } from '../../../shared/format-date'
import { newIdempotencyKey } from '../../../shared/idempotency'
import { followJobOutcomes, isSettledOutcome, locative, type FollowOptions, type FollowedJob, type FollowedJobDetail, type JobOutcomeFeedback } from '../../../shared/job-outcome'
import { jobOutcomeNotification, jobOutcomeToast } from '../../../shared/job-outcome-notice'
import { appendNotification, notificationError } from '../../../shared/notifications'
import { platformDisplayName } from '../../../shared/platform-names'
import { dropLinkWait, endLinkSearch, keepLinkWait, leftLinkSearch, startLinkSearch, type LinkSearch } from './link-wait'

// A publication there carries the whole model, a cut variant with it (owner's warning before cutting).
const sendsWholeModel: readonly string[] = ['PTTAVM', 'SHOPIFY']

// What a new link sends by itself. On N11 and Pazarama the 15-minute pass sends the stock and holds a first price (HoldFirstPrices), PttAVM
// takes no stock without it; elsewhere the offer opens as already sent (PanelPriceOffers): the next
// change sends it, and Stok ve Fiyat Kontrolü sends a differing stock before that (never a first price: ScheduledPriceHolds).
const zeroToo = 'Panelde stoğu 0 olan pazaryerinde de 0 olur.'
const stockAlone = `. Paneldeki stok kendiliğinden, fiyat sonraki stok ya da fiyat değişikliğinde gider. ${zeroToo}`
const afterMatch: Record<string, string> = { N11: stockAlone, PAZARAMA: stockAlone, PTTAVM: `. Ürün, paneldeki stok ve fiyatıyla bütün olarak gider. ${zeroToo}` }
const countedAsSent = ` ve gönderime girer. Stok, sonraki değişiklikte ya da Stok ve Fiyat Kontrolü fark görürse ondan önce gider. ${zeroToo} Fiyat, sonraki stok ya da fiyat değişikliğinde gider.`

// The lost-links list of what an earlier Eşleştirmeyi Dene cut (PriceStockMonitorService.UnlinkedByLookupFilter).
const cutByLookup = 'UNLINKED_BY_LOOKUP'
const cutNotice = 'Bulunamayan varyantların bağlantısı koparılır; Bağlantıyı Geri Al ile geri gelir.'

/** follow: a search a reload cut off, taken up again. */
export type LinkAction = 'retry' | 'match' | 'unlink' | 'relink' | 'follow'
type Store = { connectionId: string; displayName: string; variantIds: string[] }

const count = (value: number) => value.toLocaleString('tr-TR')
const pageSize = 200
// What one request may name (ListingVerificationPolicy.MaxLookupsPerRun, the smaller of the two limits).
const perRequest = 300
const parts = <T,>(items: readonly T[], size: number) => Array.from({ length: Math.ceil(items.length / size) }, (_, index) => items.slice(index * size, (index + 1) * size))
const path = (connectionId: string, action: string) => `/price-stock-monitor/${connectionId}/lost-links/${action}`

const joined = (left: readonly Store[], right: readonly Store[]) => [...left, ...right].reduce<Store[]>((stores, store) => {
  const same = stores.find(item => item.connectionId === store.connectionId)
  return same ? stores.map(item => item === same ? { ...same, variantIds: [...same.variantIds, ...store.variantIds] } : item) : [...stores, store]
}, [])

async function readLost(connectionId: string, productIds: readonly string[], health?: string) {
  const found: string[] = []
  for (const cards of parts(productIds, 40)) {
    for (let page = 1; ; page += 1) {
      const query = new URLSearchParams({ productIds: cards.join(','), page: String(page), pageSize: String(pageSize), ...(health ? { health } : {}) })
      const answer = await hubApi<ApiAnswer<'getPriceStockMonitorByConnectionIdLostLinks'>>(`/price-stock-monitor/${connectionId}/lost-links?${query}`)
      found.push(...answer.items.map(item => item.variantId))
      if (page * pageSize >= answer.totalCount) break
    }
  }
  return [...new Set(found)]
}

const post = <T,>(url: string, variantIds: readonly string[], scope: string, wish?: object) =>
  hubApi<T>(url, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey(scope) }, body: JSON.stringify({ variantIds, ...wish }) })

const cutTold = (line: string) => line.includes('koparıldı') || line.includes(mayBeCut)
const mayBeCut = 'O ana kadar bulunamayan varyantların bağlantısı koparılmış olabilir; simgenin menüsündeki Bağlantıyı Geri Al ile döner.'

type Outcomes = Parameters<NonNullable<FollowOptions['summarize']>>[0]

/** What the owner reads once the lookups ended: the job's own count, or why the marketplace could not be asked. */
function lookupFeedback({ jobs, lost: asked, lostJobs, platformCode }: LinkSearch, details: ReadonlyMap<string, FollowedJobDetail>, outcomes: Outcomes): JobOutcomeFeedback {
  const settled = outcomes.every(isSettledOutcome)
  const lines = outcomes.map((outcome, index) => {
    const lost = lostJobs.includes(jobs[index].jobId)
    const left = lost && asked.length ? ` ${mayBeCut}` : ''
    const who = `${jobs[index].platformName}, ${jobs[index].label}`
    const said = details.get(jobs[index].jobId)?.job.lastErrorSummary?.trim().replace(/^Eşleştirme denendi: /u, '')
    if (outcome.state === 'unknown') return `${who}: sonuç okunamadı; İşlem Takibi’nden kontrol et.${left}`
    const later = said && cutTold(said) ? ' Sonra simgenin menüsünden geri alabilirsin.' : ''
    const there = locative(lostJobs.length > 1 ? jobs[index].platformName : platformDisplayName(platformCode))
    if (outcome.state === 'succeeded' && said && lost) return `${jobs[index].label}: ${there} ${said}${later}`
    return isSettledOutcome(outcome) ? `${who}: ${said || 'sonuç yazılmadı; İşlem Takibi’nden kontrol et.'}${left}` : `${who}: arama sürüyor; sonuç gelince bildirilecek.`
  })
  if (!settled) return { title: 'Eşleştirme Aranıyor', kind: 'info', lines, settled }
  return outcomes.every(outcome => outcome.state === 'succeeded') ? { title: 'Eşleştirme Denendi', kind: 'info', lines, settled } : { title: 'Eşleştirme Denenemedi', kind: 'error', lines, settled }
}

export function PlatformLinkFlow({ productIds, variantIds: ofModel = [], model, platformCode, action, onDone, refresh: refreshList }: {
  productIds: string[]; variantIds?: string[]; model: string; platformCode: string; action: LinkAction; onDone: () => void; refresh: () => unknown
}) {
  const client = useQueryClient()
  const [confirm, confirmDialog] = useConfirmDialog()
  const stack = useToastStack()
  const started = useRef(false)
  const name = platformDisplayName(platformCode)

  const tell = (kind: 'success' | 'error' | 'info', title: string, message: string, undo?: () => void) => {
    appendNotification({ operation: 'Pazaryeri Bağlantısı', platformCode, title, message, kind, record: kind === 'info' ? undefined : true })
    stack.show({ kind, title, message, durationMs: kind === 'error' ? undefined : undo ? 15_000 : 6000, action: undo && { label: 'Geri Al', run: undo } })
  }
  const failed = (title: string, error: unknown, undo?: () => void) => tell('error', title, notificationError(error, 'İstek gönderilemedi.').message, undo)
  // Sorunlar and its counters show the same links (ProblemsView's own refresh).
  const refresh = () => {
    void client.invalidateQueries({ queryKey: queryKeys.operationalIssues() })
    void client.invalidateQueries({ queryKey: queryKeys.priceStockMonitor() })
    return refreshList()
  }

  const openConnections = async () => (await client.fetchQuery(connectionQueries.list())).items
    .filter(item => item.platformCode === platformCode && (item.status === 'ACTIVE' || item.status === 'VERIFIED'))

  // notHeld: the links an earlier press cut, which it asks about again. Geri Al is offered for what this press cuts, never for those.
  async function lostStores(health = action === 'relink' ? 'UNLINKED' : undefined): Promise<Store[]> {
    const connections = await openConnections()
    const stores = await Promise.all(connections.map(async item => ({ connectionId: item.id, displayName: item.displayName, variantIds: await readLost(item.id, productIds, health) })))
    return stores.filter(store => store.variantIds.length > 0)
  }

  // unmatched: the stores whose variants without a link are looked for (the server leaves out the linked, cut and draft ones).
  async function retry(stores: readonly Store[], notHeld: readonly Store[], unmatched: readonly Store[] = []) {
    const jobs: FollowedJob[] = []
    const lostJobs: string[] = []
    let recent = 0
    let nextAt: string | null = null
    // One refused part does not leave the parts already queued unfollowed.
    let refused: unknown = null
    const asks = [...joined(stores, notHeld).map(store => ({ ...store, lost: true, url: path(store.connectionId, 'lookup') })),
      ...unmatched.map(store => ({ ...store, lost: false, url: `/price-stock-monitor/${store.connectionId}/unmatched-variants/lookup` }))]
    for (const store of asks) for (const variantIds of parts(store.variantIds, perRequest)) {
      const answer = await post<ApiAnswer<'postPriceStockMonitorByConnectionIdLostLinksLookup'>>(store.url, variantIds, 'lost-link-lookup', store.lost ? { cutNotFound: true } : undefined)
        .catch((error: unknown) => { refused = error; return null })
      if (!answer) continue
      if (answer.jobId) {
        jobs.push({ jobId: answer.jobId, platformName: store.displayName, what: 'eşleştirme araması', label: model })
        if (store.lost) lostJobs.push(answer.jobId)
      }
      recent += answer.askedRecently
      nextAt = answer.nextAt ?? nextAt
    }
    if (refused) failed(jobs.length ? 'Bazı Varyantlar Aranamadı' : 'Eşleştirme Denenemedi', refused)
    else if (nextAt) keepLinkWait(productIds, platformCode, nextAt)
    if (recent) {
      const again = nextAt ? ` Yeniden deneyebileceğin saat: ${formatDate(nextAt)} ${formatIstanbul(nextAt, { hour: '2-digit', minute: '2-digit' })}.` : ''
      tell('info', 'Kısa Süre Önce Arandı', `${model}: ${count(recent)} varyant ${locative(name)} kısa süre önce arandı.${again}`)
    }
    if (!jobs.length) return recent || refused ? undefined : tell('info', 'Aranacak Varyant Yok', `${model}: aranabilecek varyant yok. Taslak ürünler ve ${name} gönderimi süren varyantlar aranmaz.`)
    const cuts = lostJobs.length && stores.length ? ' Bulunamayanların bağlantısı koparılır.' : ''
    stack.show({ kind: 'info', title: 'Eşleştirme Aranıyor', message: `${model}: varyantlar ${locative(name)} aranıyor.${cuts} Sonuç gelince bildirilecek.`, durationMs: 6000 })
    follow({ productIds, platformCode, model, jobs, lost: [...stores], lostJobs })
  }

  function follow(search: LinkSearch) {
    const { jobs } = search
    startLinkSearch(search)
    const details = new Map<string, FollowedJobDetail>()
    void followJobOutcomes(jobs, '', (feedback, interim) => {
      if (interim) return
      if (feedback.kind === 'error') dropLinkWait(productIds, platformCode)
      appendNotification({ ...jobOutcomeNotification(feedback, interim, jobs, { operation: 'Pazaryeri Bağlantısı', platformCode }), record: true })
      const cut = search.lost.length > 0 && feedback.lines.some(cutTold)
      stack.show({ ...jobOutcomeToast(feedback, interim), ...cut && { durationMs: feedback.kind === 'error' ? undefined : 15_000, action: { label: 'Geri Al', run: () => { void change(search.lost, true) } } } })
      // The mark leaves its ring with the new answer, not a moment before it.
      void Promise.resolve(refresh()).finally(() => endLinkSearch(search))
    }, {
      readJob: async jobId => { const detail = await hubPoll<ApiAnswer<'getJobsById'>>(`/jobs/${jobId}`); details.set(jobId, detail); return detail },
      summarize: outcomes => lookupFeedback(search, details, outcomes)
    })
  }

  async function change(stores: readonly Store[], undo: boolean) {
    const done: Store[] = []
    let changed = 0
    try {
      for (const store of stores) for (const variantIds of parts(store.variantIds, perRequest)) {
        changed += (await post<ApiAnswer<'postPriceStockMonitorByConnectionIdLostLinksUnlink'>>(path(store.connectionId, undo ? 'unlink/undo' : 'unlink'), variantIds, undo ? 'lost-link-relink' : 'lost-link-unlink')).removed
        done.push({ ...store, variantIds })
      }
    } catch (error) {
      // The server passes over the ones already given back, so the same press may simply be repeated.
      if (undo) failed('Bağlantı Geri Alınamadı', error, () => { void change(stores, true) })
      else failed('Bağlantı Koparılamadı', error)
    }
    if (!done.length) return
    void refresh()
    if (!changed) tell('info', 'Değişen Bir Şey Yok', `${model}: varyantların ${name} bağlantısı bu arada değişmiş.`)
    else if (undo) tell('success', 'Bağlantı Geri Alındı', `${model}: ${count(changed)} varyantın ${name} bağlantısı eski durumuna döndü.`)
    else tell('success', 'Bağlantı Koparıldı', `${model}: ${count(changed)} varyantın ${name} bağlantısı koparıldı.`, () => { void change(done, true) })
  }

  async function match() {
    const [lost, notHeld, connections] = await Promise.all([lostStores(), lostStores(cutByLookup), openConnections()])
    if (!connections.length) throw new Error(`${name} bağlantısı kapalı ya da doğrulanmamış.`)
    const again = `${lost.length || notHeld.length ? 'Daha önce bulunamayanlar da yeniden sorulur. ' : ''}${lost.length ? `${cutNotice} ` : ''}`
    if (!await confirm({
      title: `${name} Eşleştirmesi Denensin mi?`, confirmLabel: 'Eşleştirmeyi Dene',
      message: <>
        <p>{`${model}: yalnız ${locative(name)} bağlı olmayan varyantlar aranır. ${again}Bağlı olanlara ve bağlantısını kendin kopardıklarına dokunulmaz.`}</p>
        <p>Bulunan varyantlar bağlanır{afterMatch[platformCode] ?? countedAsSent}</p>
      </>
    })) return
    await retry(lost, notHeld, connections.map(item => ({ connectionId: item.id, displayName: item.displayName, variantIds: ofModel })))
  }

  async function run() {
    try {
      if (action === 'match') { await match(); return onDone() }
      if (action === 'follow') {
        const left = leftLinkSearch()
        if (left) follow(left)
        return onDone()
      }
      const stores = await lostStores()
      const notHeld = action === 'retry' ? await lostStores(cutByLookup) : []
      const lost = stores.reduce((sum, store) => sum + store.variantIds.length, 0)
      if (!lost && !notHeld.length) {
        tell('info', 'Değişen Bir Şey Yok', action === 'relink' ? `${model}: ${name} bağlantısı koparılmış varyant kalmamış.` : `${model}: ${locative(name)} bulunamayan varyant kalmamış.`)
        void refresh()
      } else if (action === 'retry') await retry(stores, notHeld)
      else if (action === 'relink') await change(stores, true)
      else if (await confirm({
        title: `${name} Bağlantısı Koparılsın mı?`, confirmLabel: 'Bağlantıyı Kopar', destructive: true,
        message: <>
          <p>{`${model}: ${locative(name)} bulunamayan ${count(lost)} varyantın bağlantısı koparılır.`}</p>
          <p>Bu varyantlara {locative(name)} artık stok ve fiyat gönderilmez; gece kontrolü de onları kendiliğinden yeniden bağlamaz.</p>
          {sendsWholeModel.includes(platformCode) && <p>{name} modeli tek ürün olarak alır: modelin başka bir varyantını yayınlarsan kopardığın varyant da yeniden gidebilir.</p>}
          <p>Pazaryerindeki ilana dokunulmaz; ürün, varyantlar, stok ve fiyatlar panelde aynen kalır.</p>
          <p>Bildirimdeki Geri Al ile hemen, sonra da aynı menüdeki Bağlantıyı Geri Al ile geri bağlayabilirsin.</p>
        </>
      })) await change(stores, false)
    } catch (error) {
      failed(action === 'unlink' ? 'Bağlantı Koparılamadı' : action === 'relink' ? 'Bağlantı Geri Alınamadı' : 'Eşleştirme Denenemedi', error)
    }
    onDone()
  }
  // Once per press, also when React mounts twice (StrictMode).
  useEffect(() => {
    if (started.current) return
    started.current = true
    void run()
  })

  return confirmDialog
}
