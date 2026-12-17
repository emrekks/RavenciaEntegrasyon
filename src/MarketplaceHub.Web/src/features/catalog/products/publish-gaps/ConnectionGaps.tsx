import { UiIcon } from '../../../../shared/components'
import { GapSection, StoreName, type GapStore } from './GapParts'
import { count } from './gap-texts'
import type { FailedCheck, PublishGaps } from './gap-types'

// What stands before the gaps: a store's own connection (Shopify's permissions are given again in Entegrasyonlar) and what could not
// be read, of which nothing is known until it is.
export function ConnectionGaps({ gaps, stores, busy, onRetryStore, onRetryCheck }: {
  gaps: Pick<PublishGaps, 'connections' | 'checks'>
  stores: readonly GapStore[]
  busy: boolean
  onRetryStore: (connectionId: string) => void
  onRetryCheck: (check: FailedCheck) => void
}) {
  const storeOf = (id: string | null) => stores.find(store => store.id === id)
  return <GapSection title="Bağlantı ve Kontrol" total={gaps.connections.length + gaps.checks.length} hint="Giderilmeden o mağazanın öteki eksikleri bilinmez">
    {gaps.connections.map(gap => <div key={gap.key} className="pg-row pg-blocked" role="group" aria-label={gap.title}>
      <StoreName store={storeOf(gap.connectionId)} />
      <div className="pg-name"><strong>{gap.title}</strong><small>{gap.detail}</small></div>
      <div className="pg-actions">
        <button type="button" className="pg-button is-quiet" disabled={busy} onClick={() => onRetryStore(gap.connectionId)}>Yeniden Dene</button>
        <a className="pg-button" href="/integrations" target="_blank" rel="noreferrer">Entegrasyonları Aç<UiIcon name="externalLink" size={14} /></a>
      </div>
    </div>)}
    {gaps.checks.map(check => <div key={check.key} className="pg-row pg-blocked" role="group" aria-label={check.detail}>
      <StoreName store={storeOf(check.connectionId)} />
      <div className="pg-name"><strong>{check.categories.length ? `${check.categories.map(category => category.name).join(', ')} kontrol edilemedi` : `${count(check.productIds.length)} kayıt okunamadı`}</strong><small>{check.detail}</small></div>
      <div className="pg-actions"><button type="button" className="pg-button" disabled={busy} onClick={() => onRetryCheck(check)}>Yeniden Dene</button></div>
    </div>)}
  </GapSection>
}
