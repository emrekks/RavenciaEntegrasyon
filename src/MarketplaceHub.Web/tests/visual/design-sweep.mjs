// The design-rule sweep: every route of routes.mjs at a phone, a laptop and a wide desktop, plus every window, sheet,
// menu and dropdown its openers open there, measured with the layout check's K rules (layout-rules.mjs, K3 replaced by
// D1) and the D rules of design-sweep-rules.mjs. Each finding names the element, the measurement against the rule and,
// for a size, radius, font, padding or gap, the CSS declaration that sets it (the static cascade model of cascade.mjs,
// matched inside the page).
//   npm run test:design                                     build, sweep, compare with design-sweep-allow.mjs (exit 1 on a new finding)
//   node tests/visual/design-sweep.mjs --no-build --only orders,returns --sizes 1262x800
//   node tests/visual/design-sweep.mjs --no-build --report <folder>   + bulgular.json, page and window pictures, crops
//   node tests/visual/design-sweep.mjs --no-build --write-allow       record today's findings as the page packages' backlog
//   npm run check:design-allow                                         the backlog may only shrink (scripts/design-sweep-allow-baseline.json)
//   node tests/visual/design-sweep.mjs --no-build --self-test-only     the rules' own test alone (design-selftest.mjs); every sweep runs it first, --no-self-test skips it
import { spawnSync } from 'node:child_process'
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { launchChromium } from './browser.mjs'
import { sweepCoverage } from './design-sweep-coverage.mjs'
import { missingFixtureReporter } from './fixture-coverage.mjs'
import { startStaticServer } from './server.mjs'
import { installApiMock } from './api-mock.mjs'
import { frozenNow } from './scenarios.mjs'
import { routes } from './routes.mjs'
import { auditConfig, auditLayout, ruleNames } from './layout-rules.mjs'
import { auditDesign, designConfig, designRuleNames, designSeverity, PHONE_MAX_WIDTH } from './design-sweep-rules.mjs'
import { designSelfTestHtml, designLayerSelfTestHtml, designChromeSelfTestHtml, judgeDesignSelfTest } from './design-selftest.mjs'
import { collect, wins, workingTree } from './cascade.mjs'
import { readWaitingPanels, settle } from './settle.mjs'

const argv = process.argv.slice(2)
const option = name => { const index = argv.indexOf(`--${name}`); return index >= 0 && argv[index + 1] && !argv[index + 1].startsWith('--') ? argv[index + 1] : null }
const flag = name => argv.includes(`--${name}`)
const root = resolve(import.meta.dirname, '../..')
const allowFile = resolve(import.meta.dirname, 'design-sweep-allow.mjs')
const baselineFile = resolve(root, 'scripts', 'design-sweep-allow-baseline.json')
const { designAllow } = await import(`./design-sweep-allow.mjs?${Date.now()}`)

if (flag('check-allow')) {
  const baseline = JSON.parse(readFileSync(baselineFile, 'utf8')).count
  const problems = []
  if (new Set(designAllow).size !== designAllow.length) problems.push('design-sweep-allow.mjs: aynı kayıt iki kez var')
  for (const key of designAllow) if (!/^(K\d+|D\d+)\|[a-z0-9-]+\|\d+\|(page|layer:.+)\|.+$/.test(key)) problems.push(`geçersiz kayıt: ${key}`)
  // Every remaining exception carries its reason: "rule|route" -> why the finding is the design, not a defect.
  const reasons = JSON.parse(readFileSync(baselineFile, 'utf8')).reasons ?? {}
  for (const key of designAllow) if (!reasons[key.split('|').slice(0, 2).join('|')]) problems.push(`istisnanın gerekçesi yok: ${key} (scripts/design-sweep-allow-baseline.json, reasons)`)
  if (designAllow.length > baseline) problems.push(`tasarım taraması istisnası arttı: ${designAllow.length} > ${baseline}; CSS'i düzeltin`)
  else if (designAllow.length < baseline) console.log(`Tasarım istisnası ${baseline} → ${designAllow.length} azaldı: tabanı düşürmek için --write-allow ile yeniden yazın.`)
  if (problems.length) { console.error(problems.join('\n')); process.exit(1) }
  console.log(`Tasarım taraması istisnaları temiz (${designAllow.length} kayıt, taban ${baseline}).`)
  process.exit(0)
}

const only = option('only')?.split(',')
const sizes = (option('sizes') ?? '402x874,1262x800,1920x1080').split(',').map(size => size.split('x').map(Number))
const workers = Number(option('workers') ?? 6)
const maxOpeners = Number(option('openers') ?? 14)
const report = option('report') ? resolve(option('report')) : null
const outDir = report ?? resolve(import.meta.dirname, '.out/design-sweep')
const started = Date.now()
for (const name of only ?? []) if (!routes.some(([route]) => route === name)) { console.error(`Bilinmeyen ekran: ${name}`); process.exit(2) }
if (!flag('no-build')) {
  const build = spawnSync('npx', ['vite', 'build', '--logLevel', 'warn'], { cwd: root, stdio: 'inherit', shell: process.platform === 'win32' })
  if (build.status !== 0) process.exit(build.status ?? 1)
}
for (const dir of ['', 'sayfalar', 'pencereler', 'kesitler']) mkdirSync(resolve(outDir, dir), { recursive: true })

// The CSS source of a measured value: every declaration of the properties a rule names, matched against the element.
const families = {
  'min-height': ['min-height', 'block-size', 'height'], height: ['height', 'block-size', 'min-height'], padding: ['padding', 'padding-top', 'padding-bottom', 'padding-left', 'padding-right', 'padding-block', 'padding-inline', 'padding-block-start', 'padding-block-end', 'padding-inline-start', 'padding-inline-end'],
  'border-radius': ['border-radius', 'border-top-left-radius', 'border-top-right-radius', 'border-bottom-left-radius', 'border-bottom-right-radius', 'border-start-start-radius', 'border-start-end-radius', 'border-end-start-radius', 'border-end-end-radius'],
  'font-size': ['font-size', 'font'], gap: ['gap', 'row-gap', 'column-gap', 'grid-gap'], width: ['width', 'max-width', 'flex', 'flex-basis', 'inline-size'], 'min-width': ['min-width', 'width', 'inline-size'],
  left: ['left', 'inset', 'inset-inline-start', 'translate', 'transform'], 'align-self': ['align-self', 'align-items', 'min-height', 'height'],
}
const ruleProp = { K4: 'border-radius', K14: 'font-size', K5: 'border-radius' }
const cascade = collect(workingTree(root))
const declarations = cascade.declarations.filter(d => !/:(hover|focus|focus-visible|focus-within|active|visited|target)\b|::/.test(d.selector))
const byProp = new Map()
for (const d of declarations) for (const [family, props] of Object.entries(families)) if (props.includes(d.property)) { if (!byProp.has(family)) byProp.set(family, []); byProp.get(family).push(d) }

function matchMarks({ items, candidates }) {
  const holds = media => media.split(' / ').every(part => part.startsWith('@media ') ? matchMedia(part.slice(7)).matches : part.startsWith('@supports ') ? (() => { try { return CSS.supports(part.slice(10)) } catch { return true } })() : true)
  const out = {}
  for (const { key, attr, mark, family } of items) {
    const el = document.querySelector(`[${attr}~="${mark}"]`)
    if (!el) continue
    out[key] = []
    for (const [index, selector, media] of candidates[family]) {
      let ok = false
      try { ok = el.matches(selector) } catch { ok = false }
      if (ok && (!media || holds(media))) out[key].push(index)
    }
  }
  return out
}
async function attribute(page, items) {
  if (!items.length) return {}
  const familiesNeeded = [...new Set(items.map(item => item.family))]
  const candidates = Object.fromEntries(familiesNeeded.map(family => [family, (byProp.get(family) ?? []).map((d, index) => [index, d.selector, d.media])]))
  const matched = await page.evaluate(matchMarks, { items, candidates })
  const out = {}
  for (const item of items) {
    const list = (matched[item.key] ?? []).map(index => byProp.get(item.family)[index])
    if (!list.length) continue
    const winner = list.reduce((best, d) => wins(d, best) >= 0 ? d : best)
    out[item.key] = `${winner.file}:${winner.line} ${winner.selector.length > 140 ? winner.selector.slice(0, 140) + '…' : winner.selector} { ${winner.property}: ${winner.value}${winner.important ? ' !important' : ''} }${winner.media ? ` [${winner.media.replace(/@media /g, '')}]` : ''}`
  }
  return out
}

// Openers worth pressing (the phone layers check's list plus every other button outside table rows), one or two per kind.
const unsafe = /yazdır|etiket bas|sil\b|silin|gönder|kaydet|onayla|uygula|iptal et|çıkış|oturumu kapat|sıfırla|yükle|aktar|başlat|bağlantıyı kes|eşitle|senkron|yeniden dene|tekrar gönder|faturala|kes$|indir|excel|çoğalt|kopyala|yenile|tümünü|temizle|filtrele|geri al|kapat|vazgeç/i
// The openers that announce a layer or a disclosure; any other button may well open nothing.
const promisesLayer = 'summary, [aria-expanded], [aria-haspopup]:not([aria-haspopup="false"]), .rr-vhover, .rr-omark[data-tip], .rr-reason-tip, .reports-tip-trigger, .connection-auth-badge, .rr-qbtn, .rv-filter-toggle'
function findOpeners({ max, unsafeSource }) {
  const unsafe = new RegExp(unsafeSource, 'i')
  const selector = [
    'main [aria-haspopup]:not([aria-haspopup="false"])', 'main [aria-expanded]', '.rv-topbar [aria-haspopup]:not([aria-haspopup="false"])', '.rv-topbar [aria-expanded]',
    'main .rr-vhover:not(.rr-vhover-none)', 'main .rr-omark[data-tip]', 'main .rr-reason-tip', 'main .reports-tip-host .reports-tip-trigger', 'main .connection-auth-badge', 'main .rr-qbtn',
    'main button.rv-filter-toggle', 'main summary', 'main button:not([role="tab"]):not([role="option"]):not([role="switch"])',
  ].join(',')
  const seen = new Map()
  const out = []
  ;[...document.querySelectorAll(selector)].forEach((element, index) => {
    if (element.closest('.rv-dock-layer, [inert], .rr-pager, nav, .rv-tabs')) return
    if (element.matches('main button') && !element.matches('[aria-haspopup], [aria-expanded], .rr-qbtn, .rv-filter-toggle') && element.closest('tbody tr, .rr-metrics')) return
    const rect = element.getBoundingClientRect()
    if (!rect.width || !rect.height || getComputedStyle(element).visibility === 'hidden') return
    if (element.matches('select') || element.disabled || element.getAttribute('aria-disabled') === 'true' || element.closest('a[href]')) return
    const text = (element.getAttribute('aria-label') || element.textContent || '').replace(/\s+/g, ' ').trim()
    if (unsafe.test(text) || unsafe.test(element.getAttribute('title') ?? '')) return
    const kind = [element.tagName, String(element.className).split(' ').filter(name => !/^(rr-on|is-)/.test(name)).slice(0, 2).join('.'), element.getAttribute('role'), element.getAttribute('aria-haspopup'), text.replace(/[\d.,:%₺]+/g, '#').slice(0, 24)].join('|')
    const count = seen.get(kind) ?? 0
    if (count >= max) return
    seen.set(kind, count + 1)
    out.push({ index, kind, text: text.slice(0, 48) })
  })
  return { selector, openers: out }
}
function markVisible() {
  window.__swSeen = new WeakSet()
  for (const element of document.querySelectorAll('body *')) { const rect = element.getBoundingClientRect(); if (rect.width && rect.height && getComputedStyle(element).visibility !== 'hidden') window.__swSeen.add(element) }
  window.__swHtml = document.body.childElementCount
}
// Puts the opener in the middle of the window; `still` only reads where it is now.
function prepareOpener({ selector, index, still }) {
  const element = document.querySelectorAll(selector)[index]
  if (!element) return null
  if (!still) element.scrollIntoView({ block: 'center', inline: 'nearest' })
  const r = element.getBoundingClientRect()
  return { x: r.left + Math.min(r.width / 2, 40), y: r.top + r.height / 2, left: r.left, width: r.width, field: element.matches('[aria-haspopup="listbox"], [role="combobox"]') || (element.matches('.rr-trigger, .rr-in, .rv-select, [class*="select-trigger"], [class*="-select"] > button') && Boolean(element.closest('.rr-fld, .rr-filters, label, form, .rr-m-body, [class*="field"]')) && !element.closest('.rr-actcell')), count: document.querySelectorAll(selector).length }
}
// Runs in the page right before a press: keeps the opener with the state it shows; false when the press would land on something
// else (a window, a sticky bar or the dock lies over the opener), so a missing layer says nothing about the opener.
function rememberOpener({ selector, index, x, y }) {
  const element = document.querySelectorAll(selector)[index]
  window.__swOpener = { element, expanded: element?.getAttribute('aria-expanded') ?? null, open: element?.closest('details')?.open ?? null }
  return Boolean(element?.contains(document.elementFromPoint(x, y)))
}
// Runs in the page after a press that showed no layer: did the opener promise one (promisesLayer)? A disclosure (a summary, an aria-expanded control
// that announces neither a popup nor a tip) opens in place, and an opener that was open closes: those must have changed their state.
function stayedShut(promises) {
  const { element, expanded, open } = window.__swOpener
  if (!element.matches(promises)) return false
  if (element.matches('summary')) return element.closest('details')?.open === open
  const inPlace = expanded !== null && !element.matches('[aria-haspopup]:not([aria-haspopup="false"]), [aria-describedby]')
  return inPlace || expanded === 'true' ? element.getAttribute('aria-expanded') === expanded : true
}

// The outermost newly shown layers (fixed / absolute boxes, dialogs, menus, listboxes, tips), marked data-sweep-layer.
function findLayers() {
  for (const el of document.querySelectorAll('[data-sweep-layer]')) el.removeAttribute('data-sweep-layer')
  const isNew = element => !window.__swSeen.has(element)
  const shown = element => { const r = element.getBoundingClientRect(); const s = getComputedStyle(element); return r.width > 1 && r.height > 1 && s.visibility !== 'hidden' && Number(s.opacity) > 0.05 }
  const layered = element => { const s = getComputedStyle(element); return s.position === 'fixed' || s.position === 'absolute' || element.matches(':popover-open, dialog[open], [role="dialog"], [role="menu"], [role="listbox"], [role="tooltip"], .rr-modal') }
  const layers = []
  for (const element of document.querySelectorAll('body *')) {
    if (!isNew(element) || !shown(element) || !layered(element) || element.closest('.rv-dock-layer, [data-layout-frame]')) continue
    let parent = element.parentElement; let nested = false
    while (parent && parent !== document.body) { if (isNew(parent) && shown(parent) && layered(parent)) { nested = true; break } parent = parent.parentElement }
    if (nested) continue
    const rect = element.getBoundingClientRect()
    if (rect.width < 24 || rect.height < 16) continue
    element.setAttribute('data-sweep-layer', String(layers.length))
    layers.push(element)
  }
  return layers.map(element => { const r = element.getBoundingClientRect(); const modal = element.querySelector('.rr-modal, [role="dialog"], [role="alertdialog"]') ?? element; const m = modal.getBoundingClientRect(); return { cls: `${element.tagName.toLowerCase()}.${String(element.className).trim().split(/\s+/).slice(0, 2).join('.')}`, role: element.getAttribute('role') ?? modal.getAttribute('role'), rect: [r.left, r.top, r.width, r.height], box: [m.left, m.top, m.width, m.height] } })
}
function describeMarks(marks) {
  const stateClass = /^(rr-on|is-|active$|open$|rr-open|selected$|rr-closing|has-)/
  const sigOf = el => el.tagName.toLowerCase() + (typeof el.className === 'string' ? el.className.trim().split(/\s+/).filter(name => name && !stateClass.test(name)).slice(0, 3).map(name => '.' + name).join('') : '')
  const pathOf = el => { const parts = []; for (let node = el; node && node !== document.body && parts.length < 4; node = node.parentElement) { const sig = sigOf(node); if (sig.includes('.') || node === el) parts.unshift(sig) } return parts.join(' > ') }
  const ellipsis = el => [el, ...el.querySelectorAll('*')].some(node => getComputedStyle(node).textOverflow === 'ellipsis' && node.scrollWidth > node.clientWidth + 1)
  return Object.fromEntries(marks.map(mark => { const el = document.querySelector(`[data-layout-mark~="${mark}"]`); return [mark, el ? { sig: sigOf(el), path: pathOf(el), ellipsis: ellipsis(el) } : null] }))
}

const missingFixtures = await missingFixtureReporter()
const browser = await launchChromium()
const server = await startStaticServer(resolve(root, option('dist') ?? 'dist'))
const findings = []
const captures = []
const unreachable = []
const covered = []
const statsAll = { fonts: {}, gaps: {}, paddings: {} }
const merge = (into, from) => { for (const [key, value] of Object.entries(from)) { const entry = into[key] ??= { count: 0, sigs: [] }; entry.count += value.count; for (const sig of value.sigs) if (entry.sigs.length < 8 && !entry.sigs.includes(sig)) entry.sigs.push(sig) } }
const slug = text => text.replace(/[^a-z0-9-]+/gi, '-').replace(/-+/g, '-').replace(/^-|-$/g, '').slice(0, 40)

async function newPage(width, height) {
  const phone = width <= PHONE_MAX_WIDTH
  const context = await browser.newContext({ viewport: { width, height }, locale: 'tr-TR', timezoneId: 'Europe/Istanbul', reducedMotion: 'reduce', hasTouch: phone, isMobile: phone })
  await context.route(url => !url.href.startsWith(server.origin), route => route.abort())
  const page = await context.newPage()
  await page.clock.setFixedTime(frozenNow)
  const unhandled = new Set()
  await installApiMock(page, { unhandled })
  await page.addInitScript(() => { try { localStorage.setItem('ravencia.visualTheme', 'dark') } catch { /* no storage */ } })
  // A "leave with unsaved changes?" question (beforeunload) is accepted so the next load opens; any other dialog is dismissed.
  page.on('dialog', dialog => dialog.type() === 'beforeunload' ? dialog.accept() : dialog.dismiss())
  return { context, page, phone, unhandled }
}
async function load(page, path) {
  await page.goto(server.origin + path)
  await page.locator('.app-shell main').first().waitFor({ timeout: 15000 })
  await page.waitForLoadState('networkidle').catch(() => undefined)
  await readWaitingPanels(page)
  await page.waitForFunction(() => !document.querySelector('[data-deferred], [aria-busy="true"]'), null, { timeout: 10000 }).catch(() => undefined)
  await page.waitForTimeout(300)
  await settle(page)
}

// One audit (the page, or the layers just opened): K rules (K3 replaced by D1) and D rules, with their CSS sources.
async function audit(page, { route, width, height, phone, where, layer, trigger }) {
  await page.evaluate(() => { for (const el of document.querySelectorAll('[data-layout-mark], [data-sweep-mark]')) { el.removeAttribute('data-layout-mark'); el.removeAttribute('data-sweep-mark') } })
  const k = (await page.evaluate(auditLayout, auditConfig({ scope: layer ? '[data-sweep-layer]' : null }))).filter(finding => finding.rule !== 'K3')
  const described = await page.evaluate(describeMarks, k.filter(finding => finding.mark).map(finding => finding.mark))
  // An icon-gap finding on a label whose other line ends in an ellipsis measures the label's hidden overflow, not drawn text.
  for (const finding of k) if (finding.rule === 'K2' && /ikon–yazı/.test(finding.msg) && described[finding.mark]?.ellipsis) finding.drop = true
  const { findings: d, stats } = await page.evaluate(auditDesign, designConfig({ scope: layer ? '[data-sweep-layer]' : null, layer, trigger, phone }))
  if (!layer) { merge(statsAll.fonts, stats.fonts); merge(statsAll.gaps, stats.gaps); merge(statsAll.paddings, stats.paddings) }
  const list = [
    ...k.filter(finding => !finding.drop).map(finding => ({ rule: finding.rule, sig: described[finding.mark]?.sig ?? null, path: described[finding.mark]?.path ?? null, text: (finding.el ?? '').replace(/^[^"]*"?|"$/g, ''), msg: finding.msg, attr: 'data-layout-mark', mark: finding.mark, prop: ruleProp[finding.rule] ?? null })),
    ...d.map(finding => ({ ...finding, attr: 'data-sweep-mark' })),
  ]
  // The same measurement on many alike elements (every row's chip) is one finding with a count.
  const alike = new Map()
  for (const finding of list) {
    const key = `${finding.rule}|${finding.sig}|${finding.msg.replace(/[\d.]+ ?px/g, '#')}`
    if (alike.has(key)) alike.get(key).count += 1
    else alike.set(key, { ...finding, count: 1 })
  }
  // The label designer's canvas (print artwork in mm, resize handles) is not panel UI.
  const unique = [...alike.values()].filter(finding => !/lbl-sheet|shipping-designer-(resize|rotate)-handle|shipping-designer-block/.test(`${finding.path ?? ''} ${finding.sig ?? ''}`))
  const sources = await attribute(page, unique.filter(finding => finding.mark && finding.prop && families[finding.prop]).slice(0, 400).map((finding, index) => ({ key: String(index), attr: finding.attr, mark: finding.mark, family: finding.prop, finding })).map(({ finding, ...item }) => { finding.key = item.key; return item }))
  for (const finding of unique) finding.source = finding.key !== undefined ? sources[finding.key] ?? null : null
  return unique.map(finding => ({ ...finding, route, width, height, where, sev: severity(finding, phone) }))
}
function severity(finding, phone) {
  if (finding.rule === 'K1') return phone ? 'high' : 'medium'
  if (finding.rule === 'K2') return /kesil|ellipsis olmadan|rakam/.test(finding.msg) ? 'high' : 'medium'
  if (finding.rule === 'K13') return 'high'
  if (finding.rule === 'D1') return finding.value > 50 ? 'high' : 'medium'
  if (['K4', 'K14'].includes(finding.rule)) return 'low'
  if (['K5', 'K6', 'K9', 'K11'].includes(finding.rule)) return 'medium'
  return designSeverity[finding.rule] ?? 'low'
}
async function crop(page, finding, name) {
  const box = await page.evaluate(({ attr, mark, label }) => {
    const el = document.querySelector(`[${attr}~="${mark}"]`)
    if (!el) return null
    el.scrollIntoView({ block: 'center', inline: 'nearest' })
    const r = el.getBoundingClientRect()
    const frame = document.createElement('div'); frame.dataset.layoutFrame = ''
    frame.style.cssText = `position:fixed;z-index:2147483647;pointer-events:none;left:${r.left - 2}px;top:${r.top - 2}px;width:${r.width + 4}px;height:${r.height + 4}px;outline:2px solid magenta;`
    const tag = document.createElement('div'); tag.dataset.layoutFrame = ''; tag.textContent = label
    tag.style.cssText = `position:fixed;z-index:2147483647;pointer-events:none;left:${Math.max(0, Math.min(r.left, innerWidth - 260))}px;top:${Math.min(r.bottom + 4, innerHeight - 40)}px;max-width:${Math.max(260, r.width)}px;padding:2px 6px;font:600 11px/1.3 system-ui,sans-serif;color:#fff;background:magenta;border-radius:4px;`
    document.body.append(frame, tag)
    return { x: r.left, y: r.top, width: r.width, height: r.height + 40 }
  }, { attr: finding.attr, mark: finding.mark, label: `${finding.rule} ${finding.msg}`.slice(0, 160) })
  if (!box) return null
  const viewport = page.viewportSize()
  const x = Math.max(0, Math.floor(box.x - 60)); const y = Math.max(0, Math.floor(box.y - 60))
  const clip = { x, y, width: Math.max(1, Math.min(viewport.width, Math.ceil(box.x + box.width + 60)) - x), height: Math.max(1, Math.min(viewport.height, Math.ceil(box.y + box.height + 60)) - y) }
  let saved = null
  await page.screenshot({ path: resolve(outDir, 'kesitler', name), clip, type: 'jpeg', quality: 70 }).then(() => { saved = `kesitler/${name}` }).catch(() => undefined)
  await page.evaluate(() => { for (const el of document.querySelectorAll('[data-layout-frame]')) el.remove() })
  return saved
}
const rank = { high: 0, medium: 1, low: 2 }
async function cropWorst(page, list, base) {
  if (!report) return
  const worst = list.filter(finding => finding.mark && finding.sev !== 'low').sort((a, b) => rank[a.sev] - rank[b.sev]).slice(0, 3)
  for (const [index, finding] of worst.entries()) finding.crop = await crop(page, finding, `${base}-${finding.rule}-${index + 1}.jpg`)
}

// The rules' own test (design-selftest.mjs): a bad and a good sample of every rule that once judged wrongly, in a real page.
async function selfTest() {
  const { context, page } = await newPage(1262, 800)
  try {
    await load(page, '/orders')
    await page.evaluate(html => document.querySelector('.app-shell main section.content')?.insertAdjacentHTML('afterbegin', html), designSelfTestHtml)
    await settle(page)
    const { findings: measured } = await page.evaluate(auditDesign, designConfig({ scope: '.dt-fixture' }))
    const located = await page.evaluate(list => list.map(finding => ({ rule: finding.rule, msg: finding.msg, case: finding.mark ? document.querySelector(`[data-sweep-mark~="${finding.mark}"]`)?.closest('[data-case]')?.dataset.case ?? null : null })), measured)
    await page.evaluate(html => document.body.insertAdjacentHTML('beforeend', html), designLayerSelfTestHtml + designChromeSelfTestHtml)
    const { findings: layerMeasured } = await page.evaluate(auditDesign, designConfig({ scope: '.dt-layer', layer: true }))
    located.push(...await page.evaluate(list => list.map(finding => ({ rule: finding.rule, msg: finding.msg, case: finding.mark ? document.querySelector(`[data-sweep-mark~="${finding.mark}"]`)?.closest('[data-case]')?.dataset.case ?? null : null })), layerMeasured))
    const failures = judgeDesignSelfTest(located)
    if (failures.length) failures.push(...located.map(finding => `  (öz-test bulgusu) ${finding.case ?? '-'} ${finding.rule}: ${finding.msg}`))
    return failures
  } finally { await context.close() }
}

// One press of an opener. A busy machine draws a layer late or loses the click: a promised layer gets 3 s here, and the caller
// presses once more on a fresh page that has come to rest (a scroll closes a tip) before it
// counts as not opening.
async function pressOpener(page, { path, phone, selector, opener, again = false }) {
  const at = await page.evaluate(prepareOpener, { selector, index: opener.index })
  if (!at) return { at }
  await page.waitForTimeout(again ? 1500 : 120)
  await page.evaluate(markVisible)
  const at2 = await page.evaluate(prepareOpener, { selector, index: opener.index, still: again })
  const pressable = await page.evaluate(rememberOpener, { selector, index: opener.index, x: at2.x, y: at2.y })
  if (phone) await page.touchscreen.tap(at2.x, at2.y); else await page.mouse.click(at2.x, at2.y)
  await page.waitForTimeout(400)
  if (!page.url().includes(path.split('?')[0])) return { at, covered: !pressable, left: true }
  let layers = await page.evaluate(findLayers)
  let shut = false
  for (let wait = 0; pressable && !layers.length && (shut = await page.evaluate(stayedShut, promisesLayer)) && wait < 10; wait += 1) {
    await page.waitForTimeout(300)
    layers = await page.evaluate(findLayers)
  }
  return { at, at2, layers, covered: !pressable, shut: shut && !layers.length }
}

const queue = routes.filter(([name]) => !only || only.includes(name)).flatMap(route => sizes.map(size => ({ route, size })))
async function job({ route: [name, path], size: [width, height] }) {
  const { context, page, phone, unhandled } = await newPage(width, height)
  const capture = { route: name, path, width, height, layers: [], openers: 0 }
  const base = `${slug(name)}-${width}`
  try {
    await load(page, path)
    if (await page.locator('.rv-state.is-error, [role="alert"].rv-state').count()) findings.push({ rule: 'K13', route: name, width, height, where: 'page', sig: null, msg: 'hata ekranı', sev: 'high', count: 1 })
    for (const request of unhandled) if (missingFixtures.reports(request)) findings.push({ rule: 'K13', route: name, width, height, where: 'page', sig: null, msg: `fixture yok: ${request} (yanıtı tests/visual/fixtures/ altına ekleyin)`, sev: 'low', count: 1 })
    const list = await audit(page, { route: name, width, height, phone, where: 'page', layer: false })
    await cropWorst(page, list, `${base}-sayfa`)
    findings.push(...list)
    if (report) {
      // The shell scrolls inside main: the picture takes a window as tall as that scroller's content (at most 6000 px).
      const tall = await page.evaluate(() => { scrollTo(0, 0); let scroller = null; for (const node of document.querySelectorAll('.app-shell, .app-shell *')) if (node.clientHeight > innerHeight / 2 && /(auto|scroll)/.test(getComputedStyle(node).overflowY) && node.scrollHeight > node.clientHeight + 2 && (!scroller || node.scrollHeight - node.clientHeight > scroller.scrollHeight - scroller.clientHeight)) scroller = node; return Math.max(document.documentElement.scrollHeight, innerHeight + (scroller ? scroller.scrollHeight - scroller.clientHeight : 0)) })
      if (tall > height + 2) { await page.setViewportSize({ width, height: Math.min(6000, tall) }); await settle(page) }
      await page.screenshot({ path: resolve(outDir, 'sayfalar', `${base}.jpg`), fullPage: true, type: 'jpeg', quality: 55 }).catch(() => undefined)
      if (tall > height + 2) { await page.setViewportSize({ width, height }); await settle(page) }
      capture.picture = `sayfalar/${base}.jpg`
    }
    if (flag('no-layers')) return
    const { selector, openers } = await page.evaluate(findOpeners, { max: 1, unsafeSource: unsafe.source })
    capture.openers = openers.length
    let dirty = false
    let opened = 0
    const pending = openers.slice(0, maxOpeners * 3)
    const again = new Set()
    const pressed = new Set()
    for (let opener = pending.shift(); opener && opened < maxOpeners; opener = pending.shift()) {
      const before = opened
      let measured = null
      try {
        if (dirty) { await load(page, path); dirty = false }
        let press = await pressOpener(page, { path, phone, selector, opener })
        if (press.shut) { await load(page, path); press = await pressOpener(page, { path, phone, selector, opener, again: true }) }
        const { at, at2, layers } = press
        if (!at) continue
        pressed.add(opener)
        if (press.covered && !layers?.length) covered.push(`${name}@${width}x${height} "${opener.text || opener.kind}"`)
        if (press.shut) findings.push({ rule: 'D0', route: name, width, height, where: `layer:${opener.kind}`, opener: opener.text || opener.kind, sig: null, msg: 'basıldı, hiçbir şey açılmadı', sev: 'high', count: 1 })
        if (press.left || !layers.length) { dirty = true; continue }
        opened += 1
        await settle(page)
        const where = `layer:${opener.kind}`
        const list = await audit(page, { route: name, width, height, phone, where, layer: true, trigger: { left: at2.left, width: at2.width, field: at2.field } })
        for (const finding of list) finding.opener = opener.text || opener.kind
        const n = capture.layers.length + 1
        await cropWorst(page, list, `${base}-pencere${n}`)
        const entry = { opener: opener.text || opener.kind, kind: opener.kind, layers: layers.map(layer => `${layer.cls}${layer.role ? `[${layer.role}]` : ''}`), findings: list.length }
        if (report) {
          const [x, y, w, h] = layers[0].box
          const viewport = page.viewportSize()
          const clip = w >= viewport.width - 2 && h >= viewport.height - 2 ? undefined : { x: Math.max(0, x - 16), y: Math.max(0, y - 16), width: Math.min(viewport.width - Math.max(0, x - 16), w + 32), height: Math.min(viewport.height - Math.max(0, y - 16), h + 32) }
          await page.screenshot({ path: resolve(outDir, 'pencereler', `${base}-${n}.jpg`), type: 'jpeg', quality: 60, ...(clip && clip.width > 4 && clip.height > 4 ? { clip } : {}) }).then(() => { entry.picture = `pencereler/${base}-${n}.jpg` }).catch(() => undefined)
        }
        measured = { entry, list }
        await page.keyboard.press('Escape')
        await page.waitForTimeout(180)
        // A reload before the next opener when anything stayed open or the openers changed (their indices were taken on the fresh page).
        dirty = (await page.evaluate(findLayers)).length > 0 || (await page.evaluate(sel => document.querySelectorAll(sel).length, selector)) !== at.count
      } catch (error) {
        dirty = true
        // A busy machine can throw once (a page that moved on under the measurement): tried once more on a fresh page, then it counts.
        if (!again.has(opener)) { again.add(opener); pending.unshift(opener); opened = before; continue }
        const message = String(error.message).split(/\r?\n/)[0]
        capture.layers.push({ opener: opener.text || opener.kind, error: message })
        findings.push({ rule: 'D0', route: name, width, height, where: `layer:${opener.kind}`, opener: opener.text || opener.kind, sig: null, msg: `ölçülemedi: ${message}`, sev: 'high', count: 1 })
      }
      if (measured) { capture.layers.push(measured.entry); findings.push(...measured.list) }
    }
    capture.unpressed = openers.filter(opener => !pressed.has(opener)).map(opener => opener.text || opener.kind)
  } catch (error) {
    unreachable.push(`${name}@${width}: ${String(error.message).split(/\r?\n/)[0]}`)
    findings.push({ rule: 'K13', route: name, width, height, where: 'page', sig: null, msg: `ölçülemedi: ${String(error.message).split(/\r?\n/)[0]}`, sev: 'high', count: 1 })
  } finally { await context.close(); captures.push(capture) }
  process.stdout.write(`. ${name}@${width} (${capture.layers.length} katman)\n`)
}
let selfTestFailures = []
try {
  if (!flag('no-self-test')) selfTestFailures = await selfTest()
  if (flag('self-test-only')) queue.length = 0
  await Promise.all(Array.from({ length: workers }, async () => { for (let next = queue.shift(); next; next = queue.shift()) await job(next) }))
} finally { await browser.close(); await server.close() }
for (const line of selfTestFailures) console.log(line.startsWith('  ') ? line : `ÖZ-TEST ${line}`)
if (flag('self-test-only')) { console.log(`tasarım öz-testi ${selfTestFailures.length ? 'BAŞARISIZ' : 'geçti'}`); process.exit(selfTestFailures.length ? 1 : 0) }

const allNames = { ...ruleNames, ...designRuleNames, D0: 'denetim hatası' }
const keyOf = finding => `${finding.rule}|${finding.route}|${finding.width}|${finding.where === 'page' ? 'page' : `layer:${slug(finding.where.slice(6))}`}|${finding.sig ?? finding.msg.slice(0, 40)}`
for (const finding of findings) { finding.key = keyOf(finding); delete finding.attr; delete finding.mark }
const allowed = new Set(designAllow)
const open = findings.filter(finding => !allowed.has(finding.key))
const coverage = sweepCoverage(captures)
const seconds = ((Date.now() - started) / 1000).toFixed(0)
const byRule = {}
for (const finding of findings) byRule[finding.rule] = (byRule[finding.rule] ?? 0) + 1
writeFileSync(resolve(outDir, 'bulgular.json'), `${JSON.stringify({ when: new Date().toISOString(), seconds: Number(seconds), sizes, routes: captures.length, layers: coverage.layers, openers: coverage.openers, unpressed: coverage.unpressed, byRule, ruleNames: allNames, unreachable, stats: statsAll, captures: captures.sort((a, b) => a.route.localeCompare(b.route) || a.width - b.width), findings }, null, 1)}\n`)
if (flag('write-allow')) {
  if (only || option('sizes')) { console.error('--write-allow yalnız tam taramada (--only / --sizes olmadan)'); process.exit(2) }
  const keys = [...new Set(findings.map(finding => finding.key))].sort()
  const baseline = (() => { try { return JSON.parse(readFileSync(baselineFile, 'utf8')).count } catch { return Infinity } })()
  if (keys.length > baseline) { console.error(`İstisna yalnız azalabilir: ${keys.length} > ${baseline}`); process.exit(1) }
  writeFileSync(allowFile, `// The design sweep's backlog (design-sweep.mjs): findings recorded for the page work packages, one key per\n// rule | route | width | page or layer | element. The list may only shrink (npm run check:design-allow): fix the CSS and\n// write it again with --write-allow; never add a key by hand.\nexport const designAllow = [\n${keys.map(key => `  ${JSON.stringify(key)},`).join('\n')}\n]\n`)
  const reasons = (() => { try { return JSON.parse(readFileSync(baselineFile, 'utf8')).reasons ?? {} } catch { return {} } })()
  writeFileSync(baselineFile, `${JSON.stringify({ count: keys.length, reasons }, null, 2)}\n`)
  console.log(`design-sweep-allow.mjs yazıldı: ${keys.length} kayıt`)
}
if (covered.length) console.log(`Üstü örtülü olduğu için bir şey açılmayınca yargılanmayan açıcılar (${covered.length}):\n  ${covered.join('\n  ')}`)
if (coverage.lines.length) console.log(`Basılmadığı için yargılanmayan açıcılar (${coverage.unpressed}; ekran başına en çok ${maxOpeners} pencere):\n  ${coverage.lines.join('\n  ')}`)
const perRule = Object.entries(byRule).sort().map(([rule, count]) => `${rule} ${count}`).join(', ')
for (const finding of open.slice(0, Number(option('print') ?? 60))) console.log(`${finding.route}@${finding.width} ${finding.where === 'page' ? '' : `[${finding.opener}] `}${finding.rule} ${allNames[finding.rule] ?? ''}  ${finding.path ?? finding.sig ?? ''}: ${finding.msg}${finding.count > 1 ? ` (×${finding.count})` : ''}${finding.source ? `  ← ${finding.source}` : ''}`)
console.log(`tasarım taraması: ${captures.length} çekim, ${coverage.layers} katman${coverage.unmeasured ? ` (${coverage.unmeasured} ölçülemedi)` : ''}, ${coverage.openers} açıcının ${coverage.unpressed} tanesine basılmadı, ${seconds} sn; bulgu ${findings.length} (${perRule}); yeni (istisnada olmayan) ${open.length}${unreachable.length ? `; açılamayan ${unreachable.length}` : ''} → ${resolve(outDir, 'bulgular.json')}`)
if (missingFixtures.note()) console.log(missingFixtures.note())
process.exitCode = (open.length && !flag('write-allow')) || selfTestFailures.length ? 1 : 0
