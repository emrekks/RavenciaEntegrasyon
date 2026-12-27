// The layout rules the panel is held to (CLAUDE.md "UI", owner's shared rules of 8 Nov 2026) and the selectors they
// read, in one place. layout.mjs measures every screen with auditLayout() below; the numbers here copy CLAUDE.md:
// change them only when CLAUDE.md changes. Loosening a selector or a tolerance to silence a finding is not a fix: fix
// the CSS, or ask the owner and record the dated exception in layout-allow.mjs.
//
// Rules (plan §4): K1 no sideways scroll, K2 nothing runs past or is cut, K3 controls 36 px (on a phone, ≤ 768 px,
// 36 or 44 px: the phone design was approved with 36 px controls, 44 px touch targets stay allowed), K4 radii 7 / 12 / 14 (or a pill), K5 round 16 px checkboxes, K6 one line when it fits, K9 six
// cards in a row only when every text fits, else 3 + 3, K11 table heads line up with their cells, K13 health.

/** Every measured edge may differ by this much (Windows and Linux Chromium round differently). */
export const TOLERANCE = 1
export const CONTROL_HEIGHT = 36
/** At or below this viewport width the panel is a phone: a control is CONTROL_HEIGHT or TOUCH_TARGET px high (manager's decision of 3 Dec 2026, replacing "44 px enforced" of 2 Dec). */
export const PHONE_MAX_WIDTH = 768
export const TOUCH_TARGET = 44
/** From this viewport width up a scroller (overflow-x auto or scroll: a table wrapper) must not scroll sideways: the owner's rule is that tables are wide enough for their content while there is room (1262 px = a laptop with the menu open; narrower desktops may still scroll inside their card). */
export const WRAP_CHECK_MIN_WIDTH = 1262
/** Ürünler fits from a later width (owner, 16 Dec 2026: "Ürünler sayfasını cok daraltmayalım sağ sola kaymasına izin verelim"); below it productsTableCheck (layout-scenarios.mjs) holds how far its table may scroll. */
export const WRAP_CHECK_OWN_WIDTHS = [['main .rr-products .rr-tblwrap', 1434]]
export const RADII = [7, 12, 14]
export const CHECKBOX_SIZE = 16

export const ruleNames = {
  K1: 'yatay kaydırma', K2: 'taşma/kesilme', K3: 'kontrol yüksekliği', K4: 'köşe yarıçapı', K5: 'onay kutusu',
  K6: 'tek satır', K9: 'kart dizilimi', K11: 'sütun hizası', K13: 'sağlık', K14: 'rozet yazısı', K15: 'durumlar arası sabitlik', K16: 'sayfalama', K17: 'tek kaydırma',
}

export const selectors = {
  /** Whole subtrees no rule looks into. */
  skip: '[data-layout-skip], .rv-card-bg, .rr-metric-tip, .sr-only, .visually-hidden, [aria-hidden="true"]',
  /** K2: boxes whose visible content must stay inside them. */
  boxes: [
    '.rr-metrics > *', '.invoice-reference-metrics > *', '.mpc-card', '.rr-fcard', '.rr-panel-h', '.rr-ph',
    'button', 'a.rr-btn', '.status-ring', '.mpc-status', '.rv-tab-count', 'td', 'th', '.invoice-reference-row > *',
    '.invoice-reference-head > *', '[class*="badge"]', '[class*="chip"]', '.rr-m-body', '.rr-m-foot',
  ].join(', '),
  /** K3 and K4: the controls. */
  controls: 'button, a.rr-btn, select, .rr-trigger, input:not([type="checkbox"]):not([type="radio"]):not([type="hidden"]):not([type="range"]):not([type="file"]):not([type="color"])',
  /**
   * K3: controls that have their own size by design: tabs (46 px bar), the top bar and the phone dock, icon buttons,
   * the summary cards' own buttons and the small controls inside table rows. Segment items (Raporlar period segment, Jobs
   * category segment) are NOT listed here: segmentItem() below measures them against their own 36 px bar, so a bar that is
   * not 36 px high (or a lone row of small buttons) is caught instead of being exempt by class name (UX-008, 13 Dec 2026).
   * A Hakediş marketplace card is one big button by its approved design (UX audit 6 Dec 2026, 06-ux §3.1 d).
   */
  controlExempt: [
    '.rv-topbar', '.rv-dock-layer', '.rv-dock', '.rv-tabs', '[role="tab"]', '.rr-icon-btn', '.rv-icon-button',
    '.modal-close', '.rr-metrics', '.invoice-reference-metrics', 'td', 'th',
    '.reports-payout-region',
    '.invoice-reference-row', '.invoice-reference-head', '.rr-reminder', '.rr-metric-chip', 'textarea',
  ].join(', '),
  /** K4: cards and windows (besides the controls) whose corners must be 7, 12 or 14 px. */
  cards: '.rr-metrics > *, .invoice-reference-metrics > *, .rr-panel, .rr-fcard, .rr-modal, .mpc-card',
  /** K3: a search field is a bordered label around a borderless input; the label is the 36 px control (its input is 2 px less inside the border). */
  searchBoxes: '.rv-search-field, .reports-search, .qi-search',
  /** K4 and K14: badges and chips (status badges, tags): corners 7 px or a pill, text at most 12.5 px (a badge with the heading's size or square corners is an unstyled one). */
  badges: '.status-ring, .mpc-status, .rv-badge, [class*="badge"], [class*="chip"]:not(button):not([role="tab"]), [class*="-tag"]',
  badgeMaxFont: 12.5,
  radiusExempt: '.rv-topbar, .rv-dock-layer, .rv-tabs, [role="tab"]',
  /** K5: switches are inputs drawn as a toggle, not checkboxes. */
  switches: '[role="switch"], [class*="switch"], [class*="toggle"]',
  /** K6 (a): containers whose children stay on one line whenever their natural widths fit. */
  rows: [
    '.rr-filters', '.rr-fbtns', '.rr-acts', '.rr-ph', '.rr-panel-h', '.rv-tabs', '.jobs-category-segment',
    '.jobs-reference-toolbar', '.jobs-reference-status-summary', '.mpc-card-head', '.mpc-card-meta', '.mpc-card-foot',
    '.rr-pager', '.rr-m-foot', '.rr-modal .sync-policy-modal-fields', '.pbulk-filters',
  ].join(', '),
  /** K6 (b): one-line labels. */
  labels: 'button, a.rr-btn, [role="tab"]',
  /** K6 (b): buttons that are cards (several text lines by design). .pbulk-item: an item of the Ürünler Toplu İşlemler panel, the
   *  locked draft E "Mega Menü" (owner, 18 Dec 2026, bulk-actions.ts): its name over its description, which takes two lines in the
   *  narrower columns of a 1262 px or smaller list (checked 19 Dec 2026 with the products-head-bulk layout scenario).
   *  .rv-notification-open: a row of the bell, whose sentence takes two lines and all of them once open (owner, 27 Dec 2026). */
  labelExempt: '.rr-metrics, .invoice-reference-metrics, td, .invoice-reference-row, .pbulk-item, .rv-notification-open',
  /** K9: summary card strips. */
  strips: '.rr-metrics, .invoice-reference-metrics, .reports-kpis',
  /** K11: tables drawn with divs: the head's children line up with every row's children. */
  divTables: [{ head: '.invoice-reference-head', row: '.invoice-reference-row' }],
}

/** Everything auditLayout() needs, as plain data (it runs inside the page). */
export function auditConfig({ scope = null, expect = [], equalRows = [], allow = [] } = {}) {
  return {
    tol: TOLERANCE, wrapMin: WRAP_CHECK_MIN_WIDTH, wrapOwn: WRAP_CHECK_OWN_WIDTHS, controlHeight: CONTROL_HEIGHT, phoneMax: PHONE_MAX_WIDTH, touch: TOUCH_TARGET, radii: RADII,
    checkbox: CHECKBOX_SIZE, ...selectors, scope, expect, equalRows, allow,
  }
}

// Runs inside the page (page.evaluate serialises it): it may use nothing from this module but its argument. Returns
// [{ rule, el, mark, msg, allowed }]; every element a finding names carries data-layout-mark="<mark>" for the picture.
export function auditLayout(cfg) {
  const findings = []
  const tol = cfg.tol
  const phone = innerWidth <= cfg.phoneMax
  let seq = 0
  const styles = new Map()
  const css = el => { let s = styles.get(el); if (!s) { s = getComputedStyle(el); styles.set(el, s) } return s }
  const px = value => parseFloat(value) || 0
  const short = text => text.trim().replace(/\s+/g, ' ').slice(0, 48)
  const describe = el => {
    const classes = typeof el.className === 'string' ? el.className.trim().split(/\s+/).filter(Boolean).slice(0, 2) : []
    const text = short(el.innerText ?? el.textContent ?? '')
    return el.tagName.toLowerCase() + classes.map(name => '.' + name).join('') + (text ? ` "${text}"` : '')
  }
  const add = (rule, el, msg) => {
    let mark = null
    if (el) {
      mark = String(++seq)
      const before = el.getAttribute('data-layout-mark')
      el.setAttribute('data-layout-mark', before ? `${before} ${mark}` : mark)
    }
    const allowed = el ? cfg.allow.findIndex(entry => entry.rule === rule && el.matches(entry.selector)) : -1
    findings.push({ rule, el: el ? describe(el) : null, mark, msg, allowed: allowed >= 0 ? allowed : null })
  }
  const shown = el => el.checkVisibility({ opacityProperty: true, visibilityProperty: true }) && (r => r.width > 1 && r.height > 1)(el.getBoundingClientRect())
  const inFlow = el => !['absolute', 'fixed'].includes(css(el).position)
  const clipsX = el => /(auto|scroll|hidden|clip)/.test(css(el).overflowX)
  const clippedBetween = (el, top) => { for (let p = el.parentElement; p && p !== top; p = p.parentElement) if (clipsX(p)) return true; return false }
  const outOfFlowBetween = (el, top) => { for (let p = el; p && p !== top; p = p.parentElement) if (!inFlow(p)) return true; return false }
  const textNodes = el => {
    const walker = document.createTreeWalker(el, NodeFilter.SHOW_TEXT, { acceptNode: node => node.textContent.trim() && node.parentElement && shown(node.parentElement) && !node.parentElement.closest(cfg.skip) ? NodeFilter.FILTER_ACCEPT : NodeFilter.FILTER_REJECT })
    const nodes = []
    for (let node = walker.nextNode(); node; node = walker.nextNode()) nodes.push(node)
    return nodes
  }
  const rangeOf = target => { const range = document.createRange(); range.selectNodeContents(target); return range }
  const lineCount = node => {
    const tops = []
    for (const rect of rangeOf(node).getClientRects()) if (rect.width > 0.5 && !tops.some(top => Math.abs(top - rect.top) < 3)) tops.push(rect.top)
    return tops.length
  }
  const glyphs = el => { const rect = rangeOf(el).getBoundingClientRect(); return rect.width > 0.5 ? rect : null }
  const hasBox = el => {
    const s = css(el)
    const alpha = color => { const m = color.match(/rgba?\(([^)]+)\)/); if (!m) return color === 'transparent' ? 0 : 1; const parts = m[1].split(/[ ,/]+/).filter(Boolean); return parts.length > 3 ? parseFloat(parts[3]) : 1 }
    const border = ['Top', 'Right', 'Bottom', 'Left'].some(side => px(s[`border${side}Width`]) > 0 && s[`border${side}Style`] !== 'none' && alpha(s[`border${side}Color`]) > 0)
    return alpha(s.backgroundColor) > 0 || s.backgroundImage !== 'none' || border
  }
  const kidsOf = el => [...el.children].filter(kid => kid instanceof HTMLElement && shown(kid) && inFlow(kid) && !kid.matches(cfg.skip))
  const rowsOf = kids => {
    const rows = []
    for (const kid of [...kids].sort((a, b) => a.getBoundingClientRect().top - b.getBoundingClientRect().top)) {
      const rect = kid.getBoundingClientRect()
      const row = rows.at(-1)
      if (row && rect.top < Math.min(...row.map(item => item.getBoundingClientRect().bottom)) - tol) row.push(kid)
      else rows.push([kid])
    }
    for (const row of rows) row.sort((a, b) => a.getBoundingClientRect().left - b.getBoundingClientRect().left)
    return rows
  }
  const maxContent = el => {
    const saved = el.getAttribute('style')
    for (const [name, value] of [['width', 'max-content'], ['min-width', '0'], ['max-width', 'none'], ['flex', '0 0 auto']]) el.style.setProperty(name, value, 'important')
    const width = el.getBoundingClientRect().width
    if (saved === null) el.removeAttribute('style'); else el.setAttribute('style', saved)
    return width
  }
  const run = (rule, check) => { try { check() } catch (error) { add('K13', null, `${rule} denetimi çalışamadı: ${String(error?.message ?? error).split('\n')[0]}`) } }

  const roots = (cfg.scope ? [...document.querySelectorAll(cfg.scope)] : [...document.querySelectorAll('.app-shell main'), ...document.querySelectorAll('.rr-modal')]).filter(shown)
  const all = [...new Set(roots.flatMap(root => [root, ...root.querySelectorAll('*')]))]
    .filter(el => el instanceof HTMLElement && !el.closest(cfg.skip) && shown(el))
  const matching = selector => all.filter(el => el.matches(selector))

  for (const { rule, selector, desktop } of cfg.expect) if (!(desktop && phone) && !matching(selector).length) add(rule, null, `seçici hiçbir öğe bulmadı: ${selector}`)

  run('K1', () => {
    const culprit = (root, edge) => all.find(el => el !== root && root.contains(el) && el.getBoundingClientRect().right > edge + tol && !clippedBetween(el, root))
    if (!cfg.scope && document.documentElement.scrollWidth > innerWidth + tol) {
      add('K1', culprit(document.body, innerWidth) ?? null, `belge yana kayıyor: scrollWidth ${document.documentElement.scrollWidth} > ${innerWidth} px`)
    }
    for (const root of roots) {
      if (root.scrollWidth <= root.clientWidth + tol) continue
      const edge = root.getBoundingClientRect().left + root.clientLeft + root.clientWidth
      add('K1', culprit(root, edge) ?? root, `${describe(root).split(' ')[0]} yana kayıyor: scrollWidth ${root.scrollWidth} > ${root.clientWidth} px`)
    }
    // The page's own content box (main > section.content) never scrolls sideways at any width: a whole page that slides
    // sideways inside main hid from the checks above (UX-001, 6 Dec 2026: Okunamayan Siparişler +204 px at 1024 px).
    if (!cfg.scope) {
      for (const el of all) {
        if (roots.includes(el) || !el.matches('.app-shell main section.content') || el.scrollWidth <= el.clientWidth + tol) continue
        add('K1', el, `sayfa içeriği yana kayıyor: scrollWidth ${el.scrollWidth} > ${el.clientWidth} px`)
      }
    }
    // A scroller inside the page (a table wrapper with overflow-x auto) hides its overflow from the document and main, so the
    // checks above never see it: at a desktop width it must not scroll sideways either.
    if (innerWidth >= cfg.wrapMin) {
      for (const el of all) {
        if (roots.includes(el) || !/(auto|scroll)/.test(css(el).overflowX) || el.scrollWidth <= el.clientWidth + tol) continue
        if (cfg.wrapOwn.some(([selector, from]) => innerWidth < from && el.matches(selector))) continue
        add('K1', el, `${describe(el).split(' ')[0]} (kaydırma kutusu) yana kayıyor: scrollWidth ${el.scrollWidth} > ${el.clientWidth} px, ${innerWidth} px genişlikte`)
      }
    }
  })

  run('K2', () => {
    const reported = new Set()
    for (const box of matching(cfg.boxes)) {
      const b = box.getBoundingClientRect()
      for (const el of box.querySelectorAll('*')) {
        if (reported.has(el) || !(el instanceof HTMLElement) || el.closest(cfg.skip) || !shown(el)) continue
        if (outOfFlowBetween(el, box) || clippedBetween(el, box)) continue
        const r = el.getBoundingClientRect()
        const over = Math.max(r.right - b.right, b.left - r.left)
        if (over > tol) {
          add('K2', el, `${describe(box).split(' ')[0]} kutusundan ${over.toFixed(1)} px taşıyor${clipsX(box) ? ' (kesiliyor)' : ''}`)
          reported.add(el)
          for (const inner of el.querySelectorAll('*')) reported.add(inner)
        }
      }
    }
    // A button's own content (icon, label) stays inside the button: a clipped label ("Excel'e Akta") or an icon pushed out of the
    // left edge is a finding even when the button clips it with overflow hidden or an ellipsis.
    for (const button of matching('button, a.rr-btn, .rv-button')) {
      if (reported.has(button) || button.closest(cfg.skip) || !shown(button)) continue
      const b = button.getBoundingClientRect()
      let out = 0
      let hasLabel = false
      const inFlow = el => { for (let node = el; node && node !== button; node = node.parentElement) if (['absolute', 'fixed'].includes(css(node).position) || css(node).display === 'none') return false; return true }
      const walker = document.createTreeWalker(button, NodeFilter.SHOW_TEXT)
      for (let node = walker.nextNode(); node; node = walker.nextNode()) {
        if (!node.textContent.trim() || !node.parentElement || !inFlow(node.parentElement) || !shown(node.parentElement)) continue
        // a label that ends in an ellipsis is a deliberate shortening; only what spills outside the button counts
        if (css(node.parentElement).textOverflow === 'ellipsis') continue
        hasLabel = true
        const range = document.createRange(); range.selectNodeContents(node)
        const r = range.getBoundingClientRect()
        out = Math.max(out, r.right - b.right, b.left - r.left)
      }
      if (!hasLabel) continue
      // the label's icon too (svg / img beside the text)
      for (const icon of button.querySelectorAll('svg, img')) {
        if (!inFlow(icon) || !shown(icon)) continue
        const r = icon.getBoundingClientRect()
        out = Math.max(out, r.right - b.right, b.left - r.left)
      }
      if (out > tol) { add('K2', button, `düğme içeriği düğmeye sığmıyor (${out.toFixed(1)} px taşma/kesilme)`); reported.add(button) }
    }
    for (const el of all) {
      if (reported.has(el)) continue
      if (![...el.childNodes].some(node => node.nodeType === 3 && node.textContent.trim())) continue
      const s = css(el)
      if (s.display === 'inline' || s.display === 'contents') continue
      const text = el.textContent.trim()
      const numeric = /\d/.test(text) && /^[\s\d.,%₺$€+\-−–/:x×()]+$/.test(text)
      if (clipsX(el)) {
        if (el.scrollWidth <= el.clientWidth + tol || /(auto|scroll)/.test(s.overflowX)) continue
        if (numeric) add('K2', el, `rakam kesildi (${el.scrollWidth} > ${el.clientWidth} px)`)
        else if (s.textOverflow !== 'ellipsis') add('K2', el, `metin ellipsis olmadan kesildi (${el.scrollWidth} > ${el.clientWidth} px)`)
        continue
      }
      const r = el.getBoundingClientRect()
      const range = document.createRange()
      let left = Infinity
      let right = -Infinity
      for (const node of el.childNodes) {
        if (node.nodeType !== 3 || !node.textContent.trim()) continue
        range.selectNodeContents(node)
        const rect = range.getBoundingClientRect()
        left = Math.min(left, rect.left); right = Math.max(right, rect.right)
      }
      const over = Math.max(right - r.right, r.left - left)
      if (over > tol) add('K2', el, `yazı kendi kutusunun ${over.toFixed(1)} px dışına taşıyor`)
    }
    // An icon and its text keep the gap their flex/grid parent gives them (a nowrap text in a too narrow track slides
    // over the icon).
    const isIcon = el => el.matches('svg, img, .ui-icon') || (el.children.length === 1 && el.firstElementChild.matches('svg, img') && !el.textContent.trim())
    for (const el of all) {
      const s = css(el)
      if (!/(flex|grid)/.test(s.display) || (s.display.includes('flex') && s.flexDirection.startsWith('column'))) continue
      const gap = px(s.columnGap)
      if (gap < 2) continue
      const kids = [...el.children].filter(kid => shown(kid) && inFlow(kid))
      for (let index = 0; index + 1 < kids.length; index += 1) {
        const [first, second] = [kids[index], kids[index + 1]]
        const [icon, label] = isIcon(first) && !isIcon(second) ? [first, second] : !isIcon(first) && isIcon(second) ? [second, first] : [null, null]
        if (!icon || !label.textContent.trim()) continue
        const a = icon.getBoundingClientRect()
        const full = glyphs(label)
        if (!full) continue
        // What is drawn: a label cut with an ellipsis (or clipped inside the label) shows only its own box.
        let [left, right] = [full.left, full.right]
        for (let p = textNodes(label)[0]?.parentElement ?? label; p && p !== el; p = p.parentElement) {
          if (!clipsX(p)) continue
          const box = p.getBoundingClientRect()
          left = Math.max(left, box.left); right = Math.min(right, box.right)
        }
        const t = { left, right, top: full.top, bottom: full.bottom }
        if (a.bottom <= t.top || t.bottom <= a.top) continue
        const distance = icon === first ? t.left - a.right : a.left - t.right
        if (distance < gap - tol) add('K2', label, `ikon–yazı boşluğu ${distance.toFixed(1)} px, olması gereken ${gap} px (yazı ikona taşıyor)`)
      }
    }
  })

  const controls = matching(cfg.controls).filter(el => !(el.matches('button, a') && !hasBox(el)))
  // A segment item: one of two or more sibling buttons that sit inside their parent's own 36 px bar (a framed box), smaller
  // than it. The bar is the control the 36 px rule measures; its items are the choices inside it (Dashboard's Dönem segment).
  const segmentItem = el => {
    const bar = el.parentElement
    if (!bar || !el.matches('button') || !hasBox(bar) || bar.querySelectorAll(':scope > button').length < 2) return false
    const barHeight = bar.getBoundingClientRect().height
    return Math.abs(barHeight - cfg.controlHeight) <= tol && el.getBoundingClientRect().height < barHeight - tol
  }
  run('K3', () => {
    for (const el of controls) {
      if (el.closest(cfg.controlExempt) || segmentItem(el)) continue
      const h = (el.closest(cfg.searchBoxes) ?? el).getBoundingClientRect().height
      if (phone && Math.abs(h - cfg.controlHeight) > tol && Math.abs(h - cfg.touch) > tol) add('K3', el, `telefonda kontrol yüksekliği ${h.toFixed(1)} px; ${cfg.controlHeight} ya da ${cfg.touch} px olmalı`)
      if (!phone && Math.abs(h - cfg.controlHeight) > tol) add('K3', el, `kontrol yüksekliği ${h.toFixed(1)} px ≠ ${cfg.controlHeight} px`)
    }
  })

  run('K4', () => {
    for (const el of [...new Set([...controls, ...matching(cfg.cards), ...matching(cfg.badges)])]) {
      if (el.closest(cfg.radiusExempt) || !hasBox(el)) continue
      const r = el.getBoundingClientRect()
      const pill = Math.min(r.width, r.height) / 2 - tol
      const corners = ['TopLeft', 'TopRight', 'BottomRight', 'BottomLeft'].map(corner => {
        const value = css(el)[`border${corner}Radius`].split(' ')[0]
        return value.endsWith('%') ? (parseFloat(value) / 100) * r.width : px(value)
      })
      const bad = corners.filter(value => value < pill && value > tol && !cfg.radii.some(allowed => Math.abs(value - allowed) <= 0.5))
      if (bad.length) add('K4', el, `köşe yarıçapı ${[...new Set(corners.map(value => +value.toFixed(1)))].join('/')} px; ${cfg.radii.join(', ')} ya da hap olmalı`)
      else if (corners.every(value => value <= tol)) add('K4', el, `köşeleri kare (0 px); ${cfg.radii.join(', ')} ya da hap olmalı`)
    }
  })

  run('K14', () => {
    for (const el of matching(cfg.badges)) {
      if (el.closest(cfg.radiusExempt) || !hasBox(el) || !(el.textContent ?? '').trim() || el.getBoundingClientRect().height > 32) continue
      const size = px(css(el).fontSize)
      if (size > cfg.badgeMaxFont + 0.1) add('K14', el, `rozet yazısı ${size} px; en çok ${cfg.badgeMaxFont} px olmalı`)
    }
  })

  run('K5', () => {
    const probe = document.createElement('i')
    probe.style.cssText = 'position:absolute;width:1px;height:1px;background-color:var(--rv-color-primary)'
    ;(roots[0] ?? document.body).append(probe)
    const primary = getComputedStyle(probe).backgroundColor
    probe.remove()
    for (const el of matching('input[type="checkbox"], input[type="radio"]')) {
      if (el.closest(cfg.switches)) continue
      const s = css(el)
      const r = el.getBoundingClientRect()
      const kind = el.type === 'radio' ? 'radyo' : 'onay kutusu'
      if (s.appearance !== 'none') add('K5', el, `stilsiz yerel ${kind} (appearance: ${s.appearance})`)
      if (Math.abs(r.width - cfg.checkbox) > tol || Math.abs(r.height - cfg.checkbox) > tol) add('K5', el, `${kind} ${r.width.toFixed(1)}×${r.height.toFixed(1)} px ≠ ${cfg.checkbox}×${cfg.checkbox}`)
      const radius = px(s.borderTopLeftRadius.split(' ')[0]) * (s.borderTopLeftRadius.endsWith('%') ? r.width / 100 : 1)
      if (radius < Math.min(r.width, r.height) / 2 - tol) add('K5', el, `${kind} yuvarlak değil (köşe ${radius.toFixed(1)} px)`)
      if (el.type === 'checkbox' && el.checked && s.appearance === 'none' && s.backgroundImage === 'none' && s.backgroundColor !== primary) add('K5', el, `işaretli onay kutusu ${s.backgroundColor}, birincil renk ${primary} olmalı`)
    }
  })

  run('K6', () => {
    for (const row of matching(cfg.rows)) {
      const kids = kidsOf(row)
      if (kids.length < 2) continue
      const lines = rowsOf(kids)
      if (lines.length < 2) continue
      // A phone sheet's footer with an odd number of buttons (3) puts the first one on its own full-width line above the
      // others by design (styles/phone-sheets.css, "first-of-type:nth-last-of-type(odd) { flex-basis: 100% }"; UX audit 6 Dec
      // 2026, 06-ux §3.2): that is not a dropped line.
      if (phone && row.matches('.rr-m-foot') && kids.length % 2 === 1 && lines[0].length === 1 && lines.length === 2) continue
      const s = css(row)
      const gap = px(s.columnGap)
      const room = row.clientWidth - px(s.paddingLeft) - px(s.paddingRight)
      const need = kids.reduce((sum, kid) => sum + Math.max(maxContent(kid), px(css(kid).minWidth)), 0) + gap * (kids.length - 1)
      if (need > room + tol) continue
      const dropped = lines[1][0]
      add('K6', dropped, `${describe(row).split(' ')[0]}: "${short(dropped.innerText ?? '') || describe(dropped)}" ${lines.length}. satıra düştü (top ${Math.round(dropped.getBoundingClientRect().top)} ≠ ${Math.round(lines[0][0].getBoundingClientRect().top)}; sığıyordu: ${Math.round(need)} ≤ ${Math.round(room)} px)`)
    }
    for (const el of matching(cfg.labels)) {
      if (el.closest(cfg.labelExempt)) continue
      for (const node of textNodes(el)) {
        const lines = lineCount(node)
        if (lines > 1) { add('K6', el, `etiket ${lines} satıra bölündü: "${short(node.textContent)}"`); break }
      }
    }
  })

  run('K9', () => {
    for (const strip of matching(cfg.strips)) {
      const cards = kidsOf(strip)
      const lines = rowsOf(cards)
      const counts = lines.map(line => line.length)
      if (cards.length === 6 && lines.length === 1) {
        for (const card of cards) {
          const broken = textNodes(card).find(node => lineCount(node) > 1)
          if (broken) add('K9', card, `6 kart tek satırda ama metin iki satıra bölündü: "${short(broken.textContent)}" (3+3 olmalı)`)
          const cut = [...card.querySelectorAll('*')].find(el => el instanceof HTMLElement && !el.closest(cfg.skip) && shown(el) && clipsX(el) && el.scrollWidth > el.clientWidth + tol)
          if (cut) add('K9', cut, `6 kart tek satırda ama metin kesildi (${cut.scrollWidth} > ${cut.clientWidth} px; 3+3 olmalı)`)
        }
        continue
      }
      if (lines.length < 2) continue
      const uneven = counts.some(count => count !== counts[0])
      const sixWrong = cards.length === 6 && !phone && counts.join('+') !== '3+3'
      if (uneven || sixWrong) add('K9', lines.at(-1)[0], `${cards.length} kart ${counts.join('+')} dizildi; ${cards.length === 6 ? 'tek satır ya da 3+3' : 'eşit satırlar'} olmalı`)
      const width = lines[0][0].getBoundingClientRect().width
      const stretched = lines.at(-1).find(card => card.getBoundingClientRect().width > width + tol)
      if (stretched) add('K9', stretched, `son satırdaki kart gerilmiş (${stretched.getBoundingClientRect().width.toFixed(0)} > ${width.toFixed(0)} px)`)
    }
    for (const { container, align = [], heightTol = 2 } of cfg.equalRows) {
      for (const holder of matching(container)) {
        for (const line of rowsOf(kidsOf(holder))) {
          if (line.length < 2) continue
          const heights = line.map(card => card.getBoundingClientRect().height)
          if (Math.max(...heights) - Math.min(...heights) > heightTol) add('K9', line[heights.indexOf(Math.max(...heights))], `aynı satırdaki kartlar eşit yükseklikte değil (${heights.map(h => h.toFixed(0)).join('/')} px)`)
          for (const part of align) {
            const tops = line.map(card => card.querySelector(part)).filter(Boolean).map(el => el.getBoundingClientRect().top)
            if (tops.length > 1 && Math.max(...tops) - Math.min(...tops) > tol) add('K9', line.map(card => card.querySelector(part)).find(Boolean), `${part} kartlar arasında aynı hizada değil (top ${tops.map(top => top.toFixed(0)).join('/')})`)
          }
        }
      }
    }
  })

  run('K11', () => {
    const near = (a, b) => b === undefined || Math.abs(a - b) <= tol
    // A cell takes a column unless it is display: none; a visibility: hidden, transparent or zero-width cell still holds its column,
    // so skipping it by "shown" counted every later cell one column early (UX-008).
    const inGrid = cell => css(cell).display !== 'none'
    for (const table of matching('table')) {
      const head = table.tHead && [...table.tHead.rows].filter(shown).at(-1)
      if (!head) continue
      const starts = []
      const ends = []
      let index = 0
      for (const cell of head.cells) {
        if (!inGrid(cell)) continue
        const r = cell.getBoundingClientRect()
        starts[index] = r.left; index += cell.colSpan; ends[index - 1] = r.right
      }
      const seen = new Set()
      for (const body of table.tBodies) {
        for (const row of [...body.rows].slice(0, 300)) {
          if (!shown(row)) continue
          let column = 0
          for (const cell of row.cells) {
            if (!inGrid(cell)) continue
            const r = cell.getBoundingClientRect()
            const last = column + cell.colSpan - 1
            if (column >= index && !seen.has('extra')) { seen.add('extra'); add('K11', cell, `hücre (sütun ${column + 1}) başlığın bittiği yerden sonra: başlıkta ${index} sütun var`) }
            const key = `${column}-${last}-${row.className}`
            if (!seen.has(key) && (!near(r.left, starts[column]) || !near(r.right, ends[last]))) {
              seen.add(key)
              add('K11', cell, `hücre (sütun ${column + 1}${last > column ? `–${last + 1}` : ''}) başlıkla hizasız: sol ${r.left.toFixed(1)} / ${starts[column]?.toFixed(1)}, sağ ${r.right.toFixed(1)} / ${ends[last]?.toFixed(1)}`)
            }
            column = last + 1
          }
        }
      }
    }
    for (const { head: headSelector, row: rowSelector } of cfg.divTables) {
      for (const head of matching(headSelector)) {
        const columns = kidsOf(head).map(el => el.getBoundingClientRect())
        const seen = new Set()
        for (const row of [...head.parentElement.querySelectorAll(rowSelector)].filter(shown).slice(0, 300)) {
          // A card (named grid areas, as the invoice list from a phone to a tablet) has no columns: its head is a row of filter chips, not column titles.
          if (css(row).gridTemplateAreas !== 'none') continue
          const cells = kidsOf(row)
          if (cells.length !== columns.length) {
            if (!seen.has('count')) { seen.add('count'); add('K11', row, `satırda ${cells.length} hücre var, başlıkta ${columns.length} sütun`) }
            continue
          }
          cells.forEach((cell, column) => {
            const r = cell.getBoundingClientRect()
            if (seen.has(column) || (near(r.left, columns[column].left) && near(r.right, columns[column].right))) return
            seen.add(column)
            add('K11', cell, `hücre (sütun ${column + 1}) başlıkla hizasız: sol ${r.left.toFixed(1)} / ${columns[column].left.toFixed(1)}, sağ ${r.right.toFixed(1)} / ${columns[column].right.toFixed(1)}`)
          })
        }
      }
    }
  })

  return findings
}
