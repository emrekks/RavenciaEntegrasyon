// Every window of the panel opens as one bottom sheet on a phone (owner, 6 Dec 2026): full width, anchored to the bottom (over
// the dock), rounded on top only, header and footer fixed with only the body scrolling, and a footer of equal 36 px buttons
// (two side by side, a third on its own row above them, a lone one full width). Opens every window the fixtures can reach
// (a press on each opener of each route of routes.mjs, windows only: popovers and menus are not windows) and measures it.
//   node tests/visual/phone-sheets.mjs [--dist dist] [--only products,orders] [--sizes 402x874] [--json out.json] [--shots dir] [--list]
// --shots writes one PNG per window kind (first of its kind); --list prints every window kind found (also without failures).
import { resolve } from 'node:path'
import { mkdirSync, writeFileSync } from 'node:fs'
import { chromium } from '@playwright/test'
import { chromiumExecutable } from './browser.mjs'
import { startStaticServer } from './server.mjs'
import { installApiMock } from './api-mock.mjs'
import { frozenNow } from './scenarios.mjs'
import { routes } from './routes.mjs'

const argv = process.argv.slice(2)
const option = name => { const index = argv.indexOf(`--${name}`); return index >= 0 && argv[index + 1] && !argv[index + 1].startsWith('--') ? argv[index + 1] : null }
const flag = name => argv.includes(`--${name}`)
const root = resolve(import.meta.dirname, '../..')
const only = option('only')?.split(',')
const sizes = (option('sizes') ?? '402x874').split(',').map(size => size.split('x').map(Number))
const workers = Number(option('workers') ?? 6)
const shots = option('shots') ? resolve(option('shots')) : null
if (shots) mkdirSync(shots, { recursive: true })
// The API is a mock, so a press writes nothing; only what leaves the page, prints or downloads is skipped.
const unsafe = /yazdır|etiket bas|çıkış|oturumu kapat|indir|excel|kopyala|görsel ekle|görseli (sağa|sola|modelin)/i

// Runs in the page: the openers worth pressing, one or two per kind.
function findOpeners({ max, unsafeSource }) {
  const unsafe = new RegExp(unsafeSource, 'i')
  const selector = ['main button:not([role="tab"]):not([role="option"]):not([role="switch"])', 'main [aria-haspopup]', 'main .rr-qbtn', 'main summary', '.rv-topbar button', 'main tbody tr:not(.rr-skeleton)'].join(',')
  const seen = new Map()
  const out = []
  ;[...document.querySelectorAll(selector)].forEach((element, index) => {
    if (element.closest('.rv-dock-layer, [inert], .rr-pager, nav, .rv-tabs')) return
    const rect = element.getBoundingClientRect()
    if (!rect.width || !rect.height || getComputedStyle(element).visibility === 'hidden') return
    if (element.disabled || element.getAttribute('aria-disabled') === 'true' || element.closest('a[href]')) return
    const text = (element.getAttribute('aria-label') || element.textContent || '').replace(/\s+/g, ' ').trim()
    if (unsafe.test(text) || unsafe.test(element.getAttribute('title') ?? '')) return
    const kind = [element.tagName, String(element.className).split(' ').filter(name => !/^(rr-on|is-)/.test(name)).slice(0, 2).join('.'), element.tagName === 'TR' ? '' : text.replace(/[\d.,:%₺]+/g, '#').slice(0, 24)].join('|')
    const count = seen.get(kind) ?? 0
    if (count >= max) return
    seen.set(kind, count + 1)
    out.push({ index, kind, text: text.slice(0, 48) })
  })
  return { selector, openers: out }
}
function markVisible() {
  window.__sheetSeen = new WeakSet()
  for (const element of document.querySelectorAll('body *')) { const rect = element.getBoundingClientRect(); if (rect.width && rect.height && getComputedStyle(element).visibility !== 'hidden') window.__sheetSeen.add(element) }
}
function prepare({ selector, index }) {
  const element = document.querySelectorAll(selector)[index]
  if (!element) return null
  element.scrollIntoView({ block: 'center', inline: 'nearest' })
  const r = element.getBoundingClientRect()
  return { x: r.left + Math.min(r.width / 2, 40), y: r.top + r.height / 2, count: document.querySelectorAll(selector).length }
}

// Runs in the page: the windows that opened (outermost newly shown dialog boxes outside a popover anchor) and their measures.
function measureWindows({ phone }) {
  const WINDOW = '[aria-modal="true"]'
  const isNew = element => !window.__sheetSeen.has(element)
  const shown = element => { const r = element.getBoundingClientRect(); const s = getComputedStyle(element); return r.width > 1 && r.height > 1 && s.visibility !== 'hidden' && Number(s.opacity) > 0.05 }
  const boxes = []
  for (const element of document.querySelectorAll(WINDOW)) {
    if (!shown(element) || element.closest('.rv-dock-layer, .rr-anchor, [data-layout-frame], .rv-mobile-drawer, .pm-select, .pf-field') || element.matches('.rv-fullmenu, .rv-drawer, .rv-notification-history, .image-lightbox')) continue
        let parent = element.parentElement
    let nested = false
    while (parent && parent !== document.body) { if (parent.matches(WINDOW) && shown(parent)) { nested = true; break } parent = parent.parentElement }
    if (nested) continue
    // A dialog already on the page before the press (the mobile nav) is not a window that opened.
    if (!isNew(element) && !element.querySelector('*') ) continue
    if (!isNew(element) && window.__sheetSeen.has(element)) continue
    boxes.push(element)
  }
  const sig = el => `${el.tagName.toLowerCase()}${typeof el.className === 'string' && el.className.trim() ? '.' + el.className.trim().split(/\s+/).filter(name => !/^(rr-on|is-|rr-closing)/.test(name)).slice(0, 3).join('.') : ''}`
  const view = { w: window.visualViewport?.width ?? innerWidth, h: window.visualViewport?.height ?? innerHeight }
  const dock = document.querySelector('.rv-dock-layer')
  const out = []
  for (const box of boxes) {
    const r = box.getBoundingClientRect()
    const cs = getComputedStyle(box)
    const problems = []
    const tol = 1.5
    // Parts: the footer is the last footer-like block holding buttons; the body is the scrolling box.
    const footers = [...box.querySelectorAll('footer, .rr-m-foot, .rr-sheet-f, [class*="-foot"], [class*="footer"], [class*="-actions"], [class$="-f"]')].filter(el => shown(el) && el.querySelector('button') && !el.closest('table, .rr-tblwrap, [role="listbox"]'))
    // The sheet's footer is a direct child of the box (or a sticky/absolute bar inside it, as the category window's); an action row inside
    // a pane (a form's buttons) is content, not the footer. The outermost candidate wins.
    const placed = footers.filter(el => el.parentElement === box || ['sticky', 'fixed', 'absolute'].includes(getComputedStyle(el).position))
    const foot = placed.filter(el => !placed.some(other => other !== el && other.contains(el))).sort((a, b) => b.getBoundingClientRect().bottom - a.getBoundingClientRect().bottom)[0] ?? null
    const heads = [...box.querySelectorAll('header, .rr-m-head, .rr-sheet-h, [class*="-head"]:not([class*="-heading"])')].filter(shown)
    const head = heads.sort((a, b) => a.getBoundingClientRect().top - b.getBoundingClientRect().top)[0] ?? null
    const scrollers = [box, ...box.querySelectorAll('*')].filter(el => /(auto|scroll)/.test(getComputedStyle(el).overflowY) && el.clientHeight > 40 && shown(el))
    const bodyEl = scrollers.sort((a, b) => b.clientHeight - a.clientHeight)[0] ?? null
    if (phone) {
      if (Math.abs(r.left) > tol || Math.abs(r.width - view.w) > tol) problems.push(`not full width (left ${r.left.toFixed(0)}, width ${r.width.toFixed(0)} of ${view.w.toFixed(0)})`)
      if (Math.abs(r.bottom - view.h) > tol) problems.push(`not at the bottom (bottom ${r.bottom.toFixed(0)} of ${view.h.toFixed(0)})`)
      if (r.top < 40 - tol) problems.push(`no strip of the page above (top ${r.top.toFixed(0)})`)
      const tl = parseFloat(cs.borderTopLeftRadius), tr = parseFloat(cs.borderTopRightRadius), bl = parseFloat(cs.borderBottomLeftRadius), br = parseFloat(cs.borderBottomRightRadius)
      if (Math.abs(tl - 14) > 0.5 || Math.abs(tr - 14) > 0.5 || bl > 0.5 || br > 0.5) problems.push(`corners ${tl}/${tr}/${bl}/${br} (want 14/14/0/0)`)
      const handle = getComputedStyle(box, '::before')
      if (!(parseFloat(handle.width) === 36 && parseFloat(handle.height) === 4) && !box.querySelector(':scope > .rr-grab, :scope > [data-grab]')) problems.push('no grab handle')
      if (dock && dock.querySelector('.rv-dock')) {
        const x = Math.min(Math.max(r.left + r.width / 2, 1), innerWidth - 1)
        const hit = document.elementFromPoint(x, view.h - 4)
        if (hit && hit.closest('.rv-dock-layer')) problems.push('the dock is drawn over the sheet')
      }
      if (foot) {
        const fr = foot.getBoundingClientRect()
        if (fr.bottom > r.bottom + tol || fr.bottom > view.h + tol) problems.push(`footer outside the sheet (bottom ${fr.bottom.toFixed(0)})`)
        // Fixed: at the bottom edge of the sheet (a sticky footer inside the scrolling body counts, it stays in place).
        if (Math.abs(fr.bottom - r.bottom) > 2.5) problems.push(`footer not at the sheet's bottom edge (footer bottom ${fr.bottom.toFixed(0)}, sheet bottom ${r.bottom.toFixed(0)})`)
        const buttons = [...foot.querySelectorAll('button')].filter(shown)
        const rects = buttons.map(button => button.getBoundingClientRect())
        buttons.forEach((button, i) => {
          const b = rects[i]
          const hit = document.elementFromPoint(b.left + b.width / 2, b.top + b.height / 2)
          if (!hit || !(button.contains(hit) || hit.contains(button))) problems.push(`button "${(button.textContent || '').trim().slice(0, 20)}" covered by ${sig(hit ?? document.body)}`)
          if (b.right > view.w + tol || b.left < -tol) problems.push(`button "${(button.textContent || '').trim().slice(0, 20)}" off the side`)
        })
        const heights = new Set(rects.map(b => Math.round(b.height)))
        if (rects.length && (heights.size > 1 || !heights.has(36))) problems.push(`footer button heights ${[...heights].join('/')} (want 36)`)
        const rows = [...new Set(rects.map(b => Math.round(b.top / 4)))].length
        const rowCounts = {}
        for (const b of rects) { const key = Math.round(b.top); rowCounts[key] = (rowCounts[key] ?? 0) + 1 }
        const perRow = Object.entries(rowCounts).sort((a, b) => a[0] - b[0]).map(([, n]) => n)
        const label = list => list.join('+')
        if (rects.length === 1 && Math.abs(rects[0].width - (fr.width - 24)) > 2) problems.push(`single button not full width (${rects[0].width.toFixed(0)} of ${(fr.width - 24).toFixed(0)})`)
        if (rects.length === 2 && perRow.length === 1 && Math.abs(rects[0].width - rects[1].width) > 1.5) problems.push(`two buttons of unequal width (${rects[0].width.toFixed(0)}/${rects[1].width.toFixed(0)})`)
        // Stacked rows are right only when two equal-width buttons would not fit side by side: the widest natural label decides.
        const natural = buttons.map(button => { const old = button.style.cssText; button.style.cssText += ';width:max-content;flex:none;'; const w = button.getBoundingClientRect().width; button.style.cssText = old; return w })
        const room = fr.width - 24
        const stackedOk = list => list.length >= 2 && Math.max(...list) * 2 + 8 > room
        if (rects.length === 3 && label(perRow) !== '1+2' && !(label(perRow) === '1+1+1' && stackedOk(natural.slice(1)))) problems.push(`three buttons laid out as ${label(perRow)} (want 1+2)`)
        if (rects.length === 2 && label(perRow) !== '2' && !(label(perRow) === '1+1' && stackedOk(natural))) problems.push(`two buttons laid out as ${label(perRow)} though both labels fit`)
        if (rects.length > 4 || rows > 3) problems.push(`${rects.length} footer buttons in ${rows} rows`)
        if (rects.length === 4 && label(perRow) !== '2+2') problems.push(`four buttons laid out as ${label(perRow)} (want 2+2)`)
        for (const button of buttons) if (button.scrollWidth > button.clientWidth + 1) problems.push(`button "${(button.textContent || '').trim().slice(0, 20)}" label clipped`)
        var footInfo = { sig: sig(foot), buttons: buttons.map(button => (button.textContent || '').trim().slice(0, 24)), rows: perRow, rect: [fr.left, fr.top, fr.width, fr.height].map(Math.round) }
      }
      if (head && head.getBoundingClientRect().top - r.top > 40) problems.push(`header not at the sheet's top (${(head.getBoundingClientRect().top - r.top).toFixed(0)} px under it)`)
      if (r.height < view.h - 40 && bodyEl && bodyEl.scrollHeight > bodyEl.clientHeight + 4 && r.top >= 40 + tol + 40) problems.push('short sheet scrolls inside (room left above)')
    }
    const skel = el => [...el.children].map(child => `${child.tagName.toLowerCase()}${typeof child.className === 'string' && child.className.trim() ? '.' + child.className.trim().split(/s+/).slice(0, 2).join('.') : ''}`).join(' ')
    out.push({ skel: skel(box), footSkel: foot ? skel(foot) : null, sig: sig(box), parent: sig(box.parentElement), rect: [r.left, r.top, r.width, r.height].map(Math.round), head: head ? sig(head) : null, body: bodyEl ? sig(bodyEl) : null, foot: footInfo ?? null, problems })
  }
  return out
}

const browser = await chromium.launch({ executablePath: await chromiumExecutable() })
const server = await startStaticServer(resolve(root, option('dist') ?? 'dist'))
const records = []
const failures = []
const kindsShot = new Set()
const slug = text => text.replace(/[^a-z0-9-]+/gi, '-').replace(/-+/g, '-').replace(/^-|-$/g, '').slice(0, 50)

async function newPage(width, height) {
  const phone = width <= 760
  const context = await browser.newContext({ viewport: { width, height }, locale: 'tr-TR', timezoneId: 'Europe/Istanbul', reducedMotion: 'reduce', hasTouch: phone, isMobile: phone })
  await context.route(url => !url.href.startsWith(server.origin), route => route.abort())
  const page = await context.newPage()
  await page.clock.setFixedTime(frozenNow)
  await installApiMock(page, { unhandled: new Set() })
  await page.addInitScript(() => { try { localStorage.setItem('ravencia.visualTheme', 'dark') } catch { /* no storage */ } })
  page.on('dialog', dialog => dialog.dismiss())
  return { context, page, phone }
}
async function load(page, path) {
  await page.goto(server.origin + path)
  await page.locator('.app-shell main').first().waitFor({ timeout: 15000 })
  await page.waitForLoadState('networkidle').catch(() => undefined)
  await page.waitForTimeout(300)
}

const queue = routes.filter(([name]) => !only || only.includes(name)).flatMap(route => sizes.map(size => [route, size]))
async function worker() {
  for (let job = queue.shift(); job; job = queue.shift()) {
    const [[name, path], [width, height]] = job
    const { context, page, phone } = await newPage(width, height)
    try {
      await load(page, path)
      const { selector, openers } = await page.evaluate(findOpeners, { max: 1, unsafeSource: unsafe.source })
      let dirty = false
      for (const opener of openers) {
        try {
          if (dirty) { await load(page, path); dirty = false }
          if (!await page.evaluate(prepare, { selector, index: opener.index })) continue
          await page.waitForTimeout(100)
          await page.evaluate(markVisible)
          const at = await page.evaluate(prepare, { selector, index: opener.index })
          if (phone) await page.touchscreen.tap(at.x, at.y); else await page.mouse.click(at.x, at.y)
          await page.waitForTimeout(450)
          if (!page.url().includes(path.split('?')[0])) { dirty = true; continue }
          const windows = await page.evaluate(measureWindows, { phone })
          for (const [i, window_] of windows.entries()) {
            records.push({ route: name, size: `${width}x${height}`, opener: opener.text || opener.kind, ...window_ })
            for (const problem of window_.problems) failures.push(`${name}@${width} "${opener.text || opener.kind}" -> ${window_.sig}: ${problem}`)
            if (shots && !kindsShot.has(window_.sig + '|' + (window_.foot?.rows ?? '')) ) {
              kindsShot.add(window_.sig + '|' + (window_.foot?.rows ?? ''))
              await page.screenshot({ path: resolve(shots, `${slug(window_.sig)}-${slug(name)}-${i}.png`) }).catch(() => undefined)
            }
          }
          await page.keyboard.press('Escape')
          await page.waitForTimeout(200)
          dirty = windows.length > 0 || (await page.evaluate(sel => document.querySelectorAll(sel).length, selector)) !== at.count
        } catch (error) { failures.push(`${name}@${width} "${opener.text || opener.kind}": ${String(error.message).split(/\r?\n/)[0]}`); dirty = true }
      }
    } catch (error) { failures.push(`${name}@${width}: ${String(error.message).split(/\r?\n/)[0]}`) }
    await context.close()
  }
}
// Windows the fixtures cannot reach (they need a selection, a publish flow...) are rebuilt from the real classes and measured in a real
// page: footers of one to four buttons, short and long labels, with and without a status note. Runs with --synthetic or without --only.
const filler = '<p>Satır satır uzun içerik.</p>'.repeat(60)
const synthetic = {
  'rv-modal, three choices, long labels': '<div class="rv-overlay" role="presentation"><section class="rv-modal invoice-confirm-modal invoice-no-due-modal rv-modal-stacked" role="dialog" aria-modal="true"><header><div><h2>Fatura Gerekmeyen Siparişler</h2></div></header><div class="rv-modal-body"><p>Seçimde iptal edilmiş siparişler var.</p></div><footer><button type="button" class="secondary">Vazgeç</button><button type="button" class="secondary rv-button-danger">Hepsini Kes</button><button type="button" class="primary">Bunları Atla ve Diğerlerini Kes</button></footer></section></div>',
  'rr-modal, three buttons, short labels': '<div class="rr-layer"><div class="rr-overlay" role="presentation"><div class="rr-modal rr-md" role="dialog" aria-modal="true"><header class="rr-m-head"><div><h2>Ürünü Kaydet</h2></div></header><div class="rr-m-body"><p>Kaydetmeden önce seçin.</p></div><footer class="rr-m-foot"><button type="button" class="rr-btn">Taslak Olarak Kaydet</button><button type="button" class="rr-btn">Vazgeç</button><button type="button" class="rr-btn rr-primary">Kaydet</button></footer></div></div></div>',
  'rr-modal, two long labels and a note': '<div class="rr-layer"><div class="rr-overlay" role="presentation"><div class="rr-modal rr-md" role="dialog" aria-modal="true"><header class="rr-m-head"><div><h2>Karşılaştırma</h2></div></header><div class="rr-m-body"><p>Metin.</p></div><footer class="rr-m-foot"><span class="rr-note">Bağlantı seçilmedi</span><button type="button" class="rr-btn">Vazgeç</button><button type="button" class="rr-btn rr-primary">Platformdan Ürünleri Karşılaştırmayı Başlat</button></footer></div></div></div>',
  'rr-modal, tall body, one button': `<div class="rr-layer"><div class="rr-overlay" role="presentation"><div class="rr-modal rr-lg" role="dialog" aria-modal="true"><header class="rr-m-head"><div><h2>Uzun İçerik</h2></div></header><div class="rr-m-body">${filler}</div><footer class="rr-m-foot"><button type="button" class="rr-btn rr-primary">Kapat</button></footer></div></div></div>`,
  'workspace-modal, tall body, two buttons': `<div class="workspace-modal-backdrop" role="presentation"><section class="workspace-modal" role="dialog" aria-modal="true"><header><div><h2>Pencere</h2></div><button type="button" class="modal-close" aria-label="Kapat">×</button></header><div class="workspace-modal-body">${filler}</div><footer><button type="button" class="secondary">Vazgeç</button><button type="button" class="primary">Kaydet</button></footer></section></div>`,
}
async function runSynthetic() {
  for (const [width, height] of sizes) {
    const { context, page, phone } = await newPage(width, height)
    try {
      await load(page, '/orders')
      for (const [name, html] of Object.entries(synthetic)) {
        await page.evaluate(markVisible)
        await page.evaluate(markup => { const holder = document.createElement('div'); holder.id = 'synthetic-window'; holder.innerHTML = markup; document.body.append(holder) }, html)
        await page.waitForTimeout(300)
        const windows = await page.evaluate(measureWindows, { phone })
        if (!windows.length) failures.push(`synthetic "${name}" did not render as a window`)
        for (const window_ of windows) {
          records.push({ route: 'synthetic', size: `${width}x${height}`, opener: name, ...window_ })
          for (const problem of window_.problems) failures.push(`synthetic@${width} "${name}" -> ${window_.sig}: ${problem}`)
          if (shots) await page.screenshot({ path: resolve(shots, `synthetic-${slug(name)}.png`) }).catch(() => undefined)
        }
        await page.evaluate(() => document.getElementById('synthetic-window')?.remove())
      }
    } catch (error) { failures.push(`synthetic@${width}: ${String(error.message).split(/\r?\n/)[0]}`) }
    await context.close()
  }
}
// Above 760 px the phone sheet rules must not leak: the order detail stays the full-screen sheet recorded on main (a box as big as the
// window at 0/0, square corners, no dimmed layer behind it). Its opener is hidden there, so it is pressed through the DOM.
async function checkDesktopOrderDetail() {
  for (const [width, height] of [[800, 900], [1024, 800], [1262, 897]]) {
    const { context, page } = await newPage(width, height)
    try {
      await load(page, '/orders')
      await page.locator('text=Detayları Aç').first().evaluate(element => element.click())
      await page.waitForTimeout(500)
      const box = await page.evaluate(() => {
        const sheet = document.querySelector('.rr-sheet.rr-sheet-full')
        if (!sheet) return null
        const r = sheet.getBoundingClientRect(); const cs = getComputedStyle(sheet); const layer = getComputedStyle(sheet.parentElement)
        return { rect: [r.left, r.top, r.width, r.height].map(Math.round), radius: cs.borderTopLeftRadius, layerBackground: layer.backgroundColor, layerPosition: layer.position }
      })
      const label = `order detail@${width}`
      if (!box) failures.push(`${label}: did not open`)
      else {
        if (box.rect.join() !== [0, 0, width, height].join()) failures.push(`${label}: sheet box ${box.rect.join('/')} (want 0/0/${width}/${height})`)
        if (parseFloat(box.radius) !== 0) failures.push(`${label}: sheet radius ${box.radius} (want 0)`)
        if (box.layerPosition === 'fixed' || !/rgba?\(0, 0, 0, 0\)|transparent/.test(box.layerBackground)) failures.push(`${label}: phone backdrop leaks (${box.layerPosition}, ${box.layerBackground})`)
      }
    } catch (error) { failures.push(`order detail@${width}: ${String(error.message).split(/\r?\n/)[0]}`) }
    await context.close()
  }
}
try {
  await Promise.all(Array.from({ length: workers }, worker))
  if (flag('synthetic') || !only) { await runSynthetic(); await checkDesktopOrderDetail() }
} finally { await browser.close(); await server.close() }
if (option('json')) writeFileSync(option('json'), JSON.stringify(records, null, 1))
const kinds = new Map()
for (const record of records) { const entry = kinds.get(record.sig) ?? { count: 0, routes: new Set(), problems: new Set(), footer: new Set() }; entry.count += 1; entry.routes.add(record.route); for (const p of record.problems) entry.problems.add(p.replace(/\d+/g, '#')); if (record.foot) entry.footer.add(`${record.foot.buttons.length}:${record.foot.rows.join('+')}`); kinds.set(record.sig, entry) }
if (flag('list') || failures.length) for (const [sig, entry] of [...kinds].sort()) console.log(`${entry.problems.size ? 'x' : 'ok'} ${sig} x${entry.count} [${[...entry.routes].slice(0, 4).join(',')}] footer ${[...entry.footer].join(' ') || '-'}${entry.problems.size ? '\n      ' + [...entry.problems].join('\n      ') : ''}`)
console.log(`${records.length} windows measured, ${kinds.size} kinds`)
for (const failure of failures.filter(line => !line.includes(' -> ')).slice(0, 20)) console.log(`  ${failure}`)
console.log(failures.length ? `Phone sheet failures: ${failures.length}` : 'phone sheets ok')
process.exitCode = failures.length ? 1 : 0
