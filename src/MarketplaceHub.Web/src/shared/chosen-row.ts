// A choice list cut at a row cap still draws the chosen row: at the top when the cap leaves it out. `chosen` is left
// undefined while a search narrows the list, which shows matches only.
export function chosenFirst<T>(rows: readonly T[], limit: number, chosen: T | undefined) {
  const listed = rows.slice(0, limit)
  const pinned = chosen !== undefined && !listed.includes(chosen) ? chosen : undefined
  return { shown: pinned === undefined ? listed : [pinned, ...listed], pinned }
}

// Brings the chosen row into its list by scrolling the list only, never the page. Usable as the list's ref.
export function showChosenRow(list: HTMLElement | null) {
  const row = list?.querySelector('[aria-selected="true"]')
  if (!list || !row) return
  const box = list.getBoundingClientRect()
  const at = row.getBoundingClientRect()
  if (at.top < box.top) list.scrollTop += at.top - box.top
  else if (at.bottom > box.bottom) list.scrollTop += at.bottom - box.bottom
}
