// Every layer that opens on a phone stays whole and usable: a tip, popover, dropdown, menu, date picker, sheet or window
// opened from any opener of the routes in routes.mjs (an [aria-haspopup] / [aria-expanded] control, a touch tip, a field's
// "?", a row's quick edit) must sit inside the visual viewport, above the bottom dock (or with the dock hidden), unclipped by an
// ancestor's overflow, not squeezed into a sliver with a tiny inner scroll, without widening the page, and a window's footer
// buttons must be reachable. Each opener is scrolled to just above the dock first (the worst place: a layer that opens
// downwards there used to run under the dock) and tapped with a touch tap.
//   node tests/visual/phone-layers.mjs [--dist dist] [--only products,orders] [--sizes 402x874,375x812] [--json out.json] [--max 3] [--slow 6]
// --insets emulates the iPhone 16 Pro safe areas (59 px top, 34 px bottom); two popovers still run under the dock there (invoice İşlemler menu, Arayüz teması list).
// --desktop 1280x800 measures the same openers with a mouse click and writes their rects (to compare placements before and after).
import { resolve } from 'node:path'
import { writeFile } from 'node:fs/promises'
import { launchChromium } from './browser.mjs'
import { startStaticServer } from './server.mjs'
import { installApiMock } from './api-mock.mjs'
import { frozenNow } from './scenarios.mjs'
import { routes } from './routes.mjs'
import { readWaitingPanels, waitForLayerAtRest, waitForStill } from './settle.mjs'
import { groupsOf, runPool } from './work-pool.mjs'

const args = Object.fromEntries(process.argv.slice(2).reduce((pairs, value, index, all) => {
  if (value.startsWith('--')) pairs.push([value.slice(2), all[index + 1] && !all[index + 1].startsWith('--') ? all[index + 1] : 'true'])
  return pairs
}, []))
const root = resolve(import.meta.dirname, '../..')
const only = args.only ? new Set(args.only.split(',')) : null
const desktop = args.desktop ? args.desktop.split('x').map(Number) : null
const sizes = desktop ? [desktop] : (args.sizes ?? '402x874,375x812').split(',').map(size => size.split('x').map(Number))
const perKind = Number(args.max ?? 2)
// Where the opener is put before the tap: just above the dock, and at 60 % and 85 % of the room above it.
const positions = (args.positions ?? 'low,0.6,0.85').split(',').map(value => value === 'low' ? value : Number(value))
// Controls whose press writes, prints or leaves the page are never pressed.
const unsafe = /yazdır|etiket bas|sil\b|silin|gönder|kaydet|onayla|uygula|iptal et|çıkış|oturumu kapat|sıfırla|yükle|aktar|başlat|bağlantıyı kes|eşitle|senkron|yeniden dene|tekrar gönder|faturala|kes$/i

// Runs in the page: the openers worth pressing, deduplicated by kind.
function findOpeners({ max, unsafeSource }) {
  const unsafe = new RegExp(unsafeSource, 'i')
  const selector = [
    'main [aria-haspopup]:not([aria-haspopup="false"])', 'main [aria-expanded]', '.rv-topbar [aria-haspopup]:not([aria-haspopup="false"])', '.rv-topbar [aria-expanded]',
    'main .rr-vhover:not(.rr-vhover-none)', 'main .rr-omark[data-tip]', 'main .rr-metrics article.rr-metric-tipped .rr-tip-mark', 'main .rr-reason-tip',
    'main .reports-tip-host .reports-tip-trigger', 'main .connection-auth-badge', 'main [aria-describedby^="rr-row-tip"]','main .rr-qbtn',
    'main button.rv-filter-toggle', 'main summary',
  ].join(',')
  const seen = new Map()
  const out = []
  const all = [...document.querySelectorAll(selector)]
  all.forEach((element, index) => {
    if (element.closest('.rv-dock-layer, [inert]')) return
    const rect = element.getBoundingClientRect()
    if (!rect.width || !rect.height || getComputedStyle(element).visibility === 'hidden') return
    if (element.matches('select') || element.disabled || element.getAttribute('aria-disabled') === 'true') return
    const text = (element.getAttribute('aria-label') || element.textContent || '').replace(/\s+/g, ' ').trim()
    if (unsafe.test(text) || unsafe.test(element.getAttribute('title') ?? '')) return
    if (element.closest('a[href]')) return
    const kind = [element.tagName, String(element.className).split(' ').slice(0, 2).join('.'), element.getAttribute('role'), element.getAttribute('aria-haspopup'), text.replace(/[\d.,:%₺]+/g, '#').slice(0, 24)].join('|')
    const count = seen.get(kind) ?? 0
    if (count >= max) return
    seen.set(kind, count + 1)
    out.push({ index, kind, text: text.slice(0, 48) })
  })
  return { selector, openers: out }
}

// Runs in the page: marks what is visible now, so the layer that opens can be told from the page around it.
function markVisible() {
  window.__swSeen = new WeakSet()
  for (const element of document.querySelectorAll('body *')) {
    const rect = element.getBoundingClientRect()
    if (rect.width && rect.height && getComputedStyle(element).visibility !== 'hidden') window.__swSeen.add(element)
  }
}

// Runs in the page right before a press: keeps the opener with the state it shows; answers what the press would land on when that is
// something else (a window, a sticky bar or the dock lies over the opener), so a missing layer says nothing about the opener.
function rememberOpener({ selector, index, x, y }) {
  const element = document.querySelectorAll(selector)[index]
  window.__swOpener = { element, expanded: element?.getAttribute('aria-expanded') ?? null, open: element?.closest('details')?.open ?? null }
  const hit = document.elementFromPoint(x, y)
  if (element?.contains(hit)) return null
  return hit ? `${hit.tagName.toLowerCase()}.${String(hit.getAttribute('class') ?? '').trim().split(/\s+/).slice(0, 3).join('.')}` : 'nothing'
}
// Runs in the page after a press that showed no layer: did the opener promise one? A disclosure (a summary, an aria-expanded control
// that announces neither a popup nor a tip) opens in place, and an opener that was open closes: those must have changed their state.
function stayedShut() {
  const { element, expanded, open } = window.__swOpener
  if (element.matches('summary')) return element.closest('details')?.open === open
  const inPlace = expanded !== null && !element.matches('[aria-haspopup]:not([aria-haspopup="false"]), [aria-describedby]')
  return inPlace || expanded === 'true' ? element.getAttribute('aria-expanded') === expanded : true
}

// Runs in the page: does the opener announce a layer (a popup or a tip), and not open a part of the page in place?
function announcesLayer() { return window.__swOpener.element.matches('[aria-haspopup]:not([aria-haspopup="false"]), [aria-describedby]') }

// Runs in the page: puts the opener just above the dock (or the bottom of the window); `still` only reads where it is now.
function placeLow({ selector, index, at, still }) {
  const element = document.querySelectorAll(selector)[index]
  if (!element) return false
  // A variant table as tall as a real product's (the fixtures have one or two colours): 12 rows, so it opens upward over
  // the list's filter row and tabs when its card is low on the screen.
  const body = element.matches('.rr-vhover') ? element.querySelector('.rr-vtab tbody') : null
  if (body && body.rows.length) while (body.rows.length < 12) body.append(body.rows[0].cloneNode(true))
  const dock = document.querySelector('.rv-dock')
  const dockTop = dock && getComputedStyle(dock).visibility !== 'hidden' ? dock.getBoundingClientRect().top : innerHeight
  let scroller = element.parentElement
  while (scroller && !(/(auto|scroll)/.test(getComputedStyle(scroller).overflowY) && scroller.scrollHeight > scroller.clientHeight + 2)) scroller = scroller.parentElement
  scroller ??= document.scrollingElement
  for (let pass = 0; pass < 3 && !still; pass += 1) {
    const rect = element.getBoundingClientRect()
    const goal = at === 'low' ? dockTop - 12 : Math.round(dockTop * at)
    const delta = (at === 'low' ? rect.bottom : rect.top + rect.height / 2) - goal
    if (Math.abs(delta) < 2) break
    scroller.scrollTop += delta
    if (scroller !== document.scrollingElement) { const again = element.getBoundingClientRect(); document.scrollingElement.scrollTop += (at === 'low' ? again.bottom : again.top + again.height / 2) - goal }
  }
  const rect = element.getBoundingClientRect()
  return { x: rect.left + Math.min(rect.width / 2, 40), y: rect.top + rect.height / 2, top: rect.top, bottom: rect.bottom, width: rect.width }
}

// Runs in the page: what opened, and what is wrong with it.
function measureLayers({ phone, openerWidth = Infinity }) {
  const vv = window.visualViewport
  const view = { left: vv ? vv.offsetLeft : 0, top: vv ? vv.offsetTop : 0, width: vv ? vv.width : innerWidth, height: vv ? vv.height : innerHeight }
  const dock = document.querySelector('.rv-dock-layer')
  const dockShown = Boolean(phone && dock && !dock.hasAttribute('inert') && getComputedStyle(dock).visibility !== 'hidden')
  const dockTop = dockShown ? Math.min(...[...dock.querySelectorAll('.rv-dock, .rv-dock-panel, .rv-dock-top')].map(el => el.getBoundingClientRect()).filter(r => r.height).map(r => r.top), innerHeight) : innerHeight
  const isNew = element => !window.__swSeen.has(element)
  const shown = element => { const r = element.getBoundingClientRect(); const s = getComputedStyle(element); return r.width > 1 && r.height > 1 && s.visibility !== 'hidden' && Number(s.opacity) > 0.05 }
  const layered = element => { const s = getComputedStyle(element); return s.position === 'fixed' || s.position === 'absolute' || element.matches(':popover-open, dialog[open], [role="dialog"], [role="menu"], [role="listbox"], [role="tooltip"]') }
  const layers = []
  for (const element of document.querySelectorAll('body *')) {
    if (!isNew(element) || !shown(element) || !layered(element)) continue
    if (element.closest('.rv-dock-layer')) continue
    // The outermost newly shown layer only.
    let parent = element.parentElement, nested = false
    while (parent && parent !== document.body) { if (isNew(parent) && shown(parent) && layered(parent)) { nested = true; break } parent = parent.parentElement }
    if (nested) continue
    const rect = element.getBoundingClientRect()
    if (rect.width < 24 || rect.height < 16) continue
    // A full-window backdrop is not the layer; the box inside it is.
    layers.push(element)
  }
  const describe = element => `${element.tagName.toLowerCase()}${element.className && typeof element.className === 'string' ? '.' + element.className.trim().split(/\s+/).slice(0, 3).join('.') : ''}${element.getAttribute('role') ? `[role=${element.getAttribute('role')}]` : ''}`
  const results = []
  for (const layer of layers) {
    const rect = layer.getBoundingClientRect()
    const problems = []
    const tol = 1
    // A backdrop that fills the window: measure its content box(es) instead.
    const fills = rect.width >= view.width - 2 && rect.height >= view.height - 2
    const boxes = fills ? [...layer.querySelectorAll(':scope > *, :scope > * > *')].filter(child => shown(child) && child.getBoundingClientRect().height > 40).slice(0, 1) : [layer]
    const box = boxes[0] ?? layer
    const r = box.getBoundingClientRect()
    if (r.left < view.left - tol || r.right > view.left + view.width + tol) problems.push(`sideways out of the window (${r.left.toFixed(0)}..${r.right.toFixed(0)} of ${view.width.toFixed(0)})`)
    if (r.top < view.top - tol) problems.push(`above the window (top ${r.top.toFixed(0)})`)
    if (r.bottom > view.top + view.height + tol) problems.push(`below the window (bottom ${r.bottom.toFixed(0)} of ${view.height.toFixed(0)})`)
    else if (dockShown && r.bottom > dockTop + tol && r.top < dockTop) {
      // Under the dock unless the layer itself is drawn over it.
      const x = Math.min(Math.max(r.left + r.width / 2, 1), innerWidth - 1)
      const y = Math.min((r.bottom + dockTop) / 2 + 1, innerHeight - 1)
      const hit = document.elementFromPoint(x, y)
      if (hit && hit.closest('.rv-dock-layer')) problems.push(`under the dock (bottom ${r.bottom.toFixed(0)}, dock top ${dockTop.toFixed(0)})`)
    }
    // Clipped by an ancestor's overflow (up to the nearest fixed ancestor or the top layer).
    if (!layer.matches(':popover-open, dialog[open]') && getComputedStyle(layer).position !== 'fixed') {
      let ancestor = layer.parentElement
      while (ancestor && ancestor !== document.body && ancestor !== document.documentElement) {
        const s = getComputedStyle(ancestor)
        if (s.overflowX !== 'visible' || s.overflowY !== 'visible' || s.contain.includes('paint')) {
          const a = ancestor.getBoundingClientRect()
          const cutY = r.top < a.top - tol || r.bottom > a.bottom + tol
          const cutX = r.left < a.left - tol || r.right > a.right + tol
          if ((cutY && s.overflowY !== 'visible') || (cutX && s.overflowX !== 'visible') || ((cutX || cutY) && s.overflowX === 'clip')) { problems.push(`clipped by ${describe(ancestor)} (${a.top.toFixed(0)}..${a.bottom.toFixed(0)})`); break }
        }
        if (s.position === 'fixed') break
        ancestor = ancestor.parentElement
      }
    }
    // Covered: a grid of points inside the visible part of the layer must hit the layer itself, not a sticky bar, a
    // filter row or a card painted over it. Hit testing sees pointer-events: none elements too (a sheet set in the page).
    // A backdrop that fills the window is not checked (the window on it is its own layer); nor is a hit on another layer
    // that opened with this one (a window's own sheet).
    if (!(fills && box === layer)) {
      const hitStyle = document.createElement('style')
      hitStyle.textContent = '*, *::before, *::after { pointer-events: auto !important; }'
      document.head.append(hitStyle)
      const covers = new Map()
      const x0 = Math.max(r.left, 0) + 4, x1 = Math.min(r.right, innerWidth) - 4
      const y0 = Math.max(r.top, 0) + 4, y1 = Math.min(r.bottom, dockShown ? dockTop : innerHeight, innerHeight) - 4
      if (x1 > x0 && y1 > y0) for (let i = 0; i < 6; i += 1) for (let j = 0; j < 6; j += 1) {
        const x = x0 + (x1 - x0) * i / 5, y = y0 + (y1 - y0) * j / 5
        const hit = document.elementFromPoint(x, y)
        if (!hit || box.contains(hit) || layer.contains(hit) || isNew(hit)) continue
        const name = describe(hit)
        if (!covers.has(name)) covers.set(name, Math.round(y))
      }
      hitStyle.remove()
      if (covers.size) problems.push(`covered by ${[...covers].slice(0, 4).map(([name, y]) => `${name} at y ${y}`).join(', ')}`)
    }
    // Squeezed: a low box that scrolls its content inside.
    const scrollers = [box, ...box.querySelectorAll('*')].filter(el => { const s = getComputedStyle(el); return /(auto|scroll)/.test(s.overflowY) && el.scrollHeight > el.clientHeight + 4 && el.clientHeight > 0 })
    for (const scroller of scrollers.slice(0, 1)) {
      const sr = scroller.getBoundingClientRect()
      const visibleRoom = Math.min(view.height, dockTop) - 24
      if (sr.height < 140 && scroller.scrollHeight > sr.height + 8 && scroller.scrollHeight <= visibleRoom) problems.push(`squeezed: ${describe(scroller)} ${sr.height.toFixed(0)} px tall scrolls ${scroller.scrollHeight} px that would fit`)
    }
    if (r.width < Math.min(180, view.width - 24) && r.width < openerWidth - 1 && layer.matches('[role="dialog"], [role="menu"], [role="listbox"], .rr-sheet, .rr-modal')) problems.push(`narrow: ${r.width.toFixed(0)} px`)
    // Buttons of a window or sheet (outside its scrolling body) are reachable. A layer that scrolls as a whole (a date
    // picker) only has to keep its footer's buttons in view.
    const boxScrolls = /(auto|scroll)/.test(getComputedStyle(box).overflowY) && box.scrollHeight > box.clientHeight + 4
    for (const button of box.querySelectorAll('button')) {
      if (!shown(button)) continue
      if (boxScrolls && !button.closest('footer, [class*="foot"], [class*="-f "], [class$="-f"]')) continue
      let inScroller = false
      for (let p = button.parentElement; p && p !== box; p = p.parentElement) if (/(auto|scroll)/.test(getComputedStyle(p).overflowY)) { inScroller = true; break }
      if (inScroller) continue
      const b = button.getBoundingClientRect()
      const y = b.top + b.height / 2, x = b.left + b.width / 2
      if (y < 0 || y > innerHeight || x < 0 || x > innerWidth) { problems.push(`button "${(button.textContent || button.getAttribute('aria-label') || '').trim().slice(0, 24)}" off screen`); continue }
      const hit = document.elementFromPoint(x, y)
      if (hit && !button.contains(hit) && !hit.contains(button) && hit.closest('.rv-dock-layer')) problems.push(`button "${(button.textContent || '').trim().slice(0, 24)}" under the dock`)
    }
    // A layer of its own: it says what it is, floats over the page, or was put into something that stood there before the press. Anything
    // else came with a new part of the page around it.
    const own = layer.matches(':popover-open, dialog[open], [role="dialog"], [role="alertdialog"], [role="menu"], [role="listbox"], [role="tooltip"]') || getComputedStyle(layer).position === 'fixed' || !isNew(layer.parentElement)
    results.push({ own, layer: describe(box), rect: [r.left, r.top, r.width, r.height].map(v => Math.round(v)), problems })
  }
  const overflow = document.documentElement.scrollWidth > innerWidth + 1 ? `page scrolls sideways ${document.documentElement.scrollWidth}/${innerWidth}` : null
  return { results, overflow, dockTop: Math.round(dockTop), dockShown }
}

const browser = await launchChromium()
const server = await startStaticServer(resolve(root, args.dist ?? 'dist'))
const failures = []
const records = []
const covered = []

async function newPage(width, height) {
  const phone = width <= 760
  const context = await browser.newContext({ viewport: { width, height }, locale: 'tr-TR', timezoneId: 'Europe/Istanbul', reducedMotion: 'reduce', hasTouch: phone, isMobile: phone })
  await context.route(url => !url.href.startsWith(server.origin), route => route.abort())
  const page = await context.newPage()
  await page.clock.setFixedTime(frozenNow)
  await installApiMock(page, { unhandled: new Set() })
  // --slow 6: the page's own thread that many times slower, as on a busy runner (what draws late or opens late shows here every time).
  if (args.slow) await (await context.newCDPSession(page)).send('Emulation.setCPUThrottlingRate', { rate: Number(args.slow) })
  // A "leave with unsaved changes?" question (beforeunload) is accepted so the next load opens; any other dialog is dismissed.
  page.on('dialog', dialog => dialog.type() === 'beforeunload' ? dialog.accept() : dialog.dismiss())
  // --insets: iPhone 16 Pro in a Home Screen app, 59 px safe area on top and 34 px at the bottom (the layers must clear both).
  if (phone && args.insets) { const client = await context.newCDPSession(page); await client.send('Emulation.setSafeAreaInsetsOverride', { insets: { top: 59, bottom: 34, left: 0, right: 0 } }).catch(() => undefined) }
  return { context, page, phone }
}

async function load(page, path) {
  await page.goto(server.origin + path)
  await page.locator('.app-shell main').first().waitFor({ timeout: 15000 })
  await page.waitForLoadState('networkidle').catch(() => undefined)
  await readWaitingPanels(page)
  await waitForStill(page)
}

// One press of an opener. A busy machine draws a layer late or loses the tap: a promised layer gets 3 s here, and is measured only once it
// is there and stands still. `shut`: it never came. `late`: beside the promised layer the page drew parts of itself, so what is measured is
// not the layer alone. `covered`: something lay over the opener, so what opened may be another control's. For all three the caller
// presses once more on a fresh page that has come to rest (a scroll closes a tip); an opener covered again is judged as it is.
async function pressOpener(page, { path, phone, selector, opener, again = false }) {
  const place = { selector, index: opener.index, at: opener.at }
  let at = await page.evaluate(placeLow, place)
  // An earlier press put the opener away (a section it closed, a tab it changed): the fresh page has it again.
  if (!at?.width) { await load(page, path); at = await page.evaluate(placeLow, place) }
  if (!at?.width) return { at: null }
  await page.waitForTimeout(150)
  if (again) { await page.waitForTimeout(1500); at = await page.evaluate(placeLow, { ...place, still: true }) }
  await page.evaluate(markVisible)
  const over = await page.evaluate(rememberOpener, { selector, index: opener.index, x: at.x, y: at.y })
  const pressable = !over
  if (phone) await page.touchscreen.tap(at.x, at.y); else await page.mouse.click(at.x, at.y)
  await page.waitForTimeout(450)
  if (!page.url().includes(path.split('?')[0])) return { at, left: true }
  const measure = () => page.evaluate(measureLayers, { phone, openerWidth: at.width })
  const opened = async () => (await measure()).results.some(result => result.own)
  let shut = false
  for (let wait = 0; pressable && (shut = !await opened() && await page.evaluate(stayedShut)) && wait < 10; wait += 1) await page.waitForTimeout(300)
  await waitForLayerAtRest(page)
  const measured = await measure()
  const late = pressable && !shut && await page.evaluate(announcesLayer) ? measured.results.filter(result => !result.own).map(result => result.layer) : []
  return { at, measured, covered: over, shut, late }
}

// A route's openers are found on its first page and pressed in groups, each on a page of its own.
const openersPerPage = 6
const jobs = routes.filter(([name]) => !only || only.has(name)).flatMap(route => sizes.map(size => ({ route, size })))
async function run({ route, size, group }, add) {
  const [name, path] = route, [width, height] = size
  const { context, page, phone } = await newPage(width, height)
  try {
    await load(page, path)
    let found = group
    if (!found) {
      const { selector, openers } = await page.evaluate(findOpeners, { max: perKind, unsafeSource: unsafe.source })
      const [first, ...rest] = groupsOf(openers, openersPerPage)
      add(rest.map(openers => ({ route, size, group: { selector, openers } })))
      found = { selector, openers: first ?? [] }
    }
    const { selector, openers } = found
    let dirty = false
    for (const opener of openers.flatMap(item => positions.map(at => ({ ...item, at })))) {
      if (dirty || !page.url().endsWith(path.replace(/^\//, '')) && !page.url().includes(path)) { await load(page, path); dirty = false }
      const label = `${name}@${width}x${height} "${opener.text || opener.kind}" (${opener.at})`
      try {
        let press = await pressOpener(page, { path, phone, selector, opener })
        if (press.shut || press.late?.length || press.covered) { await load(page, path); press = await pressOpener(page, { path, phone, selector, opener, again: true }) }
        const { at, measured } = press
        if (!at) { failures.push(`${label}: the opener is not on the page any more`); continue }
        if (press.covered) covered.push(`${label}: under ${press.covered}`)
        if (press.left) { dirty = true; continue }
        if (press.shut) { failures.push(`${label}: did not open (pressed twice, 3 s each)`); dirty = true; continue }
        if (press.late.length) { failures.push(`${label}: the page drew parts of itself while it opened, twice (${press.late.slice(0, 3).join(', ')}): not measured`); dirty = true; continue }
        for (const result of measured.results) {
          records.push({ route: name, size: `${width}x${height}`, opener: opener.text || opener.kind, at: opener.at, dockTop: measured.dockTop, anchor: [Math.round(at.top), Math.round(at.bottom)], ...result })
          for (const problem of result.problems) failures.push(`${label} -> ${result.layer}: ${problem}`)
        }
        if (measured.overflow && measured.results.length) failures.push(`${label}: ${measured.overflow}`)
        // Close: Esc, then a tap on the top bar's empty middle; reload when something is still open.
        await page.keyboard.press('Escape')
        await page.waitForTimeout(200)
        const still = await page.evaluate(measureLayers, { phone })
        if (still.results.length) dirty = true
      } catch (error) { failures.push(`${label}: ${String(error.message).split(/\r?\n/)[0]}`); dirty = true }
    }
  } catch (error) { failures.push(`${name}@${width}: ${String(error.message).split(/\r?\n/)[0]}`) }
  await context.close()
}
try {
  await runPool(jobs, Number(args.workers ?? 12), run)
} finally { await browser.close(); await server.close() }
if (args.json) await writeFile(args.json, JSON.stringify(records, null, 1))
console.log(`${records.length} opened layers measured`)
if (covered.length) console.log(`Openers under something else, so not judged when nothing opened (${covered.length}):\n  ${covered.join('\n  ')}`)
console.log(failures.length ? `Phone layer failures:\n  ${failures.join('\n  ')}` : 'phone layers ok')
process.exitCode = failures.length && !desktop ? 1 : 0
