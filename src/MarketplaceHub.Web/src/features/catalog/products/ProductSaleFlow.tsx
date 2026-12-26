// Ürünler › opening and closing a product for sale on one marketplace, loaded when the owner presses it: a mark's menu asks here
// (preview, confirmation, request), the selection bar opens the bulk window, and both follow their jobs to what the marketplace's
// list then shows. The following goes on after this is closed.
import { useEffect, useRef, useState } from 'react'
import { hubPoll } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { useConfirmDialog } from '../../../shared/components'
import { useToastStack } from '../../../shared/components/toast-stack-context'
import { newIdempotencyKey } from '../../../shared/idempotency'
import { followJobOutcomes, locative, type FollowedJob, type FollowedJobDetail } from '../../../shared/job-outcome'
import { isRunningNote, jobOutcomeNotification, jobOutcomeToast, listInCalisanlar } from '../../../shared/job-outcome-notice'
import { appendNotification, notificationError } from '../../../shared/notifications'
import { lazyPage } from '../../../shared/lazy-page'
import { platformDisplayName } from '../../../shared/platform-names'
import { readSalePreview, requestSale, type QueuedSale } from './sale-api'
import { saleChanges, saleConfirmation, saleNothingText, saleOutcomeFeedback } from './sale-flow-text'
import { SaleStatusDialog } from './SaleStatusDialog'
import type { BulkScope } from './bulk-actions'
import type { LinkAction } from './PlatformLinkFlow'

/**
 * What was pressed: one model on one marketplace with a direction (asked here), or a selection or a row's model in the window, which
 * picks the marketplaces. close: the direction; left out (the row's İşlemler menu, a mark's Satış Durumunu Güncelle), the window lets
 * the owner choose it, on the mark's marketplace alone when a mark asked. link: the mark's Eşleştirmeyi Dene or Bağlantıyı Kopar instead.
 */
export type SaleIntent = { productIds: string[]; variantIds?: string[]; close?: boolean; link?: LinkAction; mark?: { model: string; platformCode: string }; scope?: BulkScope }

// Its own chunk: only a product a marketplace no longer finds needs it. The page's Suspense holds the moment it loads.
const PlatformLinkFlow = lazyPage(() => import('./PlatformLinkFlow').then(module => ({ default: module.PlatformLinkFlow })))

type FlowProps = { intent: SaleIntent; onDone: () => void; refresh: () => unknown }

export function ProductSaleFlow(props: FlowProps) {
  const { link, mark, productIds, variantIds } = props.intent
  return link && mark ? <PlatformLinkFlow model={mark.model} platformCode={mark.platformCode} productIds={productIds} variantIds={variantIds} action={link} onDone={props.onDone} refresh={props.refresh} /> : <SaleFlow {...props} />
}

function SaleFlow({ intent, onDone, refresh }: FlowProps) {
  const { productIds, mark } = intent
  const [confirm, confirmDialog] = useConfirmDialog()
  // A mark without a direction (its card's Satış Durumunu Güncelle) opens the window on its marketplace.
  const [windowOpen, setWindowOpen] = useState(!mark || intent.close === undefined)
  const asked = useRef(false)
  const stack = useToastStack()

  function follow(queued: readonly QueuedSale[], close: boolean) {
    const jobs: FollowedJob[] = queued.map(item => ({ jobId: item.jobId, platformName: item.store.displayName, what: `satışa ${close ? 'kapatma' : 'açma'} isteği`, label: item.label }))
    const details = new Map<string, FollowedJobDetail>()
    const only = queued.length === 1 ? queued[0].store : undefined
    const context = { operation: `Pazaryerinde Satışa ${close ? 'Kapat' : 'Aç'}`, platformCode: only?.platformCode, connectionId: only?.connectionId }
    const who = jobs.map(job => `${job.platformName}: ${job.label}`).join(', ')
    stack.show({ kind: 'info', title: `Satışa ${close ? 'Kapatma' : 'Açma'} Başladı`, message: `${who}. Sonuç gelince bildirilecek.`, durationMs: 6000 })
    // Çalışanlar lists them while they run: no "still running" note.
    listInCalisanlar(jobs)
    void followJobOutcomes(jobs, '', (feedback, interim) => {
      if (isRunningNote(feedback, interim)) return
      appendNotification(jobOutcomeNotification(feedback, interim, jobs, context))
      stack.show(jobOutcomeToast(feedback, interim))
      if (!interim) void refresh()
    }, {
      readJob: async jobId => { const detail = await hubPoll<ApiAnswer<'getJobsById'>>(`/jobs/${jobId}`); details.set(jobId, detail); return detail },
      summarize: outcomes => saleOutcomeFeedback(outcomes, jobs, details, close)
    })
  }

  // One model's mark: what the server says would change is what the confirmation asks, and only a yes sends it.
  async function ask({ model, platformCode }: NonNullable<SaleIntent['mark']>) {
    const close = intent.close ?? false
    const name = platformDisplayName(platformCode)
    const say = (kind: 'error' | 'info', message: string) =>
      stack.show({ kind, title: kind === 'info' ? 'Değişen Bir Şey Yok' : `${locative(name)} Satışa ${close ? 'Kapatılamadı' : 'Açılamadı'}`, message, durationMs: 6000 })
    try {
      const stores = (await readSalePreview(productIds)).connections.filter(store => store.platformCode === platformCode)
      if (stores.length > 1) return setWindowOpen(true)
      const [store] = stores
      if (!store?.ready) say('error', store?.notReadyReason ?? `${name} için bir mağaza bağlantısı yok.`)
      else if (!saleChanges(store, close)) say('info', `${model}: ${saleNothingText(store, close)}`)
      else {
        const question = saleConfirmation(model, store, close)
        if (await confirm({ title: question.title, confirmLabel: question.confirmLabel, destructive: close, message: <>{question.lines.map(line => <p key={line}>{line}</p>)}</> }))
          follow([{ jobId: (await requestSale(productIds, store, close, newIdempotencyKey())).jobId, store, label: model }], close)
      }
    } catch (error) {
      say('error', notificationError(error, 'İstek gönderilemedi.').message)
    }
    onDone()
  }
  // Once per press, also when React mounts twice (StrictMode).
  useEffect(() => {
    if (!mark || intent.close === undefined || asked.current) return
    asked.current = true
    void ask(mark)
  })

  return <>
    {confirmDialog}
    {windowOpen && <SaleStatusDialog productIds={productIds} close={intent.close} platformCode={mark?.platformCode} scope={intent.scope} onClose={onDone} onQueued={(queued, closed) => { follow(queued, closed); onDone() }} />}
  </>
}
