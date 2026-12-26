// Every window of the panel opens as one bottom sheet on a phone (owner, 6 Dec 2026): full width, anchored to the bottom (over
// the dock), rounded on top only, header and footer fixed with only the body scrolling, and a footer of equal 36 px buttons
// (two side by side, a third on its own row above them, a lone one full width). Opens every window the fixtures can reach
// (a press on each opener of each route of routes.mjs, windows only: popovers and menus are not windows) and measures it.
//   node tests/visual/phone-sheets.mjs [--dist dist] [--only products,orders] [--sizes 402x874] [--json out.json] [--shots dir] [--list] [--no-scrolled] [--slow 6]
// Every route also runs phone-scrolled-layers.mjs (the layers over a scrolled page, bar shown and slid away); --no-scrolled leaves it out.
// --shots writes one PNG per window kind (first of its kind); --list prints every window kind found (also without failures).
import { resolve } from 'node:path'
import { mkdirSync, writeFileSync } from 'node:fs'
import { launchChromium } from './browser.mjs'
import { startStaticServer } from './server.mjs'
import { installApiMock } from './api-mock.mjs'
import { frozenNow } from './scenarios.mjs'
import { routes } from './routes.mjs'
import { readWaitingPanels, waitForLayerAtRest, waitForStill } from './settle.mjs'
import { checkScrolledLayer, scrolledLayerParts } from './phone-scrolled-layers.mjs'
import { groupsOf, runPool } from './work-pool.mjs'

const argv = process.argv.slice(2)
const option = name => { const index = argv.indexOf(`--${name}`); return index >= 0 && argv[index + 1] && !argv[index + 1].startsWith('--') ? argv[index + 1] : null }
const flag = name => argv.includes(`--${name}`)
const root = resolve(import.meta.dirname, '../..')
const only = option('only')?.split(',')
const sizes = (option('sizes') ?? '402x874').split(',').map(size => size.split('x').map(Number))
const workers = Number(option('workers') ?? 10)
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
// Runs in the page right before a press: keeps the opener with the state it shows; false when the press would land on something
// else (a window, a sticky bar or the dock lies over the opener), so a missing layer says nothing about the opener.
function rememberOpener({ selector, index, x, y }) {
  const element = document.querySelectorAll(selector)[index]
  window.__swOpener = { element, expanded: element?.getAttribute('aria-expanded') ?? null, open: element?.closest('details')?.open ?? null }
  return Boolean(element?.contains(document.elementFromPoint(x, y)))
}
// Runs in the page after a press that showed no window: did the opener announce something (a popup, a tip, a disclosure) that never
// came? The popup may be a menu, a list or a tip: any newly shown one counts, as does a changed aria-expanded of a disclosure.
function stayedShut() {
  const { element, expanded, open } = window.__swOpener
  if (element.matches('summary')) return element.closest('details')?.open === open
  const popup = element.matches('[aria-haspopup]:not([aria-haspopup="false"]), [aria-expanded][aria-describedby]')
  if (!popup || expanded === 'true') return expanded !== null && element.getAttribute('aria-expanded') === expanded
  return !window.__newLayer()
}
// Runs in the page: window.__newLayer tells whether a window, menu, list or tip shows that was not there at the last markVisible.
function defineNewLayer() {
  window.__newLayer = () => [...document.querySelectorAll('[role="dialog"], [role="menu"], [role="listbox"], [role="tooltip"], :popover-open')].some(layer => {
    const r = layer.getBoundingClientRect()
    return r.width > 1 && r.height > 1 && getComputedStyle(layer).visibility !== 'hidden' && !window.__sheetSeen.has(layer)
  })
}
// Puts the opener in the middle of the window; `still` only reads where it is now.
function prepare({ selector, index, still }) {
  const element = document.querySelectorAll(selector)[index]
  if (!element) return null
  if (!still) element.scrollIntoView({ block: 'center', inline: 'nearest' })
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
  const bottomProbe = document.createElement('div')
  bottomProbe.style.cssText = 'position:fixed;bottom:0;left:0;width:1px;height:env(safe-area-inset-bottom,0px);visibility:hidden'
  document.body.append(bottomProbe)
  const insetBottomEarly = bottomProbe.getBoundingClientRect().height
  bottomProbe.remove()
  const topProbe = document.createElement('div')
  topProbe.style.cssText = 'position:fixed;top:0;left:0;width:1px;height:env(safe-area-inset-top,0px);visibility:hidden'
  document.body.append(topProbe)
  const insetTop = topProbe.getBoundingClientRect().height
  topProbe.remove()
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
      // A sheet that fills the whole screen (the quick edit windows, owner 17 Dec 2026: the list needs the height) has no strip above it and its header sits under the safe area.
      // Only a sheet that says so (class rr-qe-fullscreen) may fill the screen: it must really reach the top, and then has no strip above it.
      const fullScreen = box.classList.contains('rr-qe-fullscreen')
      if (fullScreen && r.top > tol) problems.push(`marked full-screen sheet does not reach the top (top ${r.top.toFixed(0)})`)
      if (!fullScreen && r.top < 56 + insetTop - tol) problems.push(`no strip of the page above (top ${r.top.toFixed(0)}, want at least ${56 + insetTop})`)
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
        const buttons = [...foot.querySelectorAll('button')].filter(shown).filter(button => !button.closest('.rr-qe-bar'))
        const rects = buttons.map(button => button.getBoundingClientRect())
        buttons.forEach((button, i) => {
          const b = rects[i]
          const hit = document.elementFromPoint(b.left + b.width / 2, b.top + b.height / 2)
          if (!hit || !(button.contains(hit) || hit.contains(button))) problems.push(`button "${(button.textContent || '').trim().slice(0, 20)}" covered by ${sig(hit ?? document.body)}`)
          if (b.bottom > r.bottom - insetBottomEarly + 0.5) problems.push(`button "${(button.textContent || '').trim().slice(0, 20)}" in the home bar zone (bottom ${b.bottom.toFixed(0)}, limit ${(r.bottom - insetBottomEarly).toFixed(0)})`)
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
      // The invisible 36 px tap areas never enlarge the visible cross nor make the header scroll.
      if (head) {
        if (head.scrollWidth > head.clientWidth + 1 || head.scrollHeight > head.clientHeight + 1) problems.push(`header overflows (${head.scrollWidth}x${head.scrollHeight} in ${head.clientWidth}x${head.clientHeight})`)
        const cross = head.querySelector('.modal-close, [aria-label*="Kapat"]')
        if (cross) { const c = cross.getBoundingClientRect(); if (c.width > 44.5 || c.height > 44.5) problems.push(`close cross is ${c.width.toFixed(0)}x${c.height.toFixed(0)} px`) }
      }
      const headGap = head ? head.getBoundingClientRect().top - r.top - (fullScreen ? insetTop : 0) : 0
      if (fullScreen && head && head.getBoundingClientRect().top < insetTop - tol) problems.push('header under the clock (inside the safe area)')
      if (head && headGap > 40) problems.push(`header not at the sheet's top (${headGap.toFixed(0)} px under it)`)
      if (r.height < view.h - 40 && bodyEl && bodyEl.scrollHeight > bodyEl.clientHeight + 4 && r.top > 56 + insetTop + tol + 2) problems.push('short sheet scrolls inside (room left above)')
    }
    // The end of the body clears the phone's rounded corners and home bar: scrolled to its end, the last content ends 12 px (plus the
    // bottom inset) above the sheet's bottom edge, or above the footer.
    const probe = document.createElement('div')
    probe.style.cssText = 'position:fixed;bottom:0;left:0;width:1px;height:env(safe-area-inset-bottom,0px);visibility:hidden'
    document.body.append(probe)
    const insetBottom = probe.getBoundingClientRect().height
    probe.remove()
    if (phone && bodyEl) {
      const scrolled = [box, ...box.querySelectorAll('*')].filter(el => /(auto|scroll)/.test(getComputedStyle(el).overflowY) && el.scrollHeight > el.clientHeight + 2)
      for (const el of scrolled) el.scrollTop = el.scrollHeight
      let lowest = 0
      for (const el of bodyEl.querySelectorAll('*')) { const b = el.getBoundingClientRect(); if (b.width > 1 && b.height > 1 && getComputedStyle(el).visibility !== 'hidden' && b.bottom > lowest) lowest = b.bottom }
      const footInside = foot && bodyEl.contains(foot)
      const limit = foot ? (footInside ? foot.getBoundingClientRect().bottom : foot.getBoundingClientRect().top) : r.bottom - 12 - insetBottom
      if (lowest > limit + 1.5) problems.push(`last content ends ${(lowest - limit).toFixed(0)} px too low (bottom ${lowest.toFixed(0)}, limit ${limit.toFixed(0)}, inset ${insetBottom})`)
      for (const el of scrolled) el.scrollTop = 0
    }
    // A tap in the empty strip above the sheet lands on the backdrop (not on the top bar, not on the sheet).
    if (phone) {
      const stripHit = document.elementFromPoint(view.w / 2, insetTop + 20)
      const stripBar = document.querySelector('.rv-topbar')
      if (r.top > insetTop + 24 && (!stripHit || !stripHit.contains(box) || stripBar?.contains(stripHit))) problems.push(`strip tap lands on ${stripHit ? sig(stripHit) : 'nothing'}, not on the backdrop`)
    }
    // The top strip: where the sheet's top edge meets the top bar, and whether the bar sits under the dim and the blur.
    const bar = document.querySelector('.rv-topbar')
    let top = null
    if (phone && bar) {
      const barRect = bar.getBoundingClientRect()
      const buttons = getComputedStyle(bar).visibility === 'hidden' ? [] : [...bar.querySelectorAll('button')].filter(b => b.getBoundingClientRect().height > 0) // a bar that is not drawn (under a full-screen sheet) has no buttons to cover
      const buttonsBottom = Math.max(0, ...buttons.map(b => b.getBoundingClientRect().bottom))
      let covered = 0, blurred = 0
      const fullScreenSheet = [...document.querySelectorAll('[aria-modal="true"].rr-qe-fullscreen')].some(sheet => sheet.getBoundingClientRect().top <= 1)
      const holeAt = (el, y) => { const m = getComputedStyle(el).maskImage || ''; const found = /rgba\(0, 0, 0, 0\) ([\d.]+)px, rgba\(0, 0, 0, 0\) ([\d.]+)px/.exec(m); return Boolean(found) && y >= Number(found[1]) - 0.5 && y <= Number(found[2]) + 0.5 }
      const barShown = barRect.bottom > 0 && !bar.classList.contains('is-hidden')
      for (const b of buttons) {
        const br = b.getBoundingClientRect(); const cx = br.left + br.width / 2, cy = br.top + br.height / 2
        const hit = document.elementFromPoint(cx, cy)
        if (hit && !bar.contains(hit)) { covered += 1; for (let n = hit; n; n = n.parentElement) if (getComputedStyle(n).backdropFilter !== 'none') { blurred += 1; break } }
        // The bar stays sharp: nothing blurred paints over its buttons (a backdrop's mask leaves a hole there).
        if (barShown) for (const over of document.elementsFromPoint(cx, cy)) { if (bar.contains(over) || over.contains(bar)) continue; if (getComputedStyle(over).backdropFilter !== 'none' && !holeAt(over, cy)) problems.push(`a blurred layer (${sig(over)}) paints over the top bar button at y ${Math.round(cy)}`) }
      }
      // The strip behind the clock and the bar's button row are ONE surface under a layer (measured only while the bar sits in place: a bar sliding away or hidden leaves the backdrop whole): exactly one dim paints over each (the backdrop's, or the bar's own ::after where the backdrop leaves a hole), the same one.
      if (insetTop > 0 && !fullScreenSheet && barShown && barRect.top > -0.5 && document.documentElement.dataset.rvTopbar !== 'hidden') { const dims = y => { let n = 0; for (const el of document.elementsFromPoint(3, y)) { if (bar.contains(el)) break; if (/rgba?\(0, 0, 0, 0\)|transparent/.test(getComputedStyle(el).backgroundColor) || holeAt(el, y)) continue; n += 1 } return n + (parseFloat(getComputedStyle(bar, '::after').opacity) > 0 ? 1 : 0) }; const stripDim = dims(insetTop / 2), rowDim = dims(barRect.bottom - 31); if (stripDim !== 1 || rowDim !== 1) problems.push(`top bar strip and button row are not one surface (dims over the strip ${stripDim}, over the row ${rowDim}, want 1 and 1)`) }
      top = { sheetTop: Math.round(r.top), barBottom: Math.round(barRect.bottom), buttonsBottom: Math.round(buttonsBottom), overlap: Math.max(0, Math.round(buttonsBottom - r.top)), buttons: buttons.length, covered, blurred }
    }
    // One cheap open: the box only slides (translate) and its backdrop only fades; the first frame has the settled width, left, height and
    // corners; no transition runs on it.
    let motion = null
    if (phone && matchMedia('(prefers-reduced-motion: no-preference)').matches) {
      const settled = { left: r.left, width: r.width, height: r.height, radius: cs.borderTopLeftRadius }
      const flat = ['transitionDuration', 'transitionProperty'].map(p => cs[p])
      if (flat[0].split(',').some(v => parseFloat(v) > 0) && /all|width|left|right|inset|height|radius/.test(flat[1])) problems.push(`sheet has a transition (${flat[1]} ${flat[0]})`)
      box.style.animation = 'none'
      void box.offsetWidth
      box.style.animation = ''
      const parent = box.parentElement
      const parentAnimated = parent && !parent.matches('body')
      if (parentAnimated) { parent.style.animation = 'none'; void parent.offsetWidth; parent.style.animation = '' }
      const own = box.getAnimations()
      const behind = parentAnimated ? parent.getAnimations() : []
      const props = animation => Object.keys(animation.effect.getKeyframes().reduce((all, frame) => Object.assign(all, frame), {})).filter(key => !['offset', 'computedOffset', 'easing', 'composite'].includes(key))
      for (const animation of own) for (const key of props(animation)) if (!['translate', 'transform'].includes(key)) problems.push(`sheet animates ${key}`)
      for (const animation of behind) for (const key of props(animation)) if (key !== 'opacity') problems.push(`backdrop animates ${key}`)
      if (!own.length) problems.push('sheet has no open animation')
      for (const animation of [...own, ...behind]) { animation.pause(); animation.currentTime = 0 }
      const first = box.getBoundingClientRect()
      const firstRadius = getComputedStyle(box).borderTopLeftRadius
      if (Math.abs(first.left - settled.left) > 0.5 || Math.abs(first.width - settled.width) > 0.5 || Math.abs(first.height - settled.height) > 0.5 || firstRadius !== settled.radius) problems.push(`first frame differs from the settled box (left ${first.left.toFixed(1)}/${settled.left.toFixed(1)}, width ${first.width.toFixed(1)}/${settled.width.toFixed(1)}, height ${first.height.toFixed(1)}/${settled.height.toFixed(1)}, radius ${firstRadius}/${settled.radius})`)
      for (const animation of [...own, ...behind]) animation.cancel()
      box.style.animation = ''
      if (parentAnimated) parent.style.animation = ''
      motion = { own: own.length, behind: behind.length }
    }
    const skel = el => [...el.children].map(child => `${child.tagName.toLowerCase()}${typeof child.className === 'string' && child.className.trim() ? '.' + child.className.trim().split(/s+/).slice(0, 2).join('.') : ''}`).join(' ')
    out.push({ top, motion, inset: insetBottom, skel: skel(box), footSkel: foot ? skel(foot) : null, sig: sig(box), parent: sig(box.parentElement), rect: [r.left, r.top, r.width, r.height].map(Math.round), full: box.classList.contains('rr-qe-fullscreen'), head: head ? sig(head) : null, body: bodyEl ? sig(bodyEl) : null, foot: footInfo ?? null, problems })
  }
  return out
}

// Runs in the page: every "Filtre" opens the same bottom sheet (Siparişler' rr-filters, Ürün Soruları' qf-fields, the komisyon and Promosyon
// filters): full width at the bottom edge, 14 px top corners, a dimmed and blurred page behind, Temizle / Filtrele 36 px side by side.
function measureFilterSheets() {
  const SHEETS = '.rr-fopen > .rr-filters, .qf-card.is-open .qf-fields, .commission-filter-wrap > .commission-filters.is-open'
  const probe = document.createElement('div')
  probe.style.cssText = 'position:fixed;bottom:0;left:0;width:1px;height:env(safe-area-inset-bottom,0px);visibility:hidden'
  document.body.append(probe)
  const inset = probe.getBoundingClientRect().height
  probe.remove()
  const vw = window.visualViewport?.width ?? innerWidth, vh = window.visualViewport?.height ?? innerHeight
  const out = []
  for (const sheet of document.querySelectorAll(SHEETS)) {
    const r = sheet.getBoundingClientRect()
    if (r.width < 2 || r.height < 2) continue
    const cs = getComputedStyle(sheet)
    const problems = []
    if (Math.abs(r.left) > 1.5 || Math.abs(r.width - vw) > 1.5) problems.push(`not full width (left ${r.left.toFixed(0)}, width ${r.width.toFixed(0)})`)
    if (Math.abs(r.bottom - vh) > 1.5) problems.push(`not at the bottom (${r.bottom.toFixed(0)} of ${vh.toFixed(0)})`)
    if (cs.borderTopLeftRadius !== '14px' || cs.borderTopRightRadius !== '14px') problems.push(`top corners ${cs.borderTopLeftRadius}/${cs.borderTopRightRadius}`)
    const topProbe = document.createElement('div')
    topProbe.style.cssText = 'position:fixed;top:0;left:0;width:1px;height:env(safe-area-inset-top,0px);visibility:hidden'
    document.body.append(topProbe)
    const insetTop = topProbe.getBoundingClientRect().height
    topProbe.remove()
    if (r.top < 56 + insetTop) problems.push(`no 56 px strip of the page above (top ${r.top.toFixed(0)}, want at least ${56 + insetTop})`)
    const hit = document.elementFromPoint(vw / 2, insetTop + 20)
    let blurred = false, dim = false
    for (let n = hit; n; n = n.parentElement) { const s = getComputedStyle(n); if (s.backdropFilter !== 'none') blurred = true; if (!/rgba?\(0, 0, 0, 0\)|transparent/.test(s.backgroundColor)) dim = true }
    if (!hit || !hit.matches('.rr-fscrim, .qf-scrim, .commission-sheet-scrim')) problems.push(`no scrim over the page (${hit ? hit.className : 'nothing'})`)
    else if (!blurred || !dim) problems.push(`scrim is not dimmed and blurred (dim ${dim}, blur ${blurred})`)
    // The top bar stays sharp under the filter's scrim too: its mask leaves a hole over the bar's buttons.
    const bar = document.querySelector('.rv-topbar')
    if (bar && bar.getBoundingClientRect().bottom > 0 && !bar.classList.contains('is-hidden')) {
      for (const button of bar.querySelectorAll('button')) {
        const br = button.getBoundingClientRect()
        if (!br.height) continue
        const cy = br.top + br.height / 2
        for (const over of document.elementsFromPoint(br.left + br.width / 2, cy)) {
          if (bar.contains(over) || over.contains(bar) || getComputedStyle(over).backdropFilter === 'none') continue
          const found = /rgba\(0, 0, 0, 0\) ([\d.]+)px, rgba\(0, 0, 0, 0\) ([\d.]+)px/.exec(getComputedStyle(over).maskImage || '')
          if (!(found && cy >= Number(found[1]) - 0.5 && cy <= Number(found[2]) + 0.5)) problems.push(`a blurred layer (${over.className}) paints over the top bar button at y ${Math.round(cy)}`)
        }
      }
    }
    // The strip behind the clock and the bar's button row are ONE surface under the scrim: exactly one dim paints over each (a sheet that fills the screen covers both: nothing to compare).
    const coversTop = [...document.querySelectorAll('[aria-modal="true"].rr-qe-fullscreen')].some(sheet => sheet.getBoundingClientRect().top <= 1)
    if (!coversTop && bar && insetTop > 0 && bar.getBoundingClientRect().top > -0.5 && !bar.classList.contains('is-hidden') && document.documentElement.dataset.rvTopbar !== 'hidden') {
      const holeAt = (el, y) => { const found = /rgba\(0, 0, 0, 0\) ([\d.]+)px, rgba\(0, 0, 0, 0\) ([\d.]+)px/.exec(getComputedStyle(el).maskImage || ''); return Boolean(found) && y >= Number(found[1]) - 0.5 && y <= Number(found[2]) + 0.5 }
      const dims = y => { let n = 0; for (const el of document.elementsFromPoint(3, y)) { if (bar.contains(el)) break; if (/rgba?\(0, 0, 0, 0\)|transparent/.test(getComputedStyle(el).backgroundColor) || holeAt(el, y)) continue; n += 1 } return n + (parseFloat(getComputedStyle(bar, '::after').opacity) > 0 ? 1 : 0) }
      const stripDim = dims(insetTop / 2), rowDim = dims(bar.getBoundingClientRect().bottom - 31)
      if (stripDim !== 1 || rowDim !== 1) problems.push(`top bar strip and button row are not one surface (dims over the strip ${stripDim}, over the row ${rowDim}, want 1 and 1)`)
    }
    const actions = sheet.querySelector('.rr-fbtns, .qf-actions, .commission-filter-actions')
    const buttons = actions ? [...actions.querySelectorAll('button')].map(b => b.getBoundingClientRect()) : []
    if (buttons.length !== 2) problems.push(`${buttons.length} footer buttons (want 2)`)
    else {
      if (buttons.some(b => Math.round(b.height) !== 36)) problems.push(`footer button heights ${buttons.map(b => Math.round(b.height)).join('/')} (want 36)`)
      if (Math.abs(buttons[0].top - buttons[1].top) > 1 || Math.abs(buttons[0].width - buttons[1].width) > 1.5) problems.push('footer buttons not side by side and equal')
      if (buttons.some(b => b.bottom > vh - inset + 0.5)) problems.push(`footer buttons in the home bar zone (bottom ${Math.max(...buttons.map(b => b.bottom)).toFixed(0)}, limit ${vh - inset})`)
      const ar = actions.getBoundingClientRect()
      if (Math.abs(ar.bottom - r.bottom) > 2.5) problems.push(`footer not at the sheet's bottom (${ar.bottom.toFixed(0)} vs ${r.bottom.toFixed(0)})`)
    }
    out.push({ sig: `filter-sheet:${sheet.className.toString().split(/\s+/)[0]}`, rect: [r.left, r.top, r.width, r.height].map(Math.round), problems })
  }
  return out
}

// Runs in the page (a phone, with the 59/34 px insets): scrolled to its end, the page's last content clears the bottom dock (or the screen's bottom
// inset) by 12 px, and no bar fixed or sticky to the bottom has a control in the home bar zone.
function measurePageEnd() {
  if (document.querySelector('[aria-modal="true"]:not(.rv-fullmenu)')) return { problems: [], lowest: 0, dockTop: 0, inset: 0, skipped: 'a window is open' }
  const probe = document.createElement('div')
  probe.style.cssText = 'position:fixed;bottom:0;left:0;width:1px;height:env(safe-area-inset-bottom,0px);visibility:hidden'
  document.body.append(probe)
  const inset = probe.getBoundingClientRect().height
  probe.remove()
  const vh = window.visualViewport?.height ?? innerHeight
  const scrollers = [document.scrollingElement, ...document.querySelectorAll('.app-shell, .app-shell *')].filter(el => el && el.scrollHeight > el.clientHeight + 2 && (el === document.scrollingElement || /(auto|scroll)/.test(getComputedStyle(el).overflowY)) && el.clientHeight > innerHeight / 3)
  for (const el of scrollers) el.scrollTop = el.scrollHeight
  const dock = document.querySelector('.rv-dock')
  const dockShown = dock && getComputedStyle(dock).visibility !== 'hidden' && dock.getBoundingClientRect().height > 0 && !dock.closest('[inert]')
  const dockTop = dockShown ? dock.getBoundingClientRect().top : vh - inset
  let lowest = 0, lowestEl = null
  const problems = []
  for (const el of document.querySelectorAll('main *')) {
    const s = getComputedStyle(el)
    if (s.visibility === 'hidden' || s.display === 'none' || s.position === 'fixed' || s.position === 'sticky' || s.position === 'absolute') continue
    if (el.closest('[aria-hidden="true"], .sr-only, [inert]')) continue
    if (el.closest('details:not([open])') && !el.closest('summary') && !el.matches('summary')) continue
    const b = el.getBoundingClientRect()
    const content = el.children.length === 0 || el.matches('img, svg, canvas') || (parseFloat(s.borderBottomWidth) > 0 && !/rgba?\(\d+, \d+, \d+, 0\)|transparent/.test(s.borderBottomColor))
    if (content && b.width > 1 && b.height > 1 && b.bottom <= vh + 4 && b.bottom > lowest) { lowest = b.bottom; lowestEl = el }
  }
  if (lowest > dockTop - 12 + 0.5 && lowestEl) problems.push(`page end: last content (${lowestEl.tagName.toLowerCase()}.${String(lowestEl.className).split(/\s+/)[0]}) ends ${(lowest - (dockTop - 12)).toFixed(0)} px under the dock/home-bar limit (bottom ${lowest.toFixed(0)}, limit ${(dockTop - 12).toFixed(0)})`)
  for (const el of document.querySelectorAll('main *, .app-shell > *')) {
    const s = getComputedStyle(el)
    if (!(s.position === 'sticky' || s.position === 'fixed') || el.closest('.rv-dock-layer, .rv-topbar, [aria-modal="true"], .rr-fopen, [inert]') || el.matches('.rr-fscrim, .qf-scrim, .commission-sheet-scrim, .rr-anchor-scrim')) continue
    const b = el.getBoundingClientRect()
    if (b.height < 20 || b.height > vh / 2 || b.bottom < vh - 4) continue
    const buttons = [...el.querySelectorAll('button, a')].map(x => x.getBoundingClientRect()).filter(x => x.height > 0)
    const low = Math.max(0, ...buttons.map(x => x.bottom))
    if (low > vh - inset + 0.5) problems.push(`bottom bar ${el.tagName.toLowerCase()}.${String(el.className).split(/\s+/)[0]} has a control in the home bar zone (bottom ${low.toFixed(0)}, limit ${(vh - inset).toFixed(0)})`)
  }
  return { problems, lowest: Math.round(lowest), dockTop: Math.round(dockTop), inset }
}

// Runs in the page right after a window closed: the dock comes back with its glass from the first frame to the last. Freezes its return half way
// and checks that no ancestor of a backdrop-filter element has an opacity below 1 (such an ancestor is a backdrop root: the frost and the tint would be
// drawn only once it reaches 1) and that the glass exists at all.
async function dockReturnGuard() {
  const find = () => document.getAnimations().filter(a => a.effect?.target?.matches?.('.rv-dock-layer'))
  let list = find()
  for (let i = 0; i < 30 && !list.length; i += 1) { await new Promise(done => requestAnimationFrame(done)); list = find() }
  for (const a of list) { a.pause(); a.currentTime = 0.5 * Number(a.effect.getComputedTiming().duration) }
  const problems = []
  let glass = 0
  for (const el of document.querySelectorAll('.rv-dock-layer *')) {
    if (getComputedStyle(el).backdropFilter === 'none') continue
    glass += 1
    for (let n = el.parentElement; n && n !== document.documentElement; n = n.parentElement) {
      const cs = getComputedStyle(n)
      if (Number(cs.opacity) < 1 || cs.filter !== 'none') problems.push(`dock return: .${String(n.className).split(' ')[0] || n.tagName} (opacity ${Number(cs.opacity).toFixed(2)}, filter ${cs.filter}) sits over the glass of .${String(el.className).split(' ')[0]}`)
    }
  }
  if (!glass) problems.push('dock return: no element with backdrop-filter was found (the glass is not measured)')
  for (const a of list) a.finish()
  return [...new Set(problems)]
}

const browser = await launchChromium()
const server = await startStaticServer(resolve(root, option('dist') ?? 'dist'))
const records = []
const failures = []
const covered = []
const kindsShot = new Set()
const slug = text => text.replace(/[^a-z0-9-]+/gi, '-').replace(/-+/g, '-').replace(/^-|-$/g, '').slice(0, 50)

async function newPage(width, height) {
  const phone = width <= 760
  const context = await browser.newContext({ viewport: { width, height }, locale: 'tr-TR', timezoneId: 'Europe/Istanbul', reducedMotion: phone ? 'no-preference' : 'reduce', hasTouch: phone, isMobile: phone })
  await context.route(url => !url.href.startsWith(server.origin), route => route.abort())
  const page = await context.newPage()
  await page.clock.setFixedTime(frozenNow)
  await installApiMock(page, { unhandled: new Set() })
  // --slow 6: the page's own thread that many times slower, as on a busy runner.
  if (option('slow')) await (await context.newCDPSession(page)).send('Emulation.setCPUThrottlingRate', { rate: Number(option('slow')) })
  await page.addInitScript(() => { try { localStorage.setItem('ravencia.visualTheme', 'dark') } catch { /* no storage */ } })
  // A "leave with unsaved changes?" question (beforeunload) is accepted so the next route opens (dismissing it cancelled the
  // navigation: settings-designer@402, settings-alerts@402); any other browser dialog is dismissed as before.
  page.on('dialog', dialog => dialog.type() === 'beforeunload' ? dialog.accept() : dialog.dismiss())
  // iPhone 16 Pro in a Home Screen app: the safe areas are 59 px on top and 34 px at the bottom (Chromium emulates them over CDP).
  if (phone) { const client = await context.newCDPSession(page); await client.send('Emulation.setSafeAreaInsetsOverride', { insets: { top: 59, bottom: 34, left: 0, right: 0 } }).catch(() => undefined); await client.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-reduced-transparency', value: 'no-preference' }, { name: 'prefers-reduced-motion', value: 'no-preference' }] }).catch(() => undefined) }
  return { context, page, phone }
}
async function load(page, path) {
  await page.goto(server.origin + path)
  await page.locator('.app-shell main').first().waitFor({ timeout: 15000 })
  await page.waitForLoadState('networkidle').catch(() => undefined)
  await readWaitingPanels(page)
  await waitForStill(page)
  await page.evaluate(defineNewLayer)
}
// Asks again until the answer is yes, 3 s at most (a busy machine closes a sheet late); the last answer.
async function within3s(page, ask) {
  let yes = await ask()
  for (let wait = 0; !yes && wait < 10; wait += 1) { await page.waitForTimeout(300); yes = await ask() }
  return yes
}

// One press of an opener. A busy machine draws a window or a popup late or loses the tap: a promised one gets 3 s here, and the
// caller presses once more on a fresh page that has come to rest (a scroll closes a tip) before
// it counts as not opening.
async function pressOpener(page, { path, phone, selector, opener, again = false }) {
  if (!await page.evaluate(prepare, { selector, index: opener.index })) return { at: null }
  await page.waitForTimeout(again ? 1500 : 100)
  await page.evaluate(markVisible)
  const at = await page.evaluate(prepare, { selector, index: opener.index, still: again })
  const pressable = await page.evaluate(rememberOpener, { selector, index: opener.index, x: at.x, y: at.y })
  if (phone) await page.touchscreen.tap(at.x, at.y); else await page.mouse.click(at.x, at.y)
  await page.waitForTimeout(450)
  if (!page.url().includes(path.split('?')[0])) return { at, covered: !pressable, left: true }
  let shut = false
  for (let wait = 0; pressable && (shut = await page.evaluate(stayedShut)) && wait < 10; wait += 1) await page.waitForTimeout(300)
  return { at, covered: !pressable, shut }
}

// A route's openers are found on its first page and pressed in groups, each on a page of its own. `shared` is what the groups of one
// route and size have in common: the dock is judged once, and the scrolled check runs after the last group, with the first opener (in page
// order) that opened a window.
const openersPerPage = 8
const jobs = routes.filter(([name]) => !only || only.includes(name)).flatMap(route => sizes.map(size => ({ route, size })))
async function run({ route, size, group, synthetic: rebuilt, scrolled }, add) {
  if (rebuilt) return runSynthetic(size)
  const [name, path] = route, [width, height] = size
  const { context, page, phone } = await newPage(width, height)
  try {
    if (scrolled) return await checkScrolledLayer({ browser, context, page, load, path, name, width, ...scrolled, records, failures })
    await load(page, path)
    if (phone && !group) {
      const end = await page.evaluate(measurePageEnd)
      records.push({ route: name, size: `${width}x${height}`, sig: 'page-end', opener: '-', problems: end.problems, end })
      for (const problem of end.problems) failures.push(`${name}@${width} -> page: ${problem}`)
      await load(page, path)
    }
    let part = group
    if (!part) {
      const { selector, openers } = await page.evaluate(findOpeners, { max: 1, unsafeSource: unsafe.source })
      const [first, ...rest] = groupsOf(openers, openersPerPage)
      const shared = { groupsLeft: 1 + rest.length, dockChecked: false, windowOpener: null }
      add(rest.map(openers => ({ route, size, group: { selector, openers, shared } })))
      part = { selector, openers: first ?? [], shared }
    }
    const { selector, openers, shared } = part
    let dirty = false
    for (const opener of openers) {
      try {
        if (dirty) { await load(page, path); dirty = false }
        let press = await pressOpener(page, { path, phone, selector, opener })
        if (press.shut) { await load(page, path); press = await pressOpener(page, { path, phone, selector, opener, again: true }) }
        const { at } = press
        if (!at) continue
        const label = `${name}@${width}x${height} "${opener.text || opener.kind}"`
        if (press.left) { if (press.covered) covered.push(label); dirty = true; continue }
        if (press.shut) { failures.push(`${name}@${width} "${opener.text || opener.kind}": did not open (pressed twice, 3 s each)`); dirty = true; continue }
        await waitForLayerAtRest(page, { lock: (await page.evaluate(measureWindows, { phone: false })).length > 0 })
        const windows = await page.evaluate(measureWindows, { phone })
        if (windows.length && !(shared.windowOpener?.index <= opener.index)) shared.windowOpener = { selector, index: opener.index }
        for (const [i, window_] of windows.entries()) {
          records.push({ route: name, size: `${width}x${height}`, opener: opener.text || opener.kind, ...window_ })
          for (const problem of window_.problems) failures.push(`${name}@${width} "${opener.text || opener.kind}" -> ${window_.sig}: ${problem}`)
          if (shots && !kindsShot.has(window_.sig + '|' + (window_.foot?.rows ?? '')) ) {
            kindsShot.add(window_.sig + '|' + (window_.foot?.rows ?? ''))
            await page.screenshot({ path: resolve(shots, `${slug(window_.sig)}-${slug(name)}-${i}.png`) }).catch(() => undefined)
          }
        }
        const filterSheets = phone ? await page.evaluate(measureFilterSheets) : []
        if (press.covered && !windows.length && !filterSheets.length) covered.push(label)
        for (const sheet of filterSheets) {
          records.push({ route: name, size: `${width}x${height}`, opener: opener.text || opener.kind, ...sheet })
          for (const problem of sheet.problems) failures.push(`${name}@${width} "${opener.text || opener.kind}" -> ${sheet.sig}: ${problem}`)
          if (shots && !kindsShot.has(sheet.sig + name)) { kindsShot.add(sheet.sig + name); await page.screenshot({ path: resolve(shots, `${slug(sheet.sig)}-${slug(name)}.png`) }).catch(() => undefined) }
        }
        if (phone && (windows.length || filterSheets.length)) {
          await page.touchscreen.tap(Math.round(width / 2), 59 + 20)
          // the dock's return is judged the moment it starts (a transition is over within a third of a second)
          const judgeDock = !shared.dockChecked
          shared.dockChecked = true
          const dockProblems = judgeDock ? await page.evaluate(dockReturnGuard) : []
          for (const problem of dockProblems) failures.push(`${name}@${width} -> dock: ${problem}`)
          await page.waitForTimeout(500)
          const openWindows = !await within3s(page, async () => !(await page.evaluate(measureWindows, { phone })).length && !(await page.evaluate(measureFilterSheets)).length)
          for (const family of [...windows, ...filterSheets].slice(0, 1)) {
            if (openWindows && !family.full) failures.push(`${name}@${width} "${opener.text || opener.kind}" -> ${family.sig}: a tap in the strip above did not close it`)
            records.push({ route: name, size: `${width}x${height}`, opener: opener.text || opener.kind, sig: family.sig, stripClose: !openWindows, problems: [] })
          }
          if (!openWindows) {
            await page.evaluate(markVisible)
            const again = await page.evaluate(prepare, { selector, index: opener.index })
            if (again) { await page.touchscreen.tap(again.x, again.y); await page.waitForTimeout(500) }
          }
        }
        await page.keyboard.press('Escape')
        await page.waitForTimeout(200)
        if (filterSheets.length) {
          // Escape closes the sheet and focus goes back to the Filtre button.
          if (!await within3s(page, async () => !(await page.evaluate(measureFilterSheets)).length)) failures.push(`${name}@${width} "${opener.text || opener.kind}" -> ${filterSheets[0].sig}: Escape did not close the sheet`)
          else if (!await page.evaluate(() => document.activeElement?.matches('.rr-ftoggle, .qf-toggle, .commission-filter-toggle') ?? false)) failures.push(`${name}@${width} "${opener.text || opener.kind}" -> ${filterSheets[0].sig}: focus did not return to the Filtre button`)
        }
        // A menu or list that Escape left open would lie over the next openers: they get a fresh page.
        dirty = windows.length > 0 || filterSheets.length > 0 || await page.evaluate(() => window.__newLayer()) || (await page.evaluate(sel => document.querySelectorAll(sel).length, selector)) !== at.count
      } catch (error) { failures.push(`${name}@${width} "${opener.text || opener.kind}": ${String(error.message).split(/\r?\n/)[0]}`); dirty = true }
    }
    shared.groupsLeft -= 1
    if (phone && !shared.groupsLeft && !flag('no-scrolled')) {
      const parts = await scrolledLayerParts({ context, page, load, path, name, width, windowOpener: shared.windowOpener, records })
      add(parts.map(scrolled => ({ route, size, scrolled })))
    }
  } catch (error) { failures.push(`${name}@${width}: ${String(error.message).split(/\r?\n/)[0]}`) }
  finally { await context.close() }
}
// Windows the fixtures cannot reach (they need a selection, a publish flow...) are rebuilt from the real classes and measured in a real
// page: footers of one to four buttons, short and long labels, with and without a status note. Runs every time, with --only too (CI always passes it): it is the check's own test.
const filler = '<p>Satır satır uzun içerik.</p>'.repeat(60)
const synthetic = {
  'rv-modal, three choices, long labels': '<div class="rv-overlay" role="presentation"><section class="rv-modal invoice-confirm-modal invoice-no-due-modal rv-modal-stacked" role="dialog" aria-modal="true"><header><div><h2>Fatura Gerekmeyen Siparişler</h2></div></header><div class="rv-modal-body"><p>Seçimde iptal edilmiş siparişler var.</p></div><footer><button type="button" class="secondary">Vazgeç</button><button type="button" class="secondary rv-button-danger">Hepsini Kes</button><button type="button" class="primary">Bunları Atla ve Diğerlerini Kes</button></footer></section></div>',
  'rr-modal, three buttons, short labels': '<div class="rr-layer"><div class="rr-overlay" role="presentation"><div class="rr-modal rr-md" role="dialog" aria-modal="true"><header class="rr-m-head"><div><h2>Ürünü Kaydet</h2></div></header><div class="rr-m-body"><p>Kaydetmeden önce seçin.</p></div><footer class="rr-m-foot"><button type="button" class="rr-btn">Taslak Olarak Kaydet</button><button type="button" class="rr-btn">Vazgeç</button><button type="button" class="rr-btn rr-primary">Kaydet</button></footer></div></div></div>',
  'rr-modal, two long labels and a note': '<div class="rr-layer"><div class="rr-overlay" role="presentation"><div class="rr-modal rr-md" role="dialog" aria-modal="true"><header class="rr-m-head"><div><h2>Karşılaştırma</h2></div></header><div class="rr-m-body"><p>Metin.</p></div><footer class="rr-m-foot"><span class="rr-note">Bağlantı seçilmedi</span><button type="button" class="rr-btn">Vazgeç</button><button type="button" class="rr-btn rr-primary">Platformdan Ürünleri Karşılaştırmayı Başlat</button></footer></div></div></div>',
  'rr-modal, tall body, one button': `<div class="rr-layer"><div class="rr-overlay" role="presentation"><div class="rr-modal rr-lg" role="dialog" aria-modal="true"><header class="rr-m-head"><div><h2>Uzun İçerik</h2></div></header><div class="rr-m-body">${filler}</div><footer class="rr-m-foot"><button type="button" class="rr-btn rr-primary">Kapat</button></footer></div></div></div>`,
  // Seeded: a sheet that is full screen WITHOUT the rr-qe-fullscreen mark must still fail (the exemption is an opt-in, never read from the geometry).
  'seeded: rr-modal full screen without the mark': '<div class="rr-layer"><div class="rr-overlay" role="presentation"><div class="rr-modal rr-md" style="top:0 !important;height:100dvh !important;max-height:100dvh !important" role="dialog" aria-modal="true"><header class="rr-m-head"><div><h2>Tam Ekran</h2></div></header><div class="rr-m-body"><p>İçerik</p></div><footer class="rr-m-foot"><button type="button" class="rr-btn">Kapat</button></footer></div></div></div>',
  'workspace-modal, tall body, two buttons': `<div class="workspace-modal-backdrop" role="presentation"><section class="workspace-modal" role="dialog" aria-modal="true"><header><div><h2>Pencere</h2></div><button type="button" class="modal-close" aria-label="Kapat">×</button></header><div class="workspace-modal-body">${filler}</div><footer><button type="button" class="secondary">Vazgeç</button><button type="button" class="primary">Kaydet</button></footer></section></div>`,
}
// A real window holds the page through useScrollLock, which marks <html data-rv-layer> (the mark the top bar's dim waits for); a rebuilt one has no React
// behind it, so the harness sets the same mark while it is in the page and takes it away with it.
async function runSynthetic([width, height]) {
  const { context, page, phone } = await newPage(width, height)
  try {
    await load(page, '/orders')
    for (const [name, html] of Object.entries(synthetic)) {
      await page.evaluate(markVisible)
      await page.evaluate(markup => { const holder = document.createElement('div'); holder.id = 'synthetic-window'; holder.innerHTML = markup; document.body.append(holder); document.documentElement.setAttribute('data-rv-layer', '') }, html)
      await page.waitForTimeout(300)
      await waitForLayerAtRest(page, { lock: true })
      const windows = await page.evaluate(measureWindows, { phone })
      if (!windows.length) failures.push(`synthetic "${name}" did not render as a window`)
      for (const window_ of windows) {
        records.push({ route: 'synthetic', size: `${width}x${height}`, opener: name, ...window_ })
        if (name.startsWith('seeded:')) { if (!window_.problems.some(problem => problem.startsWith('no strip of the page above'))) failures.push(`seeded check "${name}" did not fail: an unmarked full-screen sheet passed the gate`); continue }
        for (const problem of window_.problems) failures.push(`synthetic@${width} "${name}" -> ${window_.sig}: ${problem}`)
        if (shots) await page.screenshot({ path: resolve(shots, `synthetic-${slug(name)}.png`) }).catch(() => undefined)
      }
      await page.evaluate(() => { document.getElementById('synthetic-window')?.remove(); document.documentElement.removeAttribute('data-rv-layer') })
    }
  } catch (error) { failures.push(`synthetic@${width}: ${String(error.message).split(/\r?\n/)[0]}`) }
  await context.close()
}
// Above 760 px the phone sheet rules must not leak: the order detail stays the full-screen sheet recorded on main (a box as big as the
// window at 0/0, square corners, no dimmed layer behind it). Its opener is hidden there, so it is pressed through the DOM.
// Runs when the orders route does (one slice of CI's), or with --synthetic.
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
  await runPool([...jobs, ...sizes.map(size => ({ size, synthetic: true }))], workers, run)
  if (flag('synthetic') || !only || only.includes('orders')) await checkDesktopOrderDetail()
} finally { await browser.close(); await server.close() }
if (option('json')) writeFileSync(option('json'), JSON.stringify(records, null, 1))
const kinds = new Map()
for (const record of records) { const entry = kinds.get(record.sig) ?? { count: 0, routes: new Set(), problems: new Set(), footer: new Set() }; entry.count += 1; entry.routes.add(record.route); for (const p of record.problems) entry.problems.add(p.replace(/\d+/g, '#')); if (record.foot) entry.footer.add(`${record.foot.buttons.length}:${record.foot.rows.join('+')}`); kinds.set(record.sig, entry) }
if (flag('list') || failures.length) for (const [sig, entry] of [...kinds].sort()) console.log(`${entry.problems.size ? 'x' : 'ok'} ${sig} x${entry.count} [${[...entry.routes].slice(0, 4).join(',')}] footer ${[...entry.footer].join(' ') || '-'}${entry.problems.size ? '\n      ' + [...entry.problems].join('\n      ') : ''}`)
if (flag('top')) {
  const seenTop = new Set()
  for (const record of records) if (record.top && !seenTop.has(record.sig)) { seenTop.add(record.sig); const t = record.top; console.log(`top ${record.size} ${record.sig.slice(0, 60)}: sheet top ${t.sheetTop}, bar bottom ${t.barBottom}, bar buttons end ${t.buttonsBottom}, overlap ${t.overlap}px, buttons ${t.buttons}, under the dim ${t.covered}, blurred ${t.blurred}`) }
}
console.log(`${records.length} windows measured, ${kinds.size} kinds`)
if (covered.length) console.log(`Openers under something else, so not judged when nothing opened (${covered.length}):\n  ${covered.join('\n  ')}`)
console.log(failures.length ? `Phone sheet failures: ${failures.length}` : 'phone sheets ok')
const listed = failures.slice(0, flag('all') ? 500 : 40)
for (const failure of listed) console.log(`  ${failure}`)
if (listed.length < failures.length) console.log(`  ... and ${failures.length - listed.length} more (--all)`)
process.exitCode = failures.length ? 1 : 0
