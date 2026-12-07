// WEB-ALTYAPI-13: a growth barrier for the CSS, not a rewrite. Each CSS file under src may hold no more `!important`
// declarations and no more repeated-`:root` specificity bumps (`:root:root …`, written to outweigh an earlier override;
// each extra `:root` of a chain counts once) and no more repeated-class specificity bumps (`.rr-tbl.rr-tbl.rr-tbl`,
// `.rr.rr`: each repeat of a class beyond its first counts once; ARC-015 / UX-007)
// than css-growth-baseline.json records for it. The patch stylesheets named after a date or a task (design-step2*,
// design-step3-navigation, design-cleanup, one-row, area-d, audit-products, orders-returns-invoices-audit) also keep a
// line-count ceiling: a new screen fix goes to its feature's CSS, not into them, so they may only shrink.
// A fix that lowers a count lowers the baseline with it
// (`node scripts/check-css-growth.mjs --write-baseline`); the numbers only go down. A new file starts at zero.
//
//   node scripts/check-css-growth.mjs                  check (npm run check:css, run in CI after lint)
//   node scripts/check-css-growth.mjs --write-baseline record the current counts (only after lowering them)
import { readdirSync, readFileSync, writeFileSync } from 'node:fs'
import { join, relative } from 'node:path'

const root = process.cwd()
const sourceDirectory = join(root, 'src')
const baselineFile = join(root, 'scripts', 'css-growth-baseline.json')

function cssFiles(directory) {
  return readdirSync(directory, { withFileTypes: true }).flatMap(entry => {
    const full = join(directory, entry.name)
    if (entry.isDirectory()) return cssFiles(full)
    return entry.name.endsWith('.css') ? [full] : []
  })
}

/** The task-named patch stylesheets whose line count may only go down. */
export const patchStylesheet = /^src\/styles\/(design-step2[^/]*|design-step3-navigation|design-cleanup|one-row|area-d|audit-products|orders-returns-invoices-audit)\.css$/

/** The lines of a stylesheet (a final newline ends the last line, it does not start another). */
export const lineCount = text => text.replace(/\r?\n$/, '').split(/\r?\n/).length

/** The counts of one stylesheet, comments left out. */
export function countCss(text) {
  const code = text.replace(/\/\*[\s\S]*?\*\//g, '')
  return {
    important: (code.match(/!\s*important\b/gi) ?? []).length,
    // Every :root beyond the first in a chain is one specificity bump over an earlier rule (`:root:root:root` = 2), so
    // both a new chain and a longer one count.
    rootBumps: (code.match(/:root(?::root)+/g) ?? []).reduce((sum, chain) => sum + chain.split(':root').length - 2, 0),
    // The same class written two or more times in a row in one compound selector: every repeat beyond the first is one bump.
    classRepeats: [...code.matchAll(/\.(-?[_a-zA-Z][\w-]*)(?![\w-])(?:\.\1(?![\w-]))+/g)].reduce((sum, [chain]) => sum + chain.split('.').length - 2, 0),
  }
}

const current = Object.fromEntries(cssFiles(sourceDirectory)
  .map(file => {
    const name = relative(root, file).replace(/\\/g, '/')
    const text = readFileSync(file, 'utf8')
    return [name, patchStylesheet.test(name) ? { ...countCss(text), lines: lineCount(text) } : countCss(text)]
  })
  .sort(([a], [b]) => a.localeCompare(b)))

if (process.argv.includes('--write-baseline')) {
  const recorded = Object.fromEntries(Object.entries(current).filter(([, counts]) => counts.important || counts.rootBumps || counts.classRepeats || counts.lines))
  writeFileSync(baselineFile, `${JSON.stringify(recorded, null, 2)}\n`)
  console.log(`CSS tabanı yazıldı: ${Object.keys(recorded).length} dosya.`)
} else {
  const baseline = JSON.parse(readFileSync(baselineFile, 'utf8'))
  const failures = []
  const lowered = []
  const totals = { important: 0, rootBumps: 0, classRepeats: 0 }
  for (const [file, counts] of Object.entries(current)) {
    const allowed = { important: 0, rootBumps: 0, classRepeats: 0, lines: 0, ...baseline[file] }
    totals.important += counts.important
    totals.rootBumps += counts.rootBumps
    totals.classRepeats += counts.classRepeats
    for (const [measure, label] of [['important', '!important'], ['rootBumps', ':root tekrarı'], ['classRepeats', 'sınıf tekrarı'], ['lines', 'satır']]) {
      // Only the patch stylesheets have a line count.
      if (counts[measure] === undefined) continue
      if (counts[measure] > allowed[measure]) failures.push(`${file}: ${label} ${counts[measure]} > taban ${allowed[measure]}`)
      else if (counts[measure] < allowed[measure]) lowered.push(`${file}: ${label} ${counts[measure]} < taban ${allowed[measure]}`)
    }
  }
  console.log(`CSS büyüme kontrolü: ${Object.keys(current).length} dosya, ${totals.important} !important, ${totals.rootBumps} :root tekrarı, ${totals.classRepeats} sınıf tekrarı.`)
  if (lowered.length) console.log(`Taban düşürülebilir (node scripts/check-css-growth.mjs --write-baseline):\n${lowered.join('\n')}`)
  if (failures.length) {
    console.error(`CSS özgüllüğü büyüdü. Yeni kuralı !important, ek :root ya da tekrarlanan sınıf olmadan, ilgili özellik CSS'ine yazın (tarih/iş adlı yama dosyalarına satır eklenmez):\n${failures.join('\n')}`)
    process.exitCode = 1
  }
}
