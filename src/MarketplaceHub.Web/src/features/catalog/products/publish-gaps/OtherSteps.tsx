import { UiIcon } from '../../../../shared/components'
import { count, codesText } from './gap-texts'
import type { ConnectionGap, FailedCheck, FieldMappingGap } from './gap-types'

// "Zorunlu Alanlar": a required field of the store's category no panel attribute is mapped to; "Alanı Eşle" opens the category fields
// window over this one, on that field.
export function FieldBody({ gaps, canSave, busy, onMapField }: { gaps: readonly FieldMappingGap[]; canSave: boolean; busy: boolean; onMapField: (gap: FieldMappingGap) => void }) {
  return <div className="pg-ptable">
    {gaps.map(gap => <div key={gap.key} className="pg-prow pg-field" role="group" aria-label={gap.fieldName}>
      <span className="pg-model-name"><span><b>{gap.fieldName}</b><small>{gap.categoryName} ({codesText(gap.models.map(model => model.code))})</small></span></span>
      <span className="pg-state"><span className="pg-dot" aria-hidden="true" />{gap.value ? `“${gap.value}” değeri eşlenmemiş` : gap.stale ? 'Alan eşlemesi güncel değil' : gap.absent ? 'Eşlendiği özellik bu kategoride yok' : 'Alan eşlenmemiş'}</span>
      <span className="pg-actions">{canSave && <button type="button" className="pg-button" disabled={busy} onClick={() => onMapField(gap)}>Alanı Eşle</button>}</span>
    </div>)}
    <div className="pg-step-save"><small>{canSave ? 'Alanı Eşle, kategorinin alanlarını bu pencerenin üstünde açar.' : 'Alan eşlemelerini yalnız sahip, yönetici ve operasyon rolleri kaydedebilir.'}</small></div>
  </div>
}

// What stands before the gaps: a store's own connection (Shopify's permissions are given again in Entegrasyonlar) and what could not be
// read, of which nothing is known until it is.
export function BlockedBody({ connections, checks, busy, canSave, onMapBrand, onRetryStore, onRetryCheck }: {
  connections: readonly ConnectionGap[]
  checks: readonly FailedCheck[]
  busy: boolean
  canSave: boolean
  onMapBrand: (gap: ConnectionGap) => void
  onRetryStore: (connectionId: string) => void
  onRetryCheck: (check: FailedCheck) => void
}) {
  return <div className="pg-ptable">
    {connections.map(gap => <div key={gap.key} className="pg-prow pg-blocked" role="group" aria-label={gap.title}>
      <span className="pg-model-name"><span><b>{gap.models ? codesText(gap.models.map(model => model.code)) : gap.title}</b><small>{gap.models ? `${gap.title}: ${gap.detail}` : gap.detail}</small></span></span>
      <span className="pg-actions">
        {gap.brandId && canSave && <button type="button" className="pg-button" disabled={busy} onClick={() => onMapBrand(gap)}>Marka Eşle</button>}
        <button type="button" className="pg-button" disabled={busy} onClick={() => onRetryStore(gap.connectionId)}>Yeniden Dene</button>
        {!gap.models && <a className="pg-button" href="/integrations" target="_blank" rel="noreferrer">Entegrasyonları Aç<UiIcon name="externalLink" size={14} /></a>}
      </span>
    </div>)}
    {checks.map(check => <div key={check.key} className="pg-prow pg-blocked" role="group" aria-label={check.detail}>
      <span className="pg-model-name"><span>
        <b>{check.categories.length ? `${check.categories.map(category => category.name).join(', ')} kontrol edilemedi` : `${count(check.productIds.length)} kayıt okunamadı`}</b>
        <small>{check.detail}</small>
      </span></span>
      <span className="pg-actions"><button type="button" className="pg-button" disabled={busy} onClick={() => onRetryCheck(check)}>Yeniden Dene</button></span>
    </div>)}
  </div>
}
