export type VariantOptionFilterGroup = {
  id: string
  values: Array<{ id: string; value: string }>
}

export type VariantOptionFilterSelections = Record<string, string[]>

export function filterVariantsByOptions<T, G extends VariantOptionFilterGroup>(
  rows: T[],
  groups: G[],
  selections: VariantOptionFilterSelections,
  matchesValue: (row: T, group: G, value: { id: string; value: string }) => boolean
) {
  return rows.filter(row => groups.every(group => {
    const selectedValueIds = selections[group.id] ?? []
    return selectedValueIds.length === 0
      || group.values.some(value => selectedValueIds.includes(value.id) && matchesValue(row, group, value))
  }))
}

