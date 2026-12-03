// The layout exceptions (tests/visual/layout-allow.mjs) stay few and owned: every entry names one screen, one known
// rule and a concrete selector (no wildcards), gives a reason and carries the owner's dated words; and their number
// may only go down from layout-allow-baseline.json. A fix that removes entries lowers the baseline with it:
//   node scripts/check-layout-allow.mjs                   check (npm run check:layout-allow)
//   node scripts/check-layout-allow.mjs --write-baseline  record the current, lower count
import { readFileSync, writeFileSync } from 'node:fs'
import { join } from 'node:path'
import { pathToFileURL } from 'node:url'

const root = process.cwd()
const baselineFile = join(root, 'scripts', 'layout-allow-baseline.json')
const { layoutAllow } = await import(pathToFileURL(join(root, 'tests', 'visual', 'layout-allow.mjs')).href)
const { ruleNames } = await import(pathToFileURL(join(root, 'tests', 'visual', 'layout-rules.mjs')).href)
const { scenarioNames } = await import(pathToFileURL(join(root, 'tests', 'visual', 'layout-scenarios.mjs')).href)

const failures = []
if (!Array.isArray(layoutAllow)) failures.push('layoutAllow bir dizi olmalı.')
for (const [index, entry] of (Array.isArray(layoutAllow) ? layoutAllow : []).entries()) {
  const at = `#${index + 1}`
  const fields = ['screen', 'rule', 'selector', 'reason', 'approved']
  for (const field of fields) if (typeof entry?.[field] !== 'string' || !entry[field].trim()) failures.push(`${at}: "${field}" eksik.`)
  for (const field of [...fields, 'theme']) if (typeof entry?.[field] === 'string' && entry[field].includes('*')) failures.push(`${at}: "${field}" joker içeriyor (*).`)
  for (const key of Object.keys(entry ?? {})) if (![...fields, 'width', 'theme'].includes(key)) failures.push(`${at}: bilinmeyen alan "${key}".`)
  if (entry?.rule && !Object.hasOwn(ruleNames, entry.rule)) failures.push(`${at}: bilinmeyen kural "${entry.rule}".`)
  if (entry?.screen && !scenarioNames.includes(entry.screen)) failures.push(`${at}: bilinmeyen ekran "${entry.screen}".`)
  if (entry?.width !== undefined && !Number.isInteger(entry.width)) failures.push(`${at}: "width" bir tam sayı olmalı.`)
  if (entry?.theme !== undefined && !['dark', 'light'].includes(entry.theme)) failures.push(`${at}: "theme" dark ya da light olmalı.`)
  if (typeof entry?.selector === 'string' && /^\s*(html|body|main|\.app-shell)\s*$/.test(entry.selector)) failures.push(`${at}: seçici bütün sayfayı kapsıyor.`)
  if (typeof entry?.approved === 'string' && !/^sahip, \d{4}-\d{2}-\d{2}: ".+"$/.test(entry.approved)) failures.push(`${at}: "approved" 'sahip, YYYY-AA-GG: "<sahibin sözü>"' biçiminde olmalı.`)
}

const count = Array.isArray(layoutAllow) ? layoutAllow.length : 0
const baseline = JSON.parse(readFileSync(baselineFile, 'utf8')).count
if (process.argv.includes('--write-baseline')) {
  if (count > baseline) failures.push(`Taban yalnız azalabilir: ${count} > ${baseline}.`)
  else if (!failures.length) { writeFileSync(baselineFile, `${JSON.stringify({ count }, null, 2)}\n`); console.log(`Düzen istisnası tabanı yazıldı: ${count}.`) }
} else if (count > baseline) {
  failures.push(`Düzen istisnası sayısı arttı: ${count} > ${baseline}. CSS'i düzeltin; istisna yalnız sahibin tarihli onayıyla ve taban birlikte güncellenerek girer.`)
} else if (count < baseline) {
  console.log(`Düzen istisnası ${baseline} → ${count} azaldı: tabanı düşürün (node scripts/check-layout-allow.mjs --write-baseline).`)
}

if (failures.length) {
  console.error('Düzen istisnaları geçersiz:')
  for (const failure of failures) console.error(`  ${failure}`)
  process.exit(1)
}
if (!process.argv.includes('--write-baseline')) console.log(`Düzen istisnaları temiz (${count} kayıt, taban ${baseline}).`)
