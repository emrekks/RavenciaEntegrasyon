// The measures of the CSS growth barrier (check-css-growth.mjs), kept free of file access so the barrier itself can be tested
// (src/styles/css-growth-guard.test.mjs). What a count may be is decided in css-growth-rules.mjs, re-exported here.
import { createRequire } from 'node:module'
import { frozenSheets } from './css-growth-rules.mjs'

export { allowance, compare, frozenSheets, labels, lowerBaseline, measures, raises, shown } from './css-growth-rules.mjs'

const postcss = createRequire(import.meta.url)('postcss')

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

/**
 * What a frozen sheet sets: its declarations (`color: red` is one) and the selectors of its rules (`.a, .b { }` has two).
 * Comments and blank lines count for nothing, so a comment that explains a rule never fails the check.
 */
export function declarationsAndSelectors(text) {
  let declarations = 0
  let selectors = 0
  const root = postcss.parse(text)
  root.walkDecls(() => { declarations += 1 })
  root.walkRules(rule => { selectors += rule.selectors.length })
  return { declarations, selectors }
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

/**
 * The counts of every stylesheet, `{ 'src/x.css': { important, rootBumps, classRepeats, unlayered[, declarations, selectors] } }`;
 * the frozen sheets also carry their declarations and selectors.
 */
export function measureAll(files, layered = new Set()) {
  return Object.fromEntries(Object.entries(files)
    .map(([name, text]) => {
      const counts = countCss(text, { layered: layered.has(name) })
      return [name, frozenSheets.includes(name) ? { ...counts, ...declarationsAndSelectors(text) } : counts]
    })
    .sort(([a], [b]) => a.localeCompare(b)))
}
