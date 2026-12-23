// One gap of a publish card: pressing it opens its fix (`onRun`: the category fields window, a category mapping, a new
// check) or goes to the page that fixes it (`href`); a gap with neither is only information. `values`: the panel values a
// value-mapping gap is about (the colours Web Color has no value for).
// `tip`: what else its accessible name says besides the values (see attributeIssueTip). `leaves`: its fix goes to another
// place of the page, so the popover closes behind it.
export type PublishIssueRow = { key: string; title: string; detail: string; href?: string; onRun?: () => void; leaves?: boolean; values?: string[]; tip?: string[] }

// The badge's popover shows one chip per title: gaps with the same title (two values of one field) share it, their details
// joined for the screen reader and their values listed together; a title already among the required gaps
// is left out of the optional ones.
export function publishIssueChips(rows: readonly PublishIssueRow[], optionalRows: readonly PublishIssueRow[]) {
  const group = (items: readonly PublishIssueRow[], skip: ReadonlySet<string>) => {
    const chips = new Map<string, PublishIssueRow>()
    // What each chip already says, so a finding is joined once: after a sentence a space, else a comma.
    const details = new Map<PublishIssueRow, Set<string>>()
    const said = (chip: PublishIssueRow) => { const seen = details.get(chip) ?? new Set(chip.detail ? [chip.detail] : []); details.set(chip, seen); return seen }
    for (const row of items) {
      if (skip.has(row.title)) continue
      const chip = chips.get(row.title)
      if (!chip) { chips.set(row.title, { ...row, values: row.values ? [...row.values] : undefined, tip: row.tip ? [...row.tip] : undefined }); continue }
      if (row.detail && !said(chip).has(row.detail)) chip.detail = chip.detail ? `${chip.detail}${/[.!?]$/.test(chip.detail) ? ' ' : ', '}${row.detail}` : row.detail
      for (const value of row.values ?? []) if (!chip.values?.includes(value)) chip.values = [...(chip.values ?? []), value]
      for (const line of row.tip ?? []) if (!chip.tip?.includes(line)) chip.tip = [...(chip.tip ?? []), line]
      if (!chip.onRun && !chip.href) { chip.onRun = row.onRun; chip.href = row.href }
    }
    return [...chips.values()]
  }
  const required = group(rows, new Set())
  return { required, optional: group(optionalRows, new Set(required.map(row => row.title))) }
}

// What a left-out value's warning adds (a value of an optional field the publication leaves out instead of refusing the card).
export const leftOutValueText = 'Alan zorunlu değil; eşlenene kadar bu değer gönderilmez.'

// What a mapping gap's accessible name says besides its title, read from the publish check's own finding (the single source the window also
// reads): a field with no mapping, a mapping on an older list, a product with no value, or the gap's own words; a value the publication
// leaves out says so.
export function attributeIssueTip(issue: { attribute: string; detail: string; state?: string; panelAttribute?: string; fieldName?: string; leftOut?: boolean }): string[] {
  if (issue.leftOut) return [...(issue.state === 'stale' ? ['Eşleme eski değer listesine göre, yeniden eşlenmeli'] : []), leftOutValueText]
  const field = issue.fieldName ?? issue.attribute
  switch (issue.state) {
    case 'unmapped': return [`${field} eşlenmemiş`, ...(issue.panelAttribute && issue.panelAttribute !== field ? [`Eşlenebilecek panel özelliği: ${issue.panelAttribute}`] : issue.panelAttribute ? ['Aynı adlı panel özelliğiyle eşlenebilir'] : [])]
    case 'stale': return ['Eşleme eski kategori listesine göre, yeniden doğrulanmalı', ...(issue.panelAttribute ? [`Kayıtlı panel özelliği: ${issue.panelAttribute}`] : [])]
    case 'no-value': return [`${issue.attribute} için üründe değer seçilmemiş`]
    case 'values': return []
    default: return [issue.detail]
  }
}

// What a chip's accessible name says after its title (the chip shows no tooltip): the values still without a marketplace value, then its other lines (its detail when it has
// none).
export function publishIssueTipLines(row: PublishIssueRow) {
  const lines = [...(row.values?.length ? [`Eşlenmemiş değerler: ${row.values.join(', ')}`] : []), ...(row.tip ?? [])]
  return lines.length ? lines : row.detail ? [row.detail] : []
}

// The chip's text is the field's name only ("Kalınlık", "Web Color"); the values without a marketplace value are said
// by its accessible name only.
export function publishIssueChipText(row: PublishIssueRow) {
  return row.title
}
