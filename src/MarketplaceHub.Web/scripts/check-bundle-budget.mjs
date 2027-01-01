import { existsSync, readdirSync, readFileSync, statSync, writeFileSync } from 'node:fs'
import { join } from 'node:path'
import { pathToFileURL } from 'node:url'

// The bundle budget, run after `npm run build` (npm run check:bundle, CI "Check frontend bundle budget").
//   1. The first visit: every script and stylesheet dist/index.html loads (the entry, its modulepreloads, the stylesheets,
//      the screen-width sheets too: a browser downloads a sheet whose media does not match as well) may weigh, compressed,
//      no more than initialLoadBudgetBytes together. Compressed means what Caddy sends: the .br copy the build writes next to
//      each file (scripts/precompress-assets.mjs), the file itself where the build wrote none (smaller than 1 KiB, or brotli
//      did not shrink it). This is what a user waits for; a page's lazy chunk does not count until the page opens.
//   2. The main chunks stay under fixed raw limits: the main stylesheet close to its size today.
//   3. WEB-ALTYAPI-14: every chunk (a page, a dialog, shared code, a vendor library, the main ones too) may not grow more
//      than its headroom over the size bundle-budget-baseline.json records for it, and all JavaScript together neither. A new
//      chunk may not be larger than the biggest chunk allowed. A change that has to grow a chunk records the new sizes with
//      `node scripts/check-bundle-budget.mjs --write-baseline` after a build. That raises only the chunks over their limit (every
//      other number is kept or lowered), and Validate's baseline-raise gate asks for the reason of each raise.
// The total of all JavaScript stays as well: the first-visit budget does not see the lazy chunks, and only the total bounds
// how many new chunks may appear.

/**
 * The first-visit budget (21 Dec 2026): 235.8 KiB brotli measured after the shell stopped loading the sign-in screens
 * (AuthScreens.tsx), the barrel's other components and the building blocks beyond RrModal and Drawer (JavaScript 158.7 KiB,
 * CSS 77.1 KiB; it was 251.9 KiB on origin/main 58a8990a3), plus 4.2 KiB. A fixed number in code, not in the baseline:
 * --write-baseline never moves it, and raising it is a code change reviewed on its own (move the code that grew into a lazy
 * chunk first).
 */
export const initialLoadBudgetBytes = 240 * 1024

/** The raw limits of the main chunks. The main stylesheet: 451.6 KiB on 20 Dec 2026 (the limit was 672 KiB). */
export const mainBudgets = [
  { pattern: /^index-[^/]+\.js$/, chunk: 'index.js', label: 'ana JavaScript', maximumBytes: 450 * 1024 },
  { pattern: /^index-[^/]+\.css$/, chunk: 'index.css', label: 'ana CSS', maximumBytes: 460 * 1024 }
]
// A chunk may grow by 10 % of its recorded size, and by 4 KiB at least (a small chunk would fail on any edit otherwise).
const headroom = bytes => Math.max(Math.ceil(bytes * 0.1), 4 * 1024)
// No chunk outside the main ones (mainBudgets) may be larger than this, a new one included.
const largestChunkMaximumBytes = 350 * 1024
// An absolute ceiling for all JavaScript together (QA-010 / PRF-008; 24 Dec 2026: 3495.5 KiB measured plus 14.5 KiB;
// it grew with the screens and texts of the owner's decisions of 23 Dec: required fields, the Özel Fiyat amount, Hepsiburada's narrow sends, the catalogue fixes).
// The recorded baseline moves with --write-baseline, so without a fixed ceiling every re-recording would raise the
// budget by another 10 %; neither the check nor --write-baseline goes past this number. Raising it is a code change
// reviewed on its own (split or lazy-load the largest chunks first: ProductEditorPages, MappingPages, ReportsPage, world-map).
// 24 Dec 2026, 3510 to 3540: owner-requested screens and the Sürüm Notları window, a lazy chunk; the first-visit budget is unchanged. 24 Dec 2026, 3540 to 3560: the variant stock table's edit mode and the day's owner-requested screens (3535.9 KiB measured with the table); the first-visit budget is unchanged.
// 28 Dec 2026, 3560 to 3600: the packages and read paces of Admin Paneli (3568.4 KiB measured), in the lazy page only the platform administrator loads; the first-visit budget is unchanged.
// 30 Dec 2026, 3600 to 3650: the store's own cost figures (3605.8 KiB measured) and a workspace's package and contact cards (3606.5 KiB measured), both in lazy chunks; the first-visit budget is unchanged.
// 31 Dec 2026, 3650 to 3665: the firm window of Admin Paneli (3652.6 KiB measured), in the lazy chunk only the administrator loads; the first-visit budget is unchanged.
// 1 Jan 2027, 3665 to 3670: the list of unmatched listings in Sorunlar (3665.9 KiB measured), in the lazy chunk of İşlem Takibi; the first-visit budget is unchanged.
export const totalJsCeilingBytes = 3670 * 1024

export const kib = bytes => `${(bytes / 1024).toFixed(1)} KiB`

/** The scripts and stylesheets an index.html loads, by the path it asks for ("/assets/index-x.js"); fonts and icons are left out. */
export function initialLoadReferences(html) {
  const references = []
  for (const [tag] of html.matchAll(/<(?:script|link)\b[^>]*>/gi)) {
    const source = /\b(?:src|href)\s*=\s*["']([^"']+)["']/i.exec(tag)?.[1]
    if (!source || !/\.(?:js|css)(?:[?#].*)?$/i.test(source) || /^(?:[a-z]+:)?\/\//i.test(source)) continue
    const isScript = /^<script\b/i.test(tag)
    const relation = /\brel\s*=\s*["']([^"']+)["']/i.exec(tag)?.[1].toLowerCase().split(/\s+/) ?? []
    if (isScript || relation.includes('modulepreload') || relation.includes('stylesheet')) references.push(source.replace(/[?#].*$/, ''))
  }
  return [...new Set(references)]
}

/**
 * Reads what the first visit downloads from a built dist folder: each file's raw size and the size sent compressed (its .br
 * copy, else the file itself). `missing` lists the references with no file behind them.
 */
export function readInitialLoad(distDirectory) {
  const html = readFileSync(join(distDirectory, 'index.html'), 'utf8')
  const files = []
  const missing = []
  for (const reference of initialLoadReferences(html)) {
    const path = join(distDirectory, reference.replace(/^\//, ''))
    if (!existsSync(path)) {
      missing.push(reference)
      continue
    }
    const bytes = statSync(path).size
    files.push({ path: reference, bytes, compressedBytes: existsSync(`${path}.br`) ? statSync(`${path}.br`).size : bytes })
  }
  return { files, missing }
}

/** The first-visit verdict: the compressed total against the budget. */
export function judgeInitialLoad({ files, missing }, budgetBytes = initialLoadBudgetBytes) {
  const sum = (list, key) => list.reduce((total, file) => total + file[key], 0)
  const compressed = sum(files, 'compressedBytes')
  const failures = missing.map(reference => `index.html ${reference} dosyasını yüklüyor ama dosya dist içinde yok.`)
  if (compressed > budgetBytes) failures.push(`İlk açılış bütçeyi aşıyor: sıkıştırılmış ${kib(compressed)} > ${kib(budgetBytes)}.`)
  const scripts = files.filter(file => /\.js$/.test(file.path))
  const sheets = files.filter(file => /\.css$/.test(file.path))
  const summary = `ilk açılış (sıkıştırılmış, ${files.length} dosya): ${kib(compressed)} / ${kib(budgetBytes)}` +
    ` (JavaScript ${kib(sum(scripts, 'compressedBytes'))}, CSS ${kib(sum(sheets, 'compressedBytes'))}; açık hali ${kib(sum(files, 'bytes'))})`
  return { compressed, failures, summary }
}

/** The raw limits of the main chunks over the assets ({ name, bytes }). */
export function judgeMainChunks(assets, budgets = mainBudgets) {
  const failures = []
  const lines = []
  for (const budget of budgets) {
    const asset = assets.find(candidate => budget.pattern.test(candidate.name))
    if (!asset) {
      failures.push(`${budget.label} çıktısı bulunamadı.`)
      continue
    }
    const limit = `${(budget.maximumBytes / 1024).toFixed(0)} KiB`
    lines.push(`${budget.label}: ${asset.name} (${kib(asset.bytes)} / ${limit})`)
    if (asset.bytes > budget.maximumBytes) failures.push(`${budget.label} bütçeyi aşıyor: ${kib(asset.bytes)} > ${limit}.`)
  }
  return { failures, lines }
}

/**
 * The chunks by name without the content hash ("ProductEditorPages.js"); a few names repeat (shared.js), so each name holds
 * its chunks' sizes, largest first, and is compared size by size. `totalJs` counts every script, the main ones included.
 */
export function measureChunks(assets) {
  const code = assets.filter(asset => /\.(js|css)$/.test(asset.name))
  const stem = name => name.replace(/-[A-Za-z0-9_-]{8}(\.(?:js|css))$/, '$1')
  const chunks = {}
  for (const asset of code) (chunks[stem(asset.name)] ??= []).push(asset.bytes)
  for (const sizes of Object.values(chunks)) sizes.sort((a, b) => b - a)
  const totalJs = code.filter(asset => asset.name.endsWith('.js')).reduce((sum, asset) => sum + asset.bytes, 0)
  return { chunks, totalJs }
}

/** Each chunk against its recorded size and headroom, and all JavaScript against the baseline's total and the ceiling. */
export function judgeChunks({ chunks, totalJs }, baseline) {
  const failures = []
  for (const [name, sizes] of Object.entries(chunks)) {
    const recorded = baseline.chunks[name] ?? []
    sizes.forEach((bytes, index) => {
      const base = recorded[index]
      const maximum = (index === 0 && mainBudgets.find(budget => budget.chunk === name)?.maximumBytes) || largestChunkMaximumBytes
      const limit = base === undefined ? largestChunkMaximumBytes : Math.min(base + headroom(base), maximum)
      if (bytes > limit) failures.push(`${name} bütçeyi aşıyor: ${kib(bytes)} > ${kib(limit)}${base === undefined ? ' (yeni parça)' : ` (taban ${kib(base)})`}.`)
    })
  }
  const totalLimit = Math.min(baseline.totalJs + Math.ceil(baseline.totalJs * 0.1), totalJsCeilingBytes)
  if (totalJs > totalLimit) failures.push(`Toplam JavaScript bütçeyi aşıyor: ${kib(totalJs)} > ${kib(totalLimit)}.`)
  const largest = Object.entries(chunks).flatMap(([name, sizes]) => sizes.map(bytes => ({ name, bytes }))).sort((a, b) => b.bytes - a.bytes).slice(0, 5)
  const lines = [
    `toplam JavaScript: ${kib(totalJs)} / ${kib(totalLimit)}`,
    `en büyük parçalar: ${largest.map(chunk => `${chunk.name} ${kib(chunk.bytes)}`).join(', ')}`
  ]
  return { failures, lines }
}

/**
 * The baseline --write-baseline writes: a new chunk at its size, a recorded one at the lower of its recorded and its current size,
 * and at its current size only when it is over its limit, so that a re-recording does not raise every chunk that drifted.
 */
export function recordBaseline({ chunks, totalJs }, baseline) {
  const record = (bytes, base) => (base === undefined || bytes > base + headroom(base) ? bytes : Math.min(bytes, base))
  const next = Object.entries(chunks).sort(([a], [b]) => a.localeCompare(b)).map(([name, sizes]) => [name, sizes.map((bytes, index) => record(bytes, baseline.chunks[name]?.[index]))])
  const total = totalJs > baseline.totalJs + Math.ceil(baseline.totalJs * 0.1) ? totalJs : Math.min(totalJs, baseline.totalJs)
  return { totalJs: total, chunks: Object.fromEntries(next) }
}

function main() {
  const distDirectory = join(process.cwd(), 'dist')
  const assetsDirectory = join(distDirectory, 'assets')
  const baselineFile = join(process.cwd(), 'scripts', 'bundle-budget-baseline.json')
  const assets = readdirSync(assetsDirectory).map(name => ({ name, bytes: statSync(join(assetsDirectory, name)).size }))
  const failures = []

  // Without the .br copies every file would count at its raw size: the build was not `npm run build` (vite build alone).
  if (!assets.some(asset => asset.name.endsWith('.br'))) failures.push('dist/assets içinde .br yok: önce npm run build (sıkıştırma adımıyla) çalışmalı.')
  else {
    const initialLoad = judgeInitialLoad(readInitialLoad(distDirectory))
    console.log(initialLoad.summary)
    failures.push(...initialLoad.failures)
  }

  const mainChunks = judgeMainChunks(assets)
  for (const line of mainChunks.lines) console.log(line)
  failures.push(...mainChunks.failures)

  const measured = measureChunks(assets)
  if (process.argv.includes('--write-baseline') && measured.totalJs > totalJsCeilingBytes) {
    failures.push(`Toplam JavaScript mutlak tavanın üstünde: ${kib(measured.totalJs)} > ${kib(totalJsCeilingBytes)}; taban yazılmadı.`)
  } else if (process.argv.includes('--write-baseline')) {
    const next = recordBaseline(measured, JSON.parse(readFileSync(baselineFile, 'utf8')))
    writeFileSync(baselineFile, `${JSON.stringify(next, null, 2)}\n`)
    console.log(`Parça tabanı yazıldı: ${Object.keys(next.chunks).length} ad, toplam JavaScript ${kib(measured.totalJs)}.`)
  } else {
    const verdict = judgeChunks(measured, JSON.parse(readFileSync(baselineFile, 'utf8')))
    for (const line of verdict.lines) console.log(line)
    failures.push(...verdict.failures)
  }

  if (failures.length) {
    console.error(failures.join('\n'))
    process.exitCode = 1
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) main()
