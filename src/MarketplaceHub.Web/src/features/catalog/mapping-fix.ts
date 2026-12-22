import { attributeMappingPlatform } from '../marketplace/mappings/mapping-focus'
import type { PublicationAttributeIssue } from './publication-attribute-readiness'

// Where a mapping gap of a publish window is fixed, decided once for every window (the editor's step, a product's popup, the bulk
// window; owner, 22 Dec 2026: the bulk window sent him to another tab where the single one opened a window): the store's category
// fields on the gap's own field, else the missing values. Only a store with neither falls back to the mappings page.
export type MappingFix = { kind: 'fields'; externalAttributeId: string } | { kind: 'values' } | { kind: 'page'; href: string }

export function mappingFixOf(issue: Pick<PublicationAttributeIssue, 'externalAttributeId' | 'fix'>, place: { platformCode: string; categoryId?: string; categoryScope?: string }): MappingFix {
  if (issue.externalAttributeId && place.categoryId && attributeMappingPlatform(place.platformCode)) return { kind: 'fields', externalAttributeId: issue.externalAttributeId }
  return issue.fix && place.categoryScope ? { kind: 'values' } : { kind: 'page', href: '/mappings/categories' }
}
