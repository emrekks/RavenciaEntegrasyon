import type { BulkConnectionReadiness, BulkProductReadiness } from '../features/catalog/products/bulk-publish-readiness'
import { summarizeConnectionReadiness } from '../features/catalog/products/bulk-publish-readiness'

// Test data of "Eksikleri Gider": one checked record on a store, and the stores' readiness as the window's check hands it over.
export function entry(productId: string, model: string, overrides: Partial<BulkProductReadiness> = {}): BulkProductReadiness {
  const own = { productId, title: `${model} ${productId}`, skipped: false, issues: [], fixes: [], model: { key: model, code: model }, categoryId: 'bluz', categoryName: 'Bluz', categoryScope: '10', categoryScopeName: 'Kadın Bluz', ...overrides }
  const blocked = own.categoryMapping || own.checkError || own.unread || own.fetchingList || own.productGaps?.length || own.connectionGaps?.length || own.mappingIssues?.length
  return { ...own, issues: blocked ? [{ attribute: 'x', detail: 'x' }] : [], fixes: own.mappingIssues?.flatMap(issue => issue.fix ?? []) ?? [] }
}

export const readinessOf = (stores: Record<string, BulkProductReadiness[]>): Map<string, BulkConnectionReadiness> => new Map(Object.entries(stores).map(([id, entries]) => [id, summarizeConnectionReadiness(entries)]))

export const unmapped = { categoryMapping: 'missing' as const, categoryScope: undefined, categoryScopeName: undefined }
export const missingValue = (localValueId: string, valueLabel: string, externalAttributeId = 'beden', state: 'values' | 'stale' = 'values') => ({
  attribute: 'Beden', detail: `“${valueLabel}” için değer eşlemesi yok.`, state, externalAttributeId, localValueId, fix: { externalAttributeId, attributeName: 'Beden', localValueId, valueLabel }
})
export const emptyMaterial = { field: 'attribute:a-mat', label: 'Materyal', problem: 'empty' as const, detail: 'Materyal zorunludur.' }
