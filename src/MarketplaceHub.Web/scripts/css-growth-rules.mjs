// The rules of the CSS growth barrier in one place, used alike by the check (check-css-growth.mjs), the baseline writer
// (check-css-growth.mjs --write-baseline) and Validate's raise gate (.claude/scripts/baseline-raise-gate.sh), so the three
// read a number of css-growth-baseline.json the same way. No packages: the ops job imports it without npm ci. The counting
// itself (postcss) is in css-growth-lib.mjs.
//
// What a baseline entry allows a file (`allowance`):
//   - every file: no more `!important`, repeated-`:root` bumps and repeated-class bumps than its entry records (0 without one);
//   - a frozen global sheet (`frozenSheets`): no more unlayered rules, declarations and selectors than recorded. Declarations and
//     selectors, not lines: a comment that explains a rule is free, a new value or a selector added to an old rule is not;
//   - a file without an entry (a new file): no rule outside an `@layer`;
//   - an older feature stylesheet marked `"legacy": true`: its unlayered rules are not counted at all (ARC-015 moves them into
//     layers file by file). They used to be recorded as a number that was never held, so the writer raised it with every branch
//     and the gate stopped those branches for numbers they had not changed. Once such a file holds no unlayered rule, the writer
//     drops its mark and the file is held at 0 like a new one.
// The writer only lowers (`lowerBaseline`): it never adds a file, a mark or a higher number. A raise is written by hand, with its
// reason in a file under .claude/scripts/baseline-raises/, which the gate demands (`raises`).

/**
 * The old global stylesheets (ARC-015 / UX-007, O4): the design-round patch sheets, the shared design system and the phone /
 * tablet layers, all unlayered, whose cascade order is what makes them work. They are FROZEN. New CSS goes into its feature's
 * folder, written inside an `@layer` (the order is declared in src/styles/layer-order.css; a layered rule loses to every
 * unlayered one, so a new rule never starts a specificity contest with these sheets). tokens.css and motion.css are already
 * layered by their import and stay out.
 */
export const frozenSheets = [
  'area-d', 'audit-products', 'design-cleanup', 'design-step2-filters', 'design-step2', 'design-step3-navigation', 'design-system', 'info-hover',
  'menus', 'notifications', 'one-row', 'orders-returns-invoices-audit', 'phone-sheets', 'phone-spacing', 'responsive', 'segments', 'tablet-catalog', 'tablet-ops',
].map(name => `src/styles/${name}.css`)

/** Held for every file. */
export const everyFileMeasures = ['important', 'rootBumps', 'classRepeats']
/** Held for the frozen sheets only (unlayered also for a file without an entry, at 0). */
export const frozenMeasures = ['unlayered', 'declarations', 'selectors']
export const measures = [...everyFileMeasures, ...frozenMeasures]
export const labels = { important: '!important', rootBumps: ':root tekrarı', classRepeats: 'sınıf tekrarı', unlayered: 'katmansız kural', declarations: 'bildirim', selectors: 'seçici' }

const isFrozen = file => frozenSheets.includes(file)

/**
 * An entry as the current rules read it. The format before 19 Dec 2026 recorded `lines` for a frozen sheet (no declaration or
 * selector ceiling then) and an `unlayered` number for every other known file (a record that was never held): both are read
 * for what they allowed, so the gate can compare a baseline of that format with one of this format.
 */
function readEntry(file, entry) {
  if (!entry) return undefined
  if (isFrozen(file) && entry.lines !== undefined && entry.declarations === undefined) return { ...entry, declarations: Infinity, selectors: Infinity }
  if (!isFrozen(file) && typeof entry.unlayered === 'number' && entry.legacy === undefined) return { ...entry, legacy: true }
  return entry
}

/** The most each measure may count in a file, given its baseline entry; Infinity: not held. */
export function allowance(file, rawEntry) {
  const entry = readEntry(file, rawEntry)
  const recorded = measure => (typeof entry?.[measure] === 'number' ? entry[measure] : 0)
  const allowed = Object.fromEntries(everyFileMeasures.map(measure => [measure, recorded(measure)]))
  if (isFrozen(file)) for (const measure of frozenMeasures) allowed[measure] = recorded(measure)
  else Object.assign(allowed, { unlayered: entry?.legacy === true ? Infinity : 0, declarations: Infinity, selectors: Infinity })
  return allowed
}

const why = (file, measure, known) => {
  if (measure === 'unlayered') return isFrozen(file) ? 'dondurulmuş global sayfaya yeni kural eklenmez' : known ? 'katmana alınmış dosyaya katmansız kural dönmez' : 'yeni CSS dosyası baştan @layer içinde yazılır (ör. @layer features { … })'
  if (measure === 'declarations' || measure === 'selectors') return 'dondurulmuş global sayfa büyüyemez; yeni kural ilgili özelliğin CSS\'ine, @layer içinde'
  return 'kural !important, ek :root ya da tekrarlanan sınıf olmadan yazılır'
}

/**
 * The check: every count above what its file's entry allows fails; a count below it, a legacy file with no unlayered rule left
 * and an entry whose file is gone are reported as a baseline that can be lowered (--write-baseline).
 * @param {Record<string, Record<string, number>>} current  the counts of every stylesheet (css-growth-lib.mjs measureAll)
 * @param {Record<string, object>} baseline  css-growth-baseline.json
 */
export function compare(current, baseline) {
  const failures = []
  const lowered = []
  for (const [file, counts] of Object.entries(current)) {
    const allowed = allowance(file, baseline[file])
    for (const measure of measures) {
      if (counts[measure] === undefined || allowed[measure] === Infinity) continue
      if (counts[measure] > allowed[measure]) failures.push(`${file}: ${labels[measure]} ${counts[measure]} > taban ${allowed[measure]} (${why(file, measure, baseline[file] !== undefined)})`)
      else if (counts[measure] < allowed[measure]) lowered.push(`${file}: ${labels[measure]} ${counts[measure]} < taban ${allowed[measure]}`)
    }
    if (allowed.unlayered === Infinity && counts.unlayered === 0) lowered.push(`${file}: katmansız kural kalmadı, eski dosya işareti (legacy) kalkar`)
  }
  for (const file of Object.keys(baseline)) if (!current[file]) lowered.push(`${file}: dosya yok, kaydı kalkar`)
  return { failures, lowered }
}

/**
 * The baseline --write-baseline writes: for every file the baseline knows and that still exists, each held measure at the lower
 * of its recorded and its current count; the legacy mark only while the file still holds an unlayered rule. A file the baseline
 * does not know is never added, so a count can only go down.
 */
export function lowerBaseline(current, baseline) {
  const next = {}
  for (const file of Object.keys(baseline).sort((a, b) => a.localeCompare(b))) {
    const counts = current[file]
    if (!counts) continue
    const allowed = allowance(file, baseline[file])
    const entry = {}
    // A frozen sheet's ceiling that the old format did not hold (Infinity) is recorded at the current count.
    for (const measure of isFrozen(file) ? measures : everyFileMeasures) if (counts[measure] !== undefined) entry[measure] = Math.min(allowed[measure], counts[measure])
    if (allowed.unlayered === Infinity && counts.unlayered > 0) entry.legacy = true
    if (Object.values(entry).some(value => value !== 0)) next[file] = entry
  }
  return next
}

/** How a raise names an allowance: a number, or "unheld" for a measure that is no longer counted. */
export const shown = value => (value === Infinity ? 'unheld' : value)

/**
 * The raises between two baselines (the gate: main's and the branch's): every measure a file may count more of after than before
 * (a file new to the baseline counts from its new-file allowance, so recording it at all, or marking it legacy, is a raise).
 * @returns {{ file: string, metric: string, from: number | 'unheld', to: number | 'unheld' }[]}
 */
export function raises(before, after) {
  const found = []
  for (const file of Object.keys(after).sort((a, b) => a.localeCompare(b))) {
    const was = allowance(file, before[file])
    const now = allowance(file, after[file])
    for (const measure of measures) if (now[measure] > was[measure]) found.push({ file, metric: measure, from: shown(was[measure]), to: shown(now[measure]) })
  }
  return found
}
