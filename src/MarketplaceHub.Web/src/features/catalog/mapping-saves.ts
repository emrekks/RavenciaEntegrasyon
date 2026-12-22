import type { ApiAnswer } from '../../shared/api/api-answer'
import { hubApi } from '../../shared/api'

// Saving a category or value mapping from a publish screen: the same two requests as the Eşleştirmeler page, used by
// "Kategori Eşle", "Eksik Değer Eşlemeleri" and the bulk window's "Eksikleri Gider". The version is read right before the save, so a
// mapping changed meanwhile is updated from its current version. Nothing goes to a marketplace; the server only queues the read of
// a newly mapped category's fields and value lists (ReferenceDataService.UpsertMappingAsync).
export type SavedCategoryMapping = { externalId: string; version: number; status?: string; snapshotId?: string }
type ValueMapping = ApiAnswer<'getMappingsAttributeValues'>[number]

const ifMatch = (mapping: { version: number } | null | undefined): Record<string, string> => mapping ? { 'If-Match': `"v${mapping.version}"` } : {}

export async function saveCategoryMapping({ connectionId, categoryId, snapshotId, externalId }: { connectionId: string; categoryId: string; snapshotId: string; externalId: string }) {
  const current = await hubApi<SavedCategoryMapping | null>(`/mappings/categories/${categoryId}?connectionId=${encodeURIComponent(connectionId)}`)
  await hubApi(`/mappings/categories/${categoryId}`, { method: 'PUT', headers: ifMatch(current), body: JSON.stringify({ connectionId, snapshotId, externalId, status: 'VERIFIED' }) })
}

// `updateTemplate`: the choice also serves the store's other categories with that field.
export async function saveAttributeValueMapping({ connectionId, scope, snapshotId, localValueId, externalId }: { connectionId: string; scope: string; snapshotId: string; localValueId: string; externalId: string }) {
  const existing = (await hubApi<ValueMapping[]>(`/mappings/attribute-values?connectionId=${encodeURIComponent(connectionId)}&scopeExternalId=${encodeURIComponent(scope)}`))
    .find(mapping => mapping.localId === localValueId && mapping.externalId === externalId)
  await hubApi(`/mappings/attribute-values/${localValueId}`, {
    method: 'PUT',
    headers: ifMatch(existing),
    body: JSON.stringify({ connectionId, snapshotId, scopeExternalId: scope, externalId, status: 'VERIFIED', updateTemplate: true })
  })
}

// The panel brand's counterpart on a store that takes a brand id (Trendyol, Pazarama), as Eşleştirmeler › Marka Eşleme saves it:
// `externalName` is the name the user saw, so the server refuses the save when the store's list changed it since.
export async function saveBrandMapping({ connectionId, brandId, snapshotId, externalId, externalName }: { connectionId: string; brandId: string; snapshotId: string; externalId: string; externalName: string }) {
  const current = await hubApi<ApiAnswer<'getMappingsBrandsByLocalId'>>(`/mappings/brands/${brandId}?connectionId=${encodeURIComponent(connectionId)}`)
  await hubApi(`/mappings/brands/${brandId}`, { method: 'PUT', headers: ifMatch(current), body: JSON.stringify({ connectionId, snapshotId, externalId, externalName, status: 'VERIFIED' }) })
}
