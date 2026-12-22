// The layout check (plan "Görsel ve düzen denetimi", stage A2): opens each screen of layout-scenarios.mjs against the
// mocked API at every width and theme, waits until it is still, measures it once with the rules of layout-rules.mjs and
// reports every finding as one line that says the measurement. On a finding it writes, under tests/visual/.out/layout/,
// a cut-out picture of the element framed in magenta, a full-page picture, report.json and report.md.
//   npm run test:layout                                   build, self-test, every screen × 1440/1085/375 × dark/light,
//                                                         and × 1024/800 (tablet: gating like the others, since 14 Dec 2026)
//   npm run test:layout -- --only orders,returns --widths 1085 --themes dark --no-build
//   npm run test:layout -- --no-build --baseline          fail only on a finding missing from layout-baseline.json (CI)
//   npm run test:layout -- --no-build --write-baseline    shrink layout-baseline.json to the findings that still occur
//   --cpu-throttle 6, --freeze-animations                 stress modes: the result must not change
// Exit code 1 when a finding is not in layout-allow.mjs (with --baseline: not in layout-allow.mjs nor the baseline) or
// the self-test fails.
import { spawnSync } from 'node:child_process'
import { mkdirSync, rmSync, writeFileSync } from 'node:fs'
import { relative, resolve } from 'node:path'
import { launchChromium } from './browser.mjs'
import { startStaticServer } from './server.mjs'
import { installApiMock } from './api-mock.mjs'
import { frozenNow } from './scenarios.mjs'
import { auditConfig, auditLayout, ruleNames, PHONE_MAX_WIDTH } from './layout-rules.mjs'
import { integrationCardsCheck, layoutScenarios, layoutThemes, layoutWidths, tabletWidths } from './layout-scenarios.mjs'
import { layoutAllow } from './layout-allow.mjs'
import { judgeSelfTest, selfTestHtml } from './layout-selftest.mjs'
import { longProductList, pagerAudit, pagerCardInsetAudit, pagerPath, pagerReady } from './layout-pager.mjs'
import { installWriteHold, judgeStability, runStability, singleScrollCheck, stabilityCases } from './layout-stability.mjs'
import { readWaitingPanels, settle } from './settle.mjs'
import { compareWithBaseline, nextBaseline, readBaseline, writeBaseline } from './layout-baseline.mjs'
import { missingFixtureReporter } from './fixture-coverage.mjs'

const argv = process.argv.slice(2)
const option = name => { const index = argv.indexOf(`--${name}`); return index >= 0 && argv[index + 1] && !argv[index + 1].startsWith('--') ? argv[index + 1] : null }
const flag = name => argv.includes(`--${name}`)
const root = resolve(import.meta.dirname, '../..')
const outDir = resolve(import.meta.dirname, '.out/layout')
const baselineFile = resolve(import.meta.dirname, 'layout-baseline.json')
const only = option('only')?.split(',')
const widths = (option('widths') ?? layoutWidths.join(',')).split(',').map(Number)
const themes = (option('themes') ?? layoutThemes.join(',')).split(',')
const workers = Number(option('workers') ?? 4)
const cpuThrottle = Number(option('cpu-throttle') ?? 1)
const cropsPerRun = 6
const started = Date.now()

if (only) for (const name of only) if (!['durumlar-arasi-sabitlik', 'sayfalama'].includes(name) && !layoutScenarios.some(scenario => scenario.name === name)) { console.error(`Bilinmeyen ekran: ${name} (${layoutScenarios.map(s => s.name).join(', ')})`); process.exit(2) }
for (const theme of themes) if (!layoutThemes.includes(theme)) { console.error(`Bilinmeyen tema: ${theme}`); process.exit(2) }
if (!flag('no-build')) {
  const build = spawnSync('npx', ['vite', 'build', '--logLevel', 'warn'], { cwd: root, stdio: 'inherit', shell: process.platform === 'win32' })
  if (build.status !== 0) process.exit(build.status ?? 1)
}
rmSync(outDir, { recursive: true, force: true })
mkdirSync(outDir, { recursive: true })

const missingFixtures = await missingFixtureReporter()
const browser = await launchChromium()
const server = await startStaticServer(resolve(root, option('dist') ?? 'dist'))

async function openPage({ path, width, theme, ready = [], overrides = [] }) {
  const phone = width <= PHONE_MAX_WIDTH
  const context = await browser.newContext({ viewport: { width, height: width < 768 ? 812 : 900 }, locale: 'tr-TR', timezoneId: 'Europe/Istanbul', reducedMotion: 'reduce', ...(phone ? { hasTouch: true, isMobile: true } : {}) })
  await context.route(url => !url.href.startsWith(server.origin), route => route.abort())
  const page = await context.newPage()
  // Stress modes that prove the result does not depend on the machine's speed: --cpu-throttle 6 (a CPU six times slower)
  // and --freeze-animations (every animation's clock stopped at its start: what a runner that measures in the very
  // frame a window opens sees; settle() must still measure the finished state).
  if (cpuThrottle > 1 || flag('freeze-animations')) {
    const cdp = await context.newCDPSession(page)
    if (cpuThrottle > 1) await cdp.send('Emulation.setCPUThrottlingRate', { rate: cpuThrottle })
    if (flag('freeze-animations')) { await cdp.send('Animation.enable'); await cdp.send('Animation.setPlaybackRate', { playbackRate: 0 }) }
  }
  await page.clock.setFixedTime(frozenNow)
  const unhandled = new Set()
  await installApiMock(page, { unhandled, overrides })
  await page.addInitScript(value => { try { localStorage.setItem('ravencia.visualTheme', value) } catch { /* no storage */ } }, theme)
  const problems = []
  page.on('pageerror', error => problems.push(`sayfa hatası: ${error.message.split('\n')[0]}`))
  page.on('console', message => { if (message.type() === 'error' && !/Failed to load resource|net::ERR|negotiation|Failed to start the connection/.test(message.text())) problems.push(`konsol hatası: ${message.text().split('\n')[0]}`) })
  try {
    await page.goto(server.origin + path)
    await page.locator('.app-shell main').first().waitFor({ timeout: 15000 })
    await page.locator(`html[data-theme="${theme}"]`).waitFor({ timeout: 5000 }).catch(() => problems.push(`tema ${theme} uygulanmadı`))
    for (const selector of ready) await page.locator(selector).first().waitFor({ timeout: 10000 }).catch(() => problems.push(`hazır değil: ${selector} görünmedi`))
    await page.waitForLoadState('networkidle').catch(() => undefined)
    await readWaitingPanels(page).catch(error => problems.push(error.message))
    await page.waitForFunction(() => !document.querySelector('[data-deferred], [aria-busy="true"]'), null, { timeout: 10000 }).catch(() => problems.push('bekleyen blok ([data-deferred]/[aria-busy]) 10 sn içinde bitmedi'))
    await settle(page)
    if (await page.locator('.rv-state.is-error, [role="alert"].rv-state').count()) problems.push(`hata ekranı: ${(await page.locator('.rv-state.is-error, [role="alert"].rv-state').first().innerText()).replace(/\s+/g, ' ').slice(0, 120)}`)
    if (!(await page.locator('.app-shell main').first().innerText()).trim()) problems.push('boş sayfa')
  } catch (error) { problems.push(`açılmadı: ${String(error.message).split('\n')[0]}`) }
  return { context, page, problems, unhandled }
}


const slug = text => text.replace(/[^a-z0-9-]+/gi, '-')
async function pictures(page, run, findings) {
  const base = `${slug(run.screen)}-${run.width}-${run.theme}`
  const full = `${base}-full.png`
  await page.screenshot({ path: resolve(outDir, full), fullPage: true }).catch(() => undefined)
  run.fullPicture = full
  const perRule = {}
  for (const finding of findings) {
    perRule[finding.rule] = (perRule[finding.rule] ?? 0) + 1
    finding.picture = full
    if (!finding.mark || findings.indexOf(finding) >= cropsPerRun) continue
    const name = `${base}-${finding.rule}-${perRule[finding.rule]}.png`
    const box = await page.evaluate(({ mark, label }) => {
      const el = document.querySelector(`[data-layout-mark~="${mark}"]`)
      if (!el) return null
      el.scrollIntoView({ block: 'center', inline: 'center' })
      const r = el.getBoundingClientRect()
      const frame = document.createElement('div')
      frame.dataset.layoutFrame = ''
      frame.style.cssText = `position:fixed;z-index:2147483647;pointer-events:none;left:${r.left - 2}px;top:${r.top - 2}px;width:${r.width + 4}px;height:${r.height + 4}px;outline:2px solid magenta;`
      const tag = document.createElement('div')
      tag.dataset.layoutFrame = ''
      tag.textContent = label
      tag.style.cssText = `position:fixed;z-index:2147483647;pointer-events:none;left:${Math.max(0, r.left)}px;top:${r.bottom + 4}px;max-width:${Math.max(240, r.width)}px;padding:2px 6px;font:600 11px/1.3 system-ui,sans-serif;color:#fff;background:magenta;border-radius:4px;`
      document.body.append(frame, tag)
      return { x: r.left, y: r.top, width: r.width, height: r.height + 40 }
    }, { mark: finding.mark, label: `${finding.rule} ${finding.msg}` })
    if (!box) continue
    const viewport = page.viewportSize()
    const x = Math.max(0, Math.floor(box.x - 80))
    const y = Math.max(0, Math.floor(box.y - 80))
    const clip = { x, y, width: Math.max(1, Math.min(viewport.width, Math.ceil(box.x + box.width + 80)) - x), height: Math.max(1, Math.min(viewport.height, Math.ceil(box.y + box.height + 80)) - y) }
    await page.screenshot({ path: resolve(outDir, name), clip }).then(() => { finding.picture = name }).catch(() => undefined)
    await page.evaluate(() => { for (const el of document.querySelectorAll('[data-layout-frame]')) el.remove() })
  }
}

async function selfTest() {
  const located = [...await selfTestPage(1440, html => {
    document.querySelector('.app-shell main section.content')?.insertAdjacentHTML('afterbegin', html.main)
    document.body.insertAdjacentHTML('beforeend', html.layer)
  }), ...await selfTestPage(375, html => document.querySelector('.app-shell main section.content')?.insertAdjacentHTML('afterbegin', html.phone))]
  const failures = judgeSelfTest(located)
  if (flag('verbose')) for (const finding of located) console.log(`öz-test bulgusu ${finding.case ?? '-'} ${finding.rule} ${finding.el}: ${finding.msg}`)
  if (failures.length) failures.push(...located.map(finding => `  (öz-test bulgusu) ${finding.case ?? '-'} ${finding.rule} ${finding.el}: ${finding.msg}`))
  return failures
}

// One page with the self-test fixtures injected (inject runs inside the page with selfTestHtml); its located findings.
async function selfTestPage(width, inject) {
  const { context, page, problems } = await openPage({ path: '/orders', width, theme: 'dark', ready: ['.rr-metrics > *'] })
  try {
    if (problems.length) return [{ rule: 'K13', case: null, el: null, msg: `öz-test sayfası (${width} px) açılmadı: ${problems.join(' | ')}` }]
    await page.evaluate(inject, selfTestHtml)
    await settle(page)
    const findings = await page.evaluate(auditLayout, auditConfig({ scope: '.lt-fixture' }))
    const located = await page.evaluate(list => list.map(finding => ({ ...finding, case: finding.mark ? document.querySelector(`[data-layout-mark~="${finding.mark}"]`)?.closest('[data-case]')?.dataset.case ?? null : null })), findings)
    // Case 9 is a scenario check (Entegrasyon Durumu cards), not a selector rule: card 1 is the good sample, card 2 the bad one.
    if (width <= PHONE_MAX_WIDTH) for (const msg of await page.evaluate(integrationCardsCheck)) located.push({ rule: 'K11', el: null, mark: null, msg, case: ['9-good', '9-bad'][Number(msg.match(/^kart (\d+)/)?.[1]) - 1] ?? null })
    if (judgeSelfTest(located).length) await page.screenshot({ path: resolve(outDir, `self-test-${width}.png`), fullPage: true }).catch(() => undefined)
    return located
  } finally { await context.close() }
}

const runs = []
// A screen's widths: its own list (or the default), plus the tablet widths unless it is a phone-only screen.
const screenWidths = scenario => {
  const own = scenario.widths ?? layoutWidths
  return own.every(width => width <= PHONE_MAX_WIDTH) ? own : [...new Set([...own, ...tabletWidths])]
}
const queue = layoutScenarios
  .filter(scenario => !only || only.includes(scenario.name))
  .flatMap(scenario => screenWidths(scenario).filter(width => !option('widths') || widths.includes(width)).flatMap(width => themes.map(theme => ({ scenario, width, theme }))))

async function measure({ scenario, width, theme }) {
  const run = { screen: scenario.name, path: scenario.path, width, theme, findings: [] }
  const { context, page, problems, unhandled } = await openPage({ path: scenario.path, width, theme, ready: scenario.ready, overrides: scenario.api })
  try {
    for (const request of unhandled) if (missingFixtures.reports(request)) problems.push(`fixture yok: ${request} (yanıtı tests/visual/fixtures/ altına ekleyin)`)
    const allow = layoutAllow.filter(entry => entry.screen === scenario.name && (entry.width === undefined || entry.width === width) && (entry.theme === undefined || entry.theme === theme))
    if (scenario.act) await scenario.act(page)
    const measured = scenario.checksOnly ? [] : await page.evaluate(auditLayout, auditConfig({ expect: scenario.expect, equalRows: scenario.equalRows, allow }))
    for (const check of scenario.checks ?? []) for (const msg of await page.evaluate(check.run)) measured.push({ rule: check.rule, el: null, mark: null, msg, allowed: null })
    for (const row of scenario.sameRow ?? []) {
      const message = await page.evaluate(({ first, second, maxWidth }) => {
        const a = document.querySelector(first)?.getBoundingClientRect(); const b = document.querySelector(second)?.getBoundingClientRect()
        if (!a || !b) return `${first} ya da ${second} bulunamadı`
        const centre = box => (box.top + box.bottom) / 2
        if (Math.abs(centre(a) - centre(b)) > Math.max(a.height, b.height) / 2) return `${second} ${first} ile aynı satırda değil (orta çizgiler ${centre(a).toFixed(0)} ve ${centre(b).toFixed(0)})`
        if (b.width > maxWidth) return `${second} içerik genişliğinde değil (${b.width.toFixed(0)} px > ${maxWidth})`
        if (b.right > innerWidth - 8) return `${second} ekrandan taşıyor (sağ kenar ${b.right.toFixed(0)} px)`
        return ''
      }, row)
      if (message) measured.push({ rule: 'K6', el: row.second, mark: null, msg: message, allowed: null })
    }
    // The same measurement on many alike elements (every row's thumbnail) is one finding with a count.
    const alike = new Map()
    for (const finding of measured) {
      const key = `${finding.rule}|${finding.allowed}|${finding.el?.split(' ')[0]}|${finding.msg}`
      if (alike.has(key)) alike.get(key).count += 1
      else alike.set(key, { ...finding, count: 1 })
    }
    run.findings = [...[...new Set(problems)].map(msg => ({ rule: 'K13', el: null, mark: null, msg, allowed: null, count: 1 })), ...alike.values()]
    for (const finding of run.findings) if (finding.allowed !== null) finding.approved = allow[finding.allowed].approved
    const open = run.findings.filter(finding => finding.allowed === null)
    if (open.length) await pictures(page, run, open)
  } catch (error) {
    run.findings.push({ rule: 'K13', el: null, mark: null, msg: `ölçülemedi: ${String(error.message).split('\n')[0]}`, allowed: null })
  } finally { await context.close() }
  return run
}

// K15: the quick stock / price window keeps its foot, buttons, first box and size through every state (layout-stability.mjs).
const stabilityOut = []
async function stability({ width, theme }, spec) {
  const run = { screen: `durumlar-arasi-sabitlik-${spec.name}`, path: '/products', width, theme, findings: [] }
  const { context, page, problems } = await openPage({ path: '/products', width, theme, ready: ['table.rr-ptbl tbody tr'] })
  try {
    const hold = await installWriteHold(page)
    const states = await runStability(page, { shots: outDir, tag: `k15-${width}-${theme}`, name: spec.name, button: spec.button, prepare: spec.prepare, hold })
    const { findings, worst } = judgeStability(states, spec.name)
    const scrolls = await page.evaluate(singleScrollCheck)
    stabilityOut.push(`${spec.name}@${width}: ${states.length} durum, en büyük fark ${worst.toFixed(2)} px`)
    run.findings = [...problems.map(msg => ({ rule: 'K13', el: null, mark: null, msg, allowed: null, count: 1 })), ...findings.map(msg => ({ rule: 'K15', el: null, mark: null, msg, allowed: null, count: 1 })),
      ...scrolls.map(msg => ({ rule: 'K17', el: null, mark: null, msg: `${spec.name}: ${msg}`, allowed: null, count: 1 }))]
  } catch (error) {
    run.findings.push({ rule: 'K13', el: null, mark: null, msg: `ölçülemedi: ${String(error.message).split('\n')[0]}`, allowed: null })
  } finally { await context.close() }
  return run
}
if (!only || only.includes('durumlar-arasi-sabitlik')) for (const width of widths.filter(width => width === 1440 || width === 375)) for (const spec of stabilityCases) queue.push({ stability: spec, width, theme: 'dark' })

// K16: the shared pager of a long list keeps one row, equal buttons, no overflow (layout-pager.mjs).
async function pagerRun({ width, theme }) {
  const run = { screen: 'sayfalama', path: pagerPath, width, theme, findings: [] }
  const { context, page, problems } = await openPage({ path: pagerPath, width, theme, ready: pagerReady, overrides: [longProductList] })
  try {
    const found = [...await page.evaluate(pagerAudit), ...await page.evaluate(pagerCardInsetAudit)]
    run.findings = [...problems.map(msg => ({ rule: 'K13', el: null, mark: null, msg, allowed: null, count: 1 })), ...found.map(msg => ({ rule: 'K16', el: null, mark: null, msg, allowed: null, count: 1 }))]
    await page.locator('.rr-pager').first().screenshot({ path: resolve(outDir, `k16-${width}.png`) }).catch(() => undefined)
  } catch (error) {
    run.findings.push({ rule: 'K13', el: null, mark: null, msg: `ölçülemedi: ${String(error.message).split('\n')[0]}`, allowed: null })
  } finally { await context.close() }
  return run
}
if (!only || only.includes('sayfalama')) for (const width of widths.filter(width => width === 1440 || width === 375)) queue.push({ pager: true, width, theme: 'dark' })
// The footer of the Siparişler and İadeler cards (one page in the mock: only the summary) keeps the card's inset too.
async function pagerInsetRun({ width, theme, path }) {
  const run = { screen: 'sayfalama', path, width, theme, findings: [] }
  const { context, page, problems } = await openPage({ path, width, theme, ready: ['.rr-pager'] })
  try {
    run.findings = [...problems.map(msg => ({ rule: 'K13', el: null, mark: null, msg, allowed: null, count: 1 })), ...(await page.evaluate(pagerCardInsetAudit)).map(msg => ({ rule: 'K16', el: null, mark: null, msg: `${path}: ${msg}`, allowed: null, count: 1 }))]
  } catch (error) {
    run.findings.push({ rule: 'K13', el: null, mark: null, msg: `ölçülemedi: ${String(error.message).split('\n')[0]}`, allowed: null })
  } finally { await context.close() }
  return run
}
if (!only || only.includes('sayfalama')) for (const width of widths.filter(width => width === 1440 || width === 1085)) for (const path of ['/orders', '/returns']) queue.push({ pagerInset: true, width, theme: 'dark', path })

let selfTestFailures = []
try {
  selfTestFailures = flag('no-self-test') ? [] : await selfTest()
  await Promise.all(Array.from({ length: workers }, async () => { for (let job = queue.shift(); job; job = queue.shift()) runs.push(job.pagerInset ? await pagerInsetRun(job) : job.pager ? await pagerRun(job) : job.stability ? await stability(job, job.stability) : await measure(job)) }))
} finally { await browser.close(); await server.close() }

const order = new Map([...layoutScenarios.map((scenario, index) => [scenario.name, index]), ['durumlar-arasi-sabitlik-stock', 99], ['durumlar-arasi-sabitlik-price', 100], ['sayfalama', 101]])
runs.sort((a, b) => order.get(a.screen) - order.get(b.screen) || b.width - a.width || a.theme.localeCompare(b.theme))
const located = run => run.findings.filter(finding => finding.allowed === null).map(finding => ({ ...finding, screen: run.screen, width: run.width, theme: run.theme }))
// Every width gates, the tablet widths (tabletWidths) included.
const open = runs.flatMap(located)
const allowed = runs.reduce((sum, run) => sum + run.findings.filter(finding => finding.allowed !== null).length, 0)
const countByRule = list => Object.fromEntries(Object.keys(ruleNames).map(rule => [rule, list.filter(finding => finding.rule === rule).length]).filter(([, count]) => count))
const byRule = countByRule(open)
const seconds = ((Date.now() - started) / 1000).toFixed(1)
const out = file => relative(root, resolve(outDir, file)).replace(/\\/g, '/')
const ruleList = counts => Object.entries(counts).map(([rule, count]) => `${rule} ${count}`).join(', ')

// --baseline (CI): only a finding missing from layout-baseline.json fails the run. A partial run (--only, --widths,
// --themes) never rewrites the baseline: it did not measure everything the baseline records.
const partial = Boolean(only || option('widths') || option('themes'))
const baselineKeys = readBaseline(baselineFile)
const useBaseline = flag('baseline') || flag('write-baseline')
if (useBaseline && baselineKeys === null && !flag('write-baseline')) { console.error(`Taban dosyası yok: ${relative(root, baselineFile)} (bir kez --write-baseline ile yazın).`); process.exitCode = 2 }
const { fresh, known, gone } = compareWithBaseline(open, baselineKeys ?? [])
if (flag('write-baseline')) {
  if (partial) { console.error('Taban yalnız tam koşudan yazılır (--only, --widths, --themes olmadan).'); process.exitCode = 2 }
  else if (selfTestFailures.length) { console.error('Öz-test geçmeden taban yazılmaz.'); process.exitCode = 2 }
  else { const keys = nextBaseline(open, baselineKeys); writeBaseline(baselineFile, keys); console.log(`Düzen tabanı yazıldı: ${keys.length} bulgu${baselineKeys ? ` (önceki ${baselineKeys.length})` : ''}.`) }
}
const tag = finding => !useBaseline ? '' : fresh.includes(finding) ? 'YENİ ' : 'bilinen '

for (const line of selfTestFailures) console.log(line.startsWith('  ') ? line : `ÖZ-TEST ${line}`)
for (const f of open) console.log(`${tag(f)}${f.screen}@${f.width} ${f.theme} ${f.rule} ${ruleNames[f.rule]}  ${f.el ? `${f.el}: ` : ''}${f.msg}${f.count > 1 ? ` (×${f.count})` : ''}${f.picture ? `  → ${out(f.picture)}` : ''}`)
if (useBaseline && gone.length && !partial) console.log(`Tabanda olup artık oluşmayan ${gone.length} bulgu (düzeldi; tabanı küçültün: npm run test:layout -- --no-build --write-baseline):\n${gone.map(key => `  ${key}`).join('\n')}`)

writeFileSync(resolve(outDir, 'report.json'), `${JSON.stringify({ seconds: Number(seconds), selfTest: { passed: !selfTestFailures.length, failures: selfTestFailures }, totals: { open: open.length, allowed, byRule, ...(useBaseline ? { fresh: fresh.length, known: known.length, gone: gone.length } : {}) }, runs }, null, 2)}\n`)
const cell = text => String(text ?? '').replace(/\|/g, '\\|').replace(/\n/g, ' ')
const table = (list, marks) => ['| Ekran | Genişlik | Tema | Kural | Öğe | Ölçü | Görüntü |', '|---|---|---|---|---|---|---|',
  ...list.map(f => `| ${marks ? tag(f) : ''}${f.screen} | ${f.width} | ${f.theme} | ${f.rule} | ${cell(f.el)} | ${cell(f.msg)}${f.count > 1 ? ` (×${f.count})` : ''} | ${f.picture ? `[${f.picture}](${f.picture})` : ''} |`)]
writeFileSync(resolve(outDir, 'report.md'), [
  '# Düzen denetimi', '',
  `${runs.length} çekim, ${seconds} sn. Açık bulgu: ${open.length}${useBaseline ? ` (yeni ${fresh.length}, tabanda ${known.length})` : ''}${allowed ? `, izinli: ${allowed}` : ''}. Öz-test: ${selfTestFailures.length ? 'BAŞARISIZ' : 'geçti'}.`, '',
  ...(Object.keys(byRule).length ? ['| Kural | Bulgu |', '|---|---|', ...Object.entries(byRule).map(([rule, count]) => `| ${rule} ${ruleNames[rule]} | ${count} |`), ''] : []),
  ...(selfTestFailures.length ? ['## Öz-test', '', ...selfTestFailures.map(line => `- ${cell(line.trim())}`), ''] : []),
  ...(open.length ? ['## Bulgular', '', ...table(open, true), ''] : []),
  ...(useBaseline && gone.length && !partial ? ['## Tabanda olup artık oluşmayanlar', '', ...gone.map(key => `- ${cell(key)}`), ''] : []),
  '',
].join('\n'))

for (const line of stabilityOut.sort()) console.log(`sabitlik ${line}`)
if (missingFixtures.note()) console.log(missingFixtures.note())
console.log(`düzen: ${runs.length} çekim, ${seconds} sn; açık bulgu ${open.length}${Object.keys(byRule).length ? ` (${ruleList(byRule)})` : ''}${useBaseline ? `, yeni ${fresh.length} / tabanda ${known.length}${partial ? '' : ` / düzelen ${gone.length}`}` : ''}${allowed ? `, izinli ${allowed}` : ''}; öz-test ${selfTestFailures.length ? 'BAŞARISIZ' : 'geçti'} → ${out('report.md')}`)
const failing = flag('write-baseline') ? 0 : useBaseline ? fresh.length : open.length
process.exitCode = process.exitCode || (failing || selfTestFailures.length ? 1 : 0)
