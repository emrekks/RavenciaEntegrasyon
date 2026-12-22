// Which of a marketplace's same-named values a panel value takes. Marketplaces list one name more than once (22 Dec 2026, live:
// N11 "Uzun Kol" 4258418 and "Uzun kol" 8855331, Pazarama "MINT" / "Mint", Hepsiburada "Pembe" / "Pembe       "), so a name never
// decides alone, and a name listed twice is never a reason to leave the value unmapped. In this order: the value it is already
// mapped to; the one written exactly like it; the one the store already uses for the field; one without stray spaces; the lowest
// id, so every run gives the same answer. The server applies the same order (SameNamedReference.cs).
export type NamedValue = { externalId: string; name: string }

export type SameNameContext = {
  /** The marketplace values each panel value is already mapped to, by panel value id. */
  saved?: ReadonlyMap<string, ReadonlySet<string>>
  /** The marketplace values the store already uses for this field, in any category. */
  used?: ReadonlySet<string>
}

const wholeNumber = /^\d+$/

export function compareExternalIds(left: string, right: string) {
  if (left === right) return 0
  if (wholeNumber.test(left) && wholeNumber.test(right)) {
    const difference = BigInt(left) - BigInt(right)
    if (difference) return difference < 0n ? -1 : 1
  }
  return left < right ? -1 : 1
}

const isCleanlyWritten = (name: string) => name === name.trim() && !/\s{2,}/.test(name)

// Sorts same-named values, the one to take first.
export function compareSameNamed(label: string, saved?: ReadonlySet<string>, used?: ReadonlySet<string>) {
  const written = label.trim()
  const ranks: Array<(value: NamedValue) => boolean> = [
    value => saved?.has(value.externalId) === true,
    value => value.name.trim() === written,
    value => used?.has(value.externalId) === true,
    value => isCleanlyWritten(value.name)
  ]
  return (left: NamedValue, right: NamedValue) => {
    for (const holds of ranks) {
      const difference = Number(holds(right)) - Number(holds(left))
      if (difference) return difference
    }
    return compareExternalIds(left.externalId, right.externalId)
  }
}

// The value to take, and whether the store's own use (`used`) decides between several of them.
export function pickSameNamed<T extends NamedValue>(label: string, candidates: readonly T[], saved?: ReadonlySet<string>, used?: ReadonlySet<string>): { value: T | undefined; usageDecides: boolean } {
  const value = [...candidates].sort(compareSameNamed(label, saved, used))[0]
  if (!value || saved?.has(value.externalId)) return { value, usageDecides: false }
  const exact = candidates.filter(candidate => candidate.name.trim() === label.trim())
  const open = exact.length ? exact : candidates
  return { value, usageDecides: new Set(open.map(candidate => candidate.externalId)).size > 1 }
}
