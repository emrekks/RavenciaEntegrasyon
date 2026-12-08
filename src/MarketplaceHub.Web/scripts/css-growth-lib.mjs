// The measures and the comparison of the CSS growth barrier (check-css-growth.mjs), kept free of file access so the barrier
// itself can be tested (src/styles/css-growth-guard.test.mjs).
import { createRequire } from 'node:module'

const postcss = createRequire(import.meta.url)('postcss')

/**
 * The old global stylesheets (ARC-015 / UX-007, O4): the design-round patch sheets, the shared design system and the
 * phone / tablet layers, all unlayered, whose cascade order is what makes them work. They are FROZEN: a line more than the baseline
 * records fails the check and the number only goes down. New CSS goes into its feature's folder, written inside an `@layer`
 * (the order is declared in src/styles/layer-order.css; a layered rule loses to every unlayered one, so a new rule never starts a specificity
 * contest with these sheets). tokens.css and motion.css are already layered by their import and stay out.
 */
export const frozenSheets = [
  'area-d', 'audit-products', 'design-cleanup', 'design-step2-filters', 'design-step2', 'design-step3-navigation', 'design-system', 'info-hover',
  'menus', 'notifications', 'one-row', 'orders-returns-invoices-audit', 'phone-sheets', 'phone-spacing', 'responsive', 'segments', 'tablet-catalog', 'tablet-ops',
].map(name => `src/styles/${name}.css`)

/** The lines of a stylesheet (a final newline ends the last line, it does not start another). */
export const lineCount = text => text.replace(/\r?\n$/, '').split(/\r?\n/).length

// At-rules that are not cascade rules of their own (nothing to layer).
const inert = new Set(['charset', 'import', 'namespace', 'font-face', 'keyframes', '-webkit-keyframes', 'property', 'font-feature-values', 'counter-style', 'view-transition', 'page'])

/**
 * The style rules of a stylesheet that sit outside every `@layer` (inside @media, @supports and @container too): the rules
 * that win over every layered rule. An `@layer name;` statement and a `@layer name { … }` block hold nothing unlayered.
 */
export function unlayeredRules(text) {
  let count = 0
  const walk = container => {
    for (const node of container.nodes ?? []) {
      if (node.type === 'rule') count += 1
      else if (node.type === 'atrule' && node.name !== 'layer' && !inert.has(node.name) && node.nodes) walk(node)
    }
  }
  walk(postcss.parse(text))
  return count
}

/** The stylesheets src/app.css imports straight into a layer (`@import './styles/tokens.css' layer(tokens);`), as src-relative paths. */
export function importedIntoLayers(appCss) {
  return new Set([...appCss.matchAll(/@import\s+['"]\.\/([^'"]+\.css)['"]\s+layer\(/g)].map(match => `src/${match[1]}`))
}

/** The counts of one stylesheet, comments left out. `layered`: the whole file is imported into a layer. */
export function countCss(text, { layered = false } = {}) {
  const code = text.replace(/\/\*[\s\S]*?\*\//g, '')
  return {
    important: (code.match(/!\s*important\b/gi) ?? []).length,
    // Every :root beyond the first in a chain is one specificity bump over an earlier rule (`:root:root:root` = 2), so
    // both a new chain and a longer one count.
    rootBumps: (code.match(/:root(?::root)+/g) ?? []).reduce((sum, chain) => sum + chain.split(':root').length - 2, 0),
    // The same class written two or more times in a row in one compound selector: every repeat beyond the first is one bump.
    classRepeats: [...code.matchAll(/\.(-?[_a-zA-Z][\w-]*)(?![\w-])(?:\.\1(?![\w-]))+/g)].reduce((sum, [chain]) => sum + chain.split('.').length - 2, 0),
    unlayered: layered ? 0 : unlayeredRules(text),
  }
}

/** The counts of every stylesheet, `{ 'src/x.css': { important, rootBumps, classRepeats, unlayered[, lines] } }`; frozen sheets also carry their line count. */
export function measureAll(files, layered = new Set()) {
  return Object.fromEntries(Object.entries(files)
    .map(([name, text]) => [name, frozenSheets.includes(name) ? { ...countCss(text, { layered: layered.has(name) }), lines: lineCount(text) } : countCss(text, { layered: layered.has(name) })])
    .sort(([a], [b]) => a.localeCompare(b)))
}

const labels = { important: '!important', rootBumps: ':root tekrarı', classRepeats: 'sınıf tekrarı', unlayered: 'katmansız kural', lines: 'satır' }

/**
 * Compares the counts with the baseline. A count above its baseline fails. `unlayered` is held only where it matters: for a
 * frozen sheet, and for a stylesheet the baseline does not know (a new file, which must be written inside an `@layer` from its
 * first line); the older feature stylesheets keep their number only as a record that may fall.
 */
export function compare(current, baseline) {
  const failures = []
  const lowered = []
  for (const [file, counts] of Object.entries(current)) {
    const known = baseline[file] !== undefined
    const allowed = { important: 0, rootBumps: 0, classRepeats: 0, lines: 0, unlayered: 0, ...baseline[file] }
    for (const measure of ['important', 'rootBumps', 'classRepeats', 'unlayered', 'lines']) {
      // Only the frozen sheets have a line count.
      if (counts[measure] === undefined) continue
      const held = measure !== 'unlayered' || frozenSheets.includes(file) || !known
      if (counts[measure] > allowed[measure] && held) {
        const why = measure === 'unlayered'
          ? (known ? 'dondurulmuş global sayfaya yeni kural eklenmez' : 'yeni CSS dosyası baştan @layer içinde yazılır (ör. @layer features { … })')
          : measure === 'lines' ? 'dondurulmuş global sayfa büyüyemez; yeni kural ilgili özelliğin CSS\'ine, @layer içinde' : 'kural !important, ek :root ya da tekrarlanan sınıf olmadan yazılır'
        failures.push(`${file}: ${labels[measure]} ${counts[measure]} > taban ${allowed[measure]} (${why})`)
      } else if (counts[measure] < allowed[measure]) lowered.push(`${file}: ${labels[measure]} ${counts[measure]} < taban ${allowed[measure]}`)
    }
  }
  return { failures, lowered }
}

/** What `--write-baseline` would RAISE (it may only lower): every held measure whose current count is above the recorded one. */
export function raises(current, baseline) {
  const found = []
  for (const [file, counts] of Object.entries(current)) {
    const recorded = { important: 0, rootBumps: 0, classRepeats: 0, lines: 0, unlayered: 0, ...baseline[file] }
    for (const measure of ['important', 'rootBumps', 'classRepeats', 'unlayered', 'lines']) {
      if (counts[measure] === undefined) continue
      // The record of a legacy file's unlayered rules may move either way (not held); everything else may only fall.
      if (measure === 'unlayered' && baseline[file] !== undefined && !frozenSheets.includes(file)) continue
      if (counts[measure] > recorded[measure]) found.push(`${file}: ${labels[measure]} ${recorded[measure]} -> ${counts[measure]}`)
    }
  }
  return found
}

/** The baseline to write: only files with something to record. */
export const recordable = current => Object.fromEntries(Object.entries(current).filter(([, counts]) => counts.important || counts.rootBumps || counts.classRepeats || counts.unlayered || counts.lines))
