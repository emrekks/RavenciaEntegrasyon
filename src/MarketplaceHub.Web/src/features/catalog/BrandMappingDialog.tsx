import type { ApiAnswer } from '../../shared/api/api-answer'
import { useState } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { ApiRequestError, hubApi } from '../../shared/api'
import { queryKeys } from '../../shared/api/query-keys'
import { SearchInput, UiIcon } from '../../shared/components'
import { RrModal } from '../../shared/ui/rr-components'
import { useBrandReferenceLookup, useBrandReferenceSearch, useBrandReferenceSummary, type BrandReferenceItem } from '../marketplace/mappings/brand-reference'
import { mappingSaveErrorMessage } from '../marketplace/mappings/mapping-refresh'
import { saveBrandMapping } from './mapping-saves'
import './missing-value-mapping-dialog.css'

function brandListUnreadMessage(reason: unknown, platformName: string) {
  return reason instanceof ApiRequestError && reason.code === 'REFERENCE_SNAPSHOT_UNAVAILABLE'
    ? `${platformName} marka listesi henüz alınmamış. Eşleştirmeler sayfasının Marka Eşleme sekmesinden listeyi yenileyin.`
    : `${platformName} marka listesi okunamadı; birkaç dakika sonra pencereyi yeniden açın.`
}

// "Marka Eşle" over a publish window: the panel brand gets the store's brand the user picks, with Marka Eşleme's own search and
// save. Nothing is looked up or matched by name for the user (owner's rule); the list is only searched.
export function BrandMappingDialog({ connectionId, platformName, brandId, onClose, onSaved }: {
  connectionId: string
  platformName: string
  brandId: string
  onClose: () => void
  onSaved: (message: string) => void
}) {
  const client = useQueryClient()
  const brand = useQuery({
    queryKey: queryKeys.brands('one', brandId),
    queryFn: ({ signal }) => hubApi<ApiAnswer<'getCatalogBrandsById'>>(`/catalog/brands/${brandId}`, { signal }),
    staleTime: 60_000,
    retry: false
  })
  const saved = useQuery({
    queryKey: queryKeys.brandMapping(brandId, connectionId),
    queryFn: ({ signal }) => hubApi<ApiAnswer<'getMappingsBrandsByLocalId'> | null>(`/mappings/brands/${brandId}?connectionId=${encodeURIComponent(connectionId)}`, { signal }),
    retry: false
  })
  const list = useBrandReferenceSummary(connectionId)
  const [text, setText] = useState('')
  const [picked, setPicked] = useState<BrandReferenceItem | null>(null)
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState('')
  const search = useBrandReferenceSearch(connectionId, list.data, text, true)
  const savedId = saved.data?.externalId ?? ''
  const savedLookup = useBrandReferenceLookup(connectionId, list.data, savedId ? [savedId] : [])
  const savedBrand = savedLookup.byId.get(savedId)
  // A mapping kept from an earlier list is offered again as it was; saving it ties it to the current one.
  const choice = picked ?? savedBrand ?? null
  const options = [...(choice ? [choice] : []), ...search.items.filter(item => item.externalId !== choice?.externalId)]
  const brandName = brand.data?.name ?? 'Ürünün markası'

  async function save() {
    if (!list.data || !choice) return
    setSaving(true); setError('')
    try {
      await saveBrandMapping({ connectionId, brandId, snapshotId: list.data.snapshotId, externalId: choice.externalId, externalName: choice.name })
      await Promise.all([
        client.invalidateQueries({ queryKey: queryKeys.brandMapping(brandId, connectionId) }),
        client.invalidateQueries({ queryKey: queryKeys.brandMappings(connectionId) }),
        client.invalidateQueries({ queryKey: queryKeys.brandUnmapped(connectionId) }),
        client.invalidateQueries({ queryKey: queryKeys.publicationAttributeReadiness() })
      ])
      onSaved(`${brandName} markası ${platformName} markasıyla eşlendi.`)
      onClose()
    } catch (reason) {
      setError(mappingSaveErrorMessage(reason, 'Marka eşlemesi kaydedilemedi.'))
    } finally { setSaving(false) }
  }

  // Only the server's "no list yet" answer says the list was never fetched; any other failure is a failed read.
  const unread = saved.isError ? 'Kayıtlı marka eşlemesi okunamadı; pencereyi kapatıp yeniden açın.' : list.isError ? brandListUnreadMessage(list.error, platformName) : ''
  return <RrModal label="Marka Eşle" title="Marka Eşle" desc={`${brandName} markasının ${platformName} karşılığı; bu markanın tüm ürünleri için geçerli olur`} size="md" modalClass="brand-mapping-dialog" locked={saving} onClose={onClose}
    foot={<>
      <button type="button" className="rr-btn" onClick={onClose} disabled={saving}>Vazgeç</button>
      <button data-write type="button" className="rr-btn rr-primary" onClick={() => void save()} disabled={saving || !choice || saved.isPending || Boolean(unread)}>{saving ? 'Kaydediliyor…' : 'Eşlemeyi Kaydet'}</button>
    </>}>
    <div className={`missing-value-mapping-item${choice ? ' is-chosen' : ''}`}>
      <div className="missing-value-mapping-target"><span>Panel markası</span><strong>{brandName}</strong>
        <span className="missing-value-mapping-arrow" aria-hidden="true"><UiIcon name="arrowRight" size={14} /></span>
        {choice ? <em>{choice.name}</em> : <span className="missing-value-mapping-pending">{platformName} markası seçilmedi</span>}</div>
      {unread ? <p className="missing-value-mapping-state is-error">{unread}</p> : <>
        <SearchInput aria-label={`${platformName} markalarında ara`} value={text} onChange={event => setText(event.target.value)} onSearch={search.searchNow} placeholder="Marka adı veya marka no ara" />
        {options.length
          ? <div className="missing-value-mapping-candidates" role="group" aria-label={`${platformName} markaları`} aria-busy={search.searching}>{options.map(item => <button type="button" key={item.externalId}
            className={item.externalId === choice?.externalId ? 'is-chosen' : undefined} aria-pressed={item.externalId === choice?.externalId} onClick={() => setPicked(item)}>{item.name}</button>)}</div>
          : <p className="missing-value-mapping-state">{search.isError ? 'Marka listesi okunamadı. Yeniden deneyin.' : search.searching || list.isPending ? 'Aranıyor…' : 'Aramayla eşleşen marka bulunamadı.'}</p>}
      </>}
      {error && <p role="alert" className="missing-value-mapping-state is-error">{error}</p>}
    </div>
  </RrModal>
}
