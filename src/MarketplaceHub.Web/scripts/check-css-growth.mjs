// WEB-ALTYAPI-13 / ARC-015 / UX-007: a growth barrier for the CSS, not a rewrite. Each CSS file under src may hold no more
// `!important` declarations, no more repeated-`:root` specificity bumps (`:root:root …`, written to outweigh an earlier
// override; each extra `:root` of a chain counts once) and no more repeated-class specificity bumps (`.rr-tbl.rr-tbl.rr-tbl`,
// `.rr.rr`: each repeat of a class beyond its first counts once) than css-growth-baseline.json records for it.
// New CSS is written inside an `@layer` (the order is declared in src/styles/layer-order.css) and the old global stylesheets are frozen
// (css-growth-lib.mjs, `frozenSheets`):
//   - a frozen sheet keeps a line ceiling and may not gain a rule: a screen fix goes to its feature's CSS, so the sheets may only shrink;
//   - a CSS file the baseline does not know (a new file) must hold no rule outside an `@layer`;
//   - the older feature stylesheets keep their count of unlayered rules only as a record that falls as they are migrated.
// A fix that lowers a count lowers the baseline with it (`node scripts/check-css-growth.mjs --write-baseline`, which refuses to
// raise any number: `--allow-raise` is for a person who has decided to start a new measure, and every raise needs an entry with
// its reason in css-baseline-raises.json, which Validate's ops job checks: .claude/scripts/css-baseline-raise-gate.sh); the numbers only go down.
//
//   node scripts/check-css-growth.mjs                  check (npm run check:css, run in CI after lint)
//   node scripts/check-css-growth.mjs --write-baseline record the current counts (only after lowering them)
import { readdirSync, readFileSync, writeFileSync } from 'node:fs'
import { join, relative } from 'node:path'
import { compare, importedIntoLayers, measureAll, raises, recordable } from './css-growth-lib.mjs'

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

const files = Object.fromEntries(cssFiles(sourceDirectory).map(file => [relative(root, file).replace(/\\/g, '/'), readFileSync(file, 'utf8')]))
const current = measureAll(files, importedIntoLayers(files['src/app.css'] ?? ''))
const baseline = JSON.parse(readFileSync(baselineFile, 'utf8'))

if (process.argv.includes('--write-baseline')) {
  const raised = raises(current, baseline)
  if (raised.length && !process.argv.includes('--allow-raise')) {
    console.error(`CSS tabanı yalnız düşer; şunlar artardı, taban yazılmadı:\n${raised.join('\n')}`)
    process.exit(1)
  }
  const recorded = recordable(current)
  writeFileSync(baselineFile, `${JSON.stringify(recorded, null, 2)}\n`)
  console.log(`CSS tabanı yazıldı: ${Object.keys(recorded).length} dosya.`)
} else {
  const { failures, lowered } = compare(current, baseline)
  const totals = Object.values(current).reduce((sum, counts) => ({ important: sum.important + counts.important, rootBumps: sum.rootBumps + counts.rootBumps, classRepeats: sum.classRepeats + counts.classRepeats, unlayered: sum.unlayered + counts.unlayered }), { important: 0, rootBumps: 0, classRepeats: 0, unlayered: 0 })
  console.log(`CSS büyüme kontrolü: ${Object.keys(current).length} dosya, ${totals.important} !important, ${totals.rootBumps} :root tekrarı, ${totals.classRepeats} sınıf tekrarı, ${totals.unlayered} katmansız kural.`)
  if (lowered.length) console.log(`Taban düşürülebilir (node scripts/check-css-growth.mjs --write-baseline):\n${lowered.join('\n')}`)
  if (failures.length) {
    console.error(`CSS özgüllüğü ya da dondurulmuş sayfalar büyüdü. Yeni kuralı !important, ek :root ya da tekrarlanan sınıf olmadan, ilgili özelliğin CSS'ine ve @layer içinde yazın (tarih/iş adlı ve dondurulmuş global sayfalara satır eklenmez):\n${failures.join('\n')}`)
    process.exitCode = 1
  }
}
