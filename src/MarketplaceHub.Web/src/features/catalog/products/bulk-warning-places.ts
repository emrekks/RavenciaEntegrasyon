import { mappingFocusItems, type MappingFocusItem } from '../../marketplace/mappings/mapping-focus'
import { mappingFixOf } from '../mapping-fix'
import type { PublicationAttributeIssue } from '../publication-attribute-readiness'
import type { BulkConnectionReadiness } from './bulk-publish-readiness'

// One panel category of the selection in which a store field goes without a value: the category fields window opens on it.
export type WarningPlace = { categoryId: string; categoryName: string; storeCategory?: string; externalAttributeId: string; fieldName?: string; detail: string; models: string[]; items: MappingFocusItem[] }

/** The categories a warning (Kol Tipi) is about, each once, however many of the selected products have it. */
export function warningPlaces(readiness: BulkConnectionReadiness | null, platformCode: string, attribute: string): WarningPlace[] {
  const places = new Map<string, WarningPlace>()
  const issues = new Map<string, { required: PublicationAttributeIssue[]; optional: PublicationAttributeIssue[] }>()
  for (const entry of readiness?.entries ?? []) {
    if (entry.skipped || !entry.categoryId) continue
    const own = issues.get(entry.categoryId) ?? { required: [], optional: [] }
    own.required.push(...entry.mappingIssues ?? [])
    own.optional.push(...(entry.warnings ?? []).map(warning => warning.issue))
    issues.set(entry.categoryId, own)
    for (const { issue } of entry.warnings ?? []) {
      if (issue.attribute !== attribute) continue
      const fix = mappingFixOf(issue, { platformCode, categoryId: entry.categoryId, categoryScope: entry.categoryScope })
      if (fix.kind !== 'fields') continue
      const place = places.get(entry.categoryId) ?? {
        categoryId: entry.categoryId, categoryName: entry.categoryName || 'Kategori', storeCategory: entry.categoryScopeName,
        externalAttributeId: fix.externalAttributeId, fieldName: issue.fieldName, detail: issue.detail, models: [], items: []
      }
      if (!place.models.includes(entry.model.code)) place.models.push(entry.model.code)
      places.set(entry.categoryId, place)
    }
  }
  return [...places.values()].map(place => ({ ...place, items: mappingFocusItems(issues.get(place.categoryId)!.required, issues.get(place.categoryId)!.optional) }))
}
