// @vitest-environment node
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { afterEach, describe, expect, it } from 'vitest'
import {
  initialLoadBudgetBytes, initialLoadReferences, judgeChunks, judgeInitialLoad, judgeMainChunks, measureChunks, readInitialLoad, recordBaseline,
  totalJsCeilingBytes
} from './check-bundle-budget.mjs'

// The head of dist/index.html as the build writes it (21 Dec 2026), with the compressed sizes measured that day: 235.8 KiB.
const firstVisit = [
  ['/fonts/inter.css', '<link rel="stylesheet" href="/fonts/inter.css">', 1085, null],
  ['/assets/index-B4LUoM-y.js', '<script type="module" crossorigin src="/assets/index-B4LUoM-y.js"></script>', 156629, 44424],
  ['/assets/rolldown-runtime-9C0vUP4u.js', '<link rel="modulepreload" crossorigin href="/assets/rolldown-runtime-9C0vUP4u.js">', 1169, 557],
  ['/assets/vendor-query-B4rChhGV.js', '<link rel="modulepreload" crossorigin href="/assets/vendor-query-B4rChhGV.js">', 41528, 11561],
  ['/assets/vendor-react-CXaAuqP7.js', '<link rel="modulepreload" crossorigin href="/assets/vendor-react-CXaAuqP7.js">', 308465, 83462],
  ['/assets/client-D88VSBwA.js', '<link rel="modulepreload" crossorigin href="/assets/client-D88VSBwA.js">', 11357, 4502],
  ['/assets/storage-scope-BiFA3tTW.js', '<link rel="modulepreload" crossorigin href="/assets/storage-scope-BiFA3tTW.js">', 52293, 14055],
  ['/assets/query-keys-n3BcTxCm.js', '<link rel="modulepreload" crossorigin href="/assets/query-keys-n3BcTxCm.js">', 5304, 1486],
  ['/assets/format-date-DXbItsZm.js', '<link rel="modulepreload" crossorigin href="/assets/format-date-DXbItsZm.js">', 1920, 840],
  ['/assets/platform-names-BSPd2EAs.js', '<link rel="modulepreload" crossorigin href="/assets/platform-names-BSPd2EAs.js">', 981, null],
  ['/assets/idempotency-V1h723zO.js', '<link rel="modulepreload" crossorigin href="/assets/idempotency-V1h723zO.js">', 1212, 654],
  ['/assets/storage-scope-b3m-w_as.css', '<link rel="stylesheet" crossorigin href="/assets/storage-scope-b3m-w_as.css">', 129658, 15067],
  ['/assets/index-DzNXaxZm.css', '<link rel="stylesheet" crossorigin href="/assets/index-DzNXaxZm.css">', 463745, 51510],
  ['/assets/responsive-D1L8mZiG.css', '<link rel="stylesheet" href="/assets/responsive-D1L8mZiG.css" media="(max-width: 1024px)" data-screen-stylesheet="">', 20783, 3824],
  ['/assets/phone-spacing-BSefo-8v.css', '<link rel="stylesheet" href="/assets/phone-spacing-BSefo-8v.css" media="(max-width: 760px)" data-screen-stylesheet="">', 12403, 2121],
  ['/assets/phone-sheets-DHS7nUgF.css', '<link rel="stylesheet" href="/assets/phone-sheets-DHS7nUgF.css" media="(max-width: 760px)" data-screen-stylesheet="">', 9199, 1306],
  ['/assets/tablet-ops-D-TDySuG.css', '<link rel="stylesheet" href="/assets/tablet-ops-D-TDySuG.css" media="(min-width: 761px) and (max-width: 1024px)" data-screen-stylesheet="">', 9678, 1684],
  ['/assets/tablet-catalog-DXSt-QCX.css', '<link rel="stylesheet" href="/assets/tablet-catalog-DXSt-QCX.css" media="(min-width: 761px) and (max-width: 1024px)" data-screen-stylesheet="">', 17325, 2343]
]
const notLoaded = [
  '<link rel="icon" href="/favicon.ico" sizes="48x48" />',
  '<link rel="apple-touch-icon" href="/apple-touch-icon.png" />',
  '<link rel="manifest" href="/site.webmanifest" />',
  '<link rel="preconnect" href="https://cdn.dsmcdn.com">',
  '<link rel="preload" href="/fonts/inter-latin-wght-normal.woff2" as="font" type="font/woff2" crossorigin>'
]
const page = tags => `<!doctype html><html><head>\n${tags.join('\n')}\n</head><body><div id="root"></div></body></html>`
const todayHtml = page([...notLoaded, ...firstVisit.map(([, tag]) => tag)])
const kibBytes = 1024

let folders = []
afterEach(() => {
  for (const folder of folders) rmSync(folder, { recursive: true, force: true })
  folders = []
})

/** A dist folder holding index.html and the files it loads, each of its raw size with a .br copy of the compressed size. */
function distFolder(html, files) {
  const folder = mkdtempSync(join(tmpdir(), 'bundle-budget-'))
  folders.push(folder)
  for (const sub of ['assets', 'fonts']) mkdirSync(join(folder, sub))
  writeFileSync(join(folder, 'index.html'), html)
  for (const [path, , bytes, compressed] of files) {
    writeFileSync(join(folder, path), Buffer.alloc(bytes, 97))
    if (compressed !== null) writeFileSync(join(folder, `${path}.br`), Buffer.alloc(compressed, 98))
  }
  return folder
}

describe('first-visit budget', () => {
  it('reads the scripts, modulepreloads and stylesheets of index.html, screen-width sheets too, not fonts, icons or the manifest', () => {
    expect(initialLoadReferences(todayHtml)).toEqual(firstVisit.map(([path]) => path))
  })

  it('counts the .br copy where the build wrote one and the file itself where it did not', () => {
    const loaded = readInitialLoad(distFolder(todayHtml, firstVisit))
    expect(loaded.missing).toEqual([])
    expect(loaded.files.find(file => file.path === '/assets/platform-names-BSPd2EAs.js')).toEqual({ path: '/assets/platform-names-BSPd2EAs.js', bytes: 981, compressedBytes: 981 })
    expect(loaded.files.find(file => file.path === '/assets/index-B4LUoM-y.js')?.compressedBytes).toBe(44424)
    const verdict = judgeInitialLoad(loaded)
    expect(verdict.compressed).toBe(241462)
    expect(verdict.failures).toEqual([])
    expect(initialLoadBudgetBytes - verdict.compressed).toBeLessThan(5 * kibBytes)
  })

  it('fails 5 KiB more on the first visit, in the entry script or the main stylesheet', () => {
    for (const grown of ['/assets/index-B4LUoM-y.js', '/assets/index-DzNXaxZm.css']) {
      const files = firstVisit.map(file => file[0] === grown ? [file[0], file[1], file[2] + 20 * kibBytes, file[3] + 5 * kibBytes] : file)
      const verdict = judgeInitialLoad(readInitialLoad(distFolder(todayHtml, files)))
      expect(verdict.failures, grown).toEqual(['İlk açılış bütçeyi aşıyor: sıkıştırılmış 240.8 KiB > 240.0 KiB.'])
    }
  })

  it('fails code moved into the first visit as a new preloaded chunk, and a stylesheet index.html loads that is missing', () => {
    const moved = ['/assets/ReportsPage-AbCdEfGh.js', '<link rel="modulepreload" crossorigin href="/assets/ReportsPage-AbCdEfGh.js">', 202000, 57000]
    const html = page([...firstVisit.map(([, tag]) => tag), moved[1], '<link rel="stylesheet" href="/assets/gone-AbCdEfGh.css">'])
    const verdict = judgeInitialLoad(readInitialLoad(distFolder(html, [...firstVisit, moved])))
    expect(verdict.failures).toEqual([
      'index.html /assets/gone-AbCdEfGh.css dosyasını yüklüyor ama dosya dist içinde yok.',
      'İlk açılış bütçeyi aşıyor: sıkıştırılmış 291.5 KiB > 240.0 KiB.'
    ])
  })

  it('does not count a lazy chunk the first visit does not load', () => {
    const lazy = ['/assets/ReportsPage-AbCdEfGh.js', '<script>/* not referenced */</script>', 400000, 120000]
    const verdict = judgeInitialLoad(readInitialLoad(distFolder(todayHtml, [...firstVisit, lazy])))
    expect(verdict.compressed).toBe(241462)
    expect(verdict.failures).toEqual([])
  })
})

describe('chunk budgets kept beside it', () => {
  const baseline = { totalJs: 3413074, chunks: { 'job-outcome.js': [7389], 'ReportsPage.js': [200187] } }

  it('still fails a lazy chunk over its headroom (job-outcome 11.3 KiB > 11.2 KiB, 50487278711)', () => {
    const verdict = judgeChunks(measureChunks([{ name: 'job-outcome-AbCdEfGh.js', bytes: 11530 }, { name: 'index-AbCdEfGh.js', bytes: 1000 }]), baseline)
    expect(verdict.failures).toEqual(['job-outcome.js bütçeyi aşıyor: 11.3 KiB > 11.2 KiB (taban 7.2 KiB).'])
  })

  it('fails a vendor or main chunk over its headroom, an unrecorded vendor chunk over the largest size, and a second index chunk', () => {
    const recorded = { totalJs: 3413074, chunks: { 'vendor-sanitize.js': [30447], 'index.js': [163242], 'index.css': [463745] } }
    const judge = assets => judgeChunks(measureChunks(assets), recorded).failures
    const today = [{ name: 'vendor-sanitize-AbCdEfGh.js', bytes: 30447 }, { name: 'index-AbCdEfGh.js', bytes: 163242 }, { name: 'index-AbCdEfGh.css', bytes: 463745 }]
    expect(judge(today)).toEqual([])
    expect(judge([{ name: 'vendor-sanitize-AbCdEfGh.js', bytes: 35000 }])).toEqual(['vendor-sanitize.js bütçeyi aşıyor: 34.2 KiB > 33.7 KiB (taban 29.7 KiB).'])
    expect(judge([{ name: 'index-AbCdEfGh.js', bytes: 180000 }])).toEqual(['index.js bütçeyi aşıyor: 175.8 KiB > 175.4 KiB (taban 159.4 KiB).'])
    const oversized = 351 * kibBytes
    expect(judge([{ name: 'vendor-new-AbCdEfGh.js', bytes: oversized }])).toEqual(['vendor-new.js bütçeyi aşıyor: 351.0 KiB > 350.0 KiB (yeni parça).'])
    expect(judge([{ name: 'index-AbCdEfGh.js', bytes: oversized }, { name: 'index-IjKlMnOp.js', bytes: oversized }])).toHaveLength(2)
  })

  it('re-records only what is over its limit, new or lower: a chunk that drifted keeps its recorded size', () => {
    const recorded = { totalJs: 100000, chunks: { 'a.js': [20000, 1000], 'b.js': [20000], 'gone.js': [500] } }
    const measured = { totalJs: 104000, chunks: { 'c.js': [700], 'b.js': [24097], 'a.js': [21000, 900] } }
    expect(recordBaseline(measured, recorded)).toEqual({ totalJs: 100000, chunks: { 'a.js': [20000, 900], 'b.js': [24097], 'c.js': [700] } })
    expect(recordBaseline({ totalJs: 110001, chunks: {} }, recorded).totalJs).toBe(110001)
    expect(recordBaseline({ totalJs: 90000, chunks: {} }, recorded).totalJs).toBe(90000)
  })

  it('still fails all JavaScript over the ceiling by 0.3 KiB (3560.3 KiB > 3560.0 KiB), lazy chunks included', () => {
    const lazy = 320 * kibBytes
    const verdict = judgeChunks(measureChunks([
      { name: 'ReportsPage-AbCdEfGh.js', bytes: 200187 },
      { name: 'rest-AbCdEfGh.js', bytes: totalJsCeilingBytes - 200187 + 308 - 10 * lazy },
      ...Array.from({ length: 10 }, (_, index) => ({ name: `page${index}-AbCdEfGh.js`, bytes: lazy }))
    ]), baseline)
    expect(verdict.failures).toEqual(['Toplam JavaScript bütçeyi aşıyor: 3560.3 KiB > 3560.0 KiB.'])
  })

  it('holds the main stylesheet close to its size today (451.6 KiB of 460 KiB)', () => {
    const today = judgeMainChunks([{ name: 'index-CYWPsrsF.css', bytes: 462396 }, { name: 'index-lGmaVyle.js', bytes: 182933 }])
    expect(today.failures).toEqual([])
    const grown = judgeMainChunks([{ name: 'index-CYWPsrsF.css', bytes: 462396 + 9 * kibBytes }, { name: 'index-lGmaVyle.js', bytes: 182933 }])
    expect(grown.failures).toEqual(['ana CSS bütçeyi aşıyor: 460.6 KiB > 460 KiB.'])
  })
})
