// WEB-ALTYAPI-13 / ARC-015 / UX-007: a growth barrier for the CSS, not a rewrite. Each CSS file under src may hold no more
// `!important` declarations, no more repeated-`:root` specificity bumps (`:root:root …`, written to outweigh an earlier
// override; each extra `:root` of a chain counts once) and no more repeated-class specificity bumps (`.rr-tbl.rr-tbl.rr-tbl`,
// `.rr.rr`: each repeat of a class beyond its first counts once) than css-growth-baseline.json records for it.
// New CSS is written inside an `@layer` (the order is declared in src/styles/layer-order.css) and the old global stylesheets are
// frozen. What a number allows is decided in one place, css-growth-rules.mjs, which this check, the baseline writer below and
// Validate's raise gate (.claude/scripts/baseline-raise-gate.sh) all read:
//   - a frozen sheet may not gain an unlayered rule, a declaration or a selector (comments are free);
//   - a CSS file the baseline does not know (a new file) must hold no rule outside an `@layer`;
//   - an older feature stylesheet marked legacy keeps no count of its unlayered rules (they are moved into layers file by file).
// A fix that lowers a count lowers the baseline with it (`--write-baseline`). The writer only ever lowers: each recorded number
// becomes the lower of itself and the current count, and no file or legacy mark is added. A raise is a hand edit with an entry
// and its reason in a file under .claude/scripts/baseline-raises/, which Validate's ops job demands.
//
//   node scripts/check-css-growth.mjs                  check (npm run check:css, run in CI after lint)
//   node scripts/check-css-growth.mjs --write-baseline record the counts that went down (never one that went up)
import { readdirSync, readFileSync, writeFileSync } from 'node:fs'
import { join, relative } from 'node:path'
import { compare, importedIntoLayers, lowerBaseline, measureAll, raises } from './css-growth-lib.mjs'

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
const { failures, lowered } = compare(current, baseline)
const failureText = () => 'CSS özgüllüğü ya da dondurulmuş sayfalar büyüdü. Yeni kuralı !important, ek :root ya da tekrarlanan sınıf olmadan, ilgili özelliğin CSS\'ine ' +
  `ve @layer içinde yazın (tarih/iş adlı ve dondurulmuş global sayfalara kural, bildirim ya da seçici eklenmez):\n${failures.join('\n')}`

if (process.argv.includes('--write-baseline')) {
  const next = lowerBaseline(current, baseline)
  // lowerBaseline cannot raise by construction; this guards the guard.
  const raised = raises(baseline, next)
  if (raised.length) throw new Error(`lowerBaseline raised: ${raised.map(raise => `${raise.file} ${raise.metric}`).join(', ')}`)
  writeFileSync(baselineFile, `${JSON.stringify(next, null, 2)}\n`)
  console.log(`CSS tabanı yazıldı (yalnız düşüşler): ${Object.keys(next).length} dosya${lowered.length ? `\n${lowered.join('\n')}` : ', düşen sayı yok.'}`)
  if (failures.length) {
    console.error(`Taban yükseltilmedi; şunlar hâlâ tabanın üstünde:\n${failures.join('\n')}`)
    process.exitCode = 1
  }
} else {
  const totals = Object.values(current).reduce((sum, counts) => ({
    important: sum.important + counts.important, rootBumps: sum.rootBumps + counts.rootBumps,
    classRepeats: sum.classRepeats + counts.classRepeats, unlayered: sum.unlayered + counts.unlayered
  }), { important: 0, rootBumps: 0, classRepeats: 0, unlayered: 0 })
  console.log(`CSS büyüme kontrolü: ${Object.keys(current).length} dosya, ${totals.important} !important, ${totals.rootBumps} :root tekrarı, ${totals.classRepeats} sınıf tekrarı, ${totals.unlayered} katmansız kural.`)
  if (lowered.length) console.log(`Taban düşürülebilir (node scripts/check-css-growth.mjs --write-baseline):\n${lowered.join('\n')}`)
  if (failures.length) {
    console.error(failureText())
    process.exitCode = 1
  }
}
