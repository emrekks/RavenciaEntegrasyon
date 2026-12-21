// The design-rule sweep's rules (CLAUDE.md "UI" and the owner's shared rules of 8 Nov 2026), measured inside the page by
// auditDesign() below. They add to the layout check's K rules (layout-rules.mjs, which design-sweep.mjs runs as well):
//   D1  control higher than 36 px (44 px on a phone), or a compact control grown by an inherited 44 px min-height
//   D2  corner radius off 7 / 12 / 14 / round on any box the K4 lists do not cover
//   D3  font size off the panel's scale, or different from twins (same tag and classes) beside it
//   D4  padding of a card different from the cards beside it, or off the panel's card padding scale
//   D5  flex / grid gap off the panel's gap scale
//   D6  two siblings overlapping
//   D7  a short text wrapping while its line has room for it
//   D8  a field dropdown not as wide as its trigger (or wider than its longest option needs), or not left-aligned with it
//   D9  dead vertical gap: a card stretched more than 24 px below its content beside a sibling at content height
//   D10 a window, sheet or menu narrower than its content (it scrolls or cuts sideways)
//   D11 tap target under 28 px on a phone
//   D12 Title Case broken in a button, label, tab, option or column text (Turkish casing)
//   D13 an opened layer outside the window or under the bottom dock
// The scales are the values the panel uses: every value on at least 0.3 % of the measured elements of the first full
// sweep (6 Dec 2026), plus the design tokens (--rv-font-size-*, --rv-space-*). Change
// them only with the design, never to silence a finding (fix the CSS, or leave the finding in design-sweep-allow.mjs for
// its page package).

export const PHONE_MAX_WIDTH = 760
export const designRuleNames = {
  D1: 'kontrol yüksekliği', D2: 'köşe yarıçapı (diğer kutular)', D3: 'yazı boyu ölçeği', D4: 'kart iç boşluğu', D5: 'boşluk (gap) ölçeği',
  D6: 'üst üste binme', D7: 'gereksiz satır kırılması', D8: 'açılır liste genişliği', D9: 'ölü dikey boşluk', D10: 'pencere içeriğe dar',
  D11: 'dokunma hedefi', D12: 'Title Case', D13: 'katman yerleşimi',
}
export const designSeverity = { D1: 'medium', D2: 'low', D3: 'low', D4: 'low', D5: 'low', D6: 'medium', D7: 'medium', D8: 'medium', D9: 'medium', D10: 'high', D11: 'medium', D12: 'low', D13: 'high' }

/** Font sizes (px) the panel's type scale uses; anything else is off the scale. */
export const FONT_SCALE = [10, 10.5, 11, 11.5, 12, 12.5, 13, 13.5, 14, 15, 16, 17, 18, 19, 22, 24, 34]
/** Flex / grid gaps (px). */
export const GAP_SCALE = [0, 1, 2, 3, 4, 5, 6, 8, 9, 10, 12, 14, 16, 20, 24]
/** Card padding values (px, each side). */
export const PADDING_SCALE = [0, 4, 5, 6, 7, 8, 10, 12, 14, 16, 18, 20, 22, 24]
/** Words that stay lower case anywhere inside a Title Case label: Turkish conjunctions and particles. */
export const MINOR_WORDS = ['ve', 'ile', 'veya', 'ya', 'da', 'de', 'ki', 'mi', 'mı', 'için', 'göre', 'kadar', 'x', 'vs']
/** Units and counted nouns: lower case right after a number ("3 gün", "12 ürün", any word) or alone in brackets ("Süre (gün)"), never as a word of their own ("Seçili ürün" is a mistake). */
export const UNIT_WORDS = ['adet', 'gün', 'saat', 'dk', 'sn', 'sa', 'px', 'kg', 'cm', 'ay', 'yıl', 'hafta', 'kez', 'kayıt', 'ürün', 'sipariş', 'tl']

export function designConfig({ scope = null, layer = false, trigger = null, phone = false } = {}) {
  return {
    scope, layer, trigger, phone, tol: 1, radii: [7, 12, 14], controlHeight: 36, touch: 44, tap: 28, deadGap: 24,
    fontScale: FONT_SCALE, gapScale: GAP_SCALE, paddingScale: PADDING_SCALE, minor: MINOR_WORDS, units: UNIT_WORDS,
    skip: '[data-layout-skip], .rv-card-bg, .rr-metric-tip, .sr-only, .visually-hidden, [aria-hidden="true"], [data-layout-frame], .rv-splash-screen',
    // K4 measures these already (layout-rules.mjs controls, cards and badges): D2 looks at every other box.
    k4: 'button, a.rr-btn, select, .rr-trigger, input, .rr-metrics > *, .invoice-reference-metrics > *, .rr-panel, .rr-fcard, .rr-modal, .mpc-card, .status-ring, .mpc-status, .rv-badge, [class*="badge"], [class*="chip"], [class*="-tag"]',
    controls: 'button, a.rr-btn, a[role="button"], select, .rr-trigger, [role="combobox"], input:not([type="checkbox"]):not([type="radio"]):not([type="hidden"]):not([type="range"]):not([type="file"]):not([type="color"])',
    controlExempt: '.rv-topbar, .rv-dock-layer, .rv-tabs, [role="tab"], .rr-metrics, .invoice-reference-metrics, textarea, .rv-sidebar, .app-sidebar, nav.sidebar, [role="slider"]',
    /** D12: text the owner typed himself (names of reply templates): written as he wants, never judged. */
    userText: '.rv-question-bubbles',
    titled: 'button, [role="tab"], th, label, legend, [role="option"], [role="menuitem"], .rr-trigger, summary',
  }
}

// Runs inside the page (page.evaluate serialises it): it may use nothing from this module but its argument. Returns
// { findings, stats }; every element a finding names carries data-sweep-mark="<mark>" for its picture and its CSS source.
export function auditDesign(cfg) {
  const findings = []
  const tol = cfg.tol
  const phone = cfg.phone
  window.__sweepSeq ??= 0
  const styles = new Map()
  const css = el => { let s = styles.get(el); if (!s) { s = getComputedStyle(el); styles.set(el, s) } return s }
  const px = value => parseFloat(value) || 0
  const short = text => String(text ?? '').trim().replace(/\s+/g, ' ').slice(0, 60)
  const stateClass = /^(rr-on|is-|active$|open$|rr-open|selected$|rr-closing|has-)/
  const sigOf = el => el.tagName.toLowerCase() + (typeof el.className === 'string' ? el.className.trim().split(/\s+/).filter(name => name && !stateClass.test(name)).slice(0, 3).map(name => '.' + name).join('') : '')
  const pathOf = el => { const parts = []; for (let node = el; node && node !== document.body && parts.length < 4; node = node.parentElement) { const sig = sigOf(node); if (sig.includes('.') || node === el) parts.unshift(sig) } return parts.join(' > ') }
  const add = (rule, el, msg, extra = {}) => {
    const mark = `s${++window.__sweepSeq}`
    const before = el.getAttribute('data-sweep-mark')
    el.setAttribute('data-sweep-mark', before ? `${before} ${mark}` : mark)
    findings.push({ rule, sig: sigOf(el), path: pathOf(el), text: short(el.innerText ?? el.textContent ?? ''), mark, msg, ...extra })
  }
  const shown = el => el.checkVisibility({ opacityProperty: true, visibilityProperty: true }) && (r => r.width > 1 && r.height > 1)(el.getBoundingClientRect())
  const inFlow = el => !['absolute', 'fixed'].includes(css(el).position)
  const alpha = color => { const m = color.match(/rgba?\(([^)]+)\)/); if (!m) return color === 'transparent' ? 0 : 1; const parts = m[1].split(/[ ,/]+/).filter(Boolean); return parts.length > 3 ? parseFloat(parts[3]) : 1 }
  const hasBox = el => {
    const s = css(el)
    const border = ['Top', 'Right', 'Bottom', 'Left'].some(side => px(s[`border${side}Width`]) > 0 && s[`border${side}Style`] !== 'none' && alpha(s[`border${side}Color`]) > 0)
    return alpha(s.backgroundColor) > 0 || (s.backgroundImage !== 'none' && !s.backgroundImage.startsWith('url(')) || border
  }
  const ownText = el => [...el.childNodes].filter(node => node.nodeType === 3 && node.textContent.trim())
  const rangeOf = node => { const range = document.createRange(); range.selectNodeContents(node); return range }
  const lineCount = node => { const tops = []; for (const rect of rangeOf(node).getClientRects()) if (rect.width > 0.5 && !tops.some(top => Math.abs(top - rect.top) < 3)) tops.push(rect.top); return tops.length }
  const withStyle = (el, pairs, read) => {
    const saved = el.getAttribute('style')
    for (const [name, value] of pairs) el.style.setProperty(name, value, 'important')
    const out = read()
    if (saved === null) el.removeAttribute('style'); else el.setAttribute('style', saved)
    return out
  }
  const maxContent = el => withStyle(el, [['width', 'max-content'], ['min-width', '0'], ['max-width', 'none'], ['flex', '0 0 auto']], () => el.getBoundingClientRect().width)
  const run = (rule, check) => { try { check() } catch (error) { findings.push({ rule: 'D0', sig: null, path: null, text: '', mark: null, msg: `${rule} denetimi çalışamadı: ${String(error?.message ?? error).split('\n')[0]}` }) } }
  const near = (value, scale) => scale.some(step => Math.abs(value - step) <= 0.26)

  const roots = (cfg.scope ? [...document.querySelectorAll(cfg.scope)] : [...document.querySelectorAll('.app-shell main')]).filter(shown)
  const all = [...new Set(roots.flatMap(root => [root, ...root.querySelectorAll('*')]))].filter(el => el instanceof HTMLElement && !el.closest(cfg.skip) && shown(el))
  const stats = { elements: all.length, fonts: {}, gaps: {}, paddings: {} }
  const tally = (bucket, value, sig) => { const key = String(+value.toFixed(2)); const entry = bucket[key] ??= { count: 0, sigs: [] }; entry.count += 1; if (entry.sigs.length < 4 && !entry.sigs.includes(sig)) entry.sigs.push(sig) }

  run('D1', () => {
    for (const el of all.filter(node => node.matches(cfg.controls))) {
      if (el.closest(cfg.controlExempt)) continue
      const boxed = !el.matches('button, a') || hasBox(el)
      const text = (el.innerText ?? '').trim()
      if (el.matches('button, a') && text.includes('\n')) continue // a card or row drawn as a button: several lines by design
      if (el.matches('button, a') && el.getBoundingClientRect().height > 90) continue // a tile (Görsel Ekle, a drop zone), not a control
      if (el.matches('button, a') && (el.matches('[class*="thumb"]') || (text.length <= 3 && el.querySelector('img, picture')))) continue // a picture (with its quantity) that opens a preview
      const r = el.getBoundingClientRect()
      const s = css(el)
      const limit = phone ? cfg.touch : cfg.controlHeight
      const natural = px(s.minHeight) >= 40 ? withStyle(el, [['min-height', '0']], () => el.getBoundingClientRect().height) : r.height
      // On a phone a 44 px row of a sheet or menu is the touch size by design; a chip, pill, tag or segment grown to 44 is not.
      const rowOfSheet = phone && el.matches('[role="option"], [role="menuitem"], [role="radio"], .rr-opt, .rr-menu > button')
      const leak = px(s.minHeight) >= 40 && natural < r.height - tol && natural <= 32 && !rowOfSheet
      if (leak && (boxed || !phone)) add('D1', el, `${r.height.toFixed(0)} px: min-height ${s.minHeight} büyütüyor, içeriği ${natural.toFixed(0)} px (kompakt kontrol)`, { prop: 'min-height', value: r.height, expected: phone ? '≤ 36 (kompakt)' : 36, leak: true })
      else if (boxed && r.height > limit + tol) {
        const prop = natural < r.height - tol ? 'min-height' : withStyle(el, [['height', 'auto']], () => el.getBoundingClientRect().height) < r.height - tol ? 'height' : 'padding'
        add('D1', el, `kontrol yüksekliği ${r.height.toFixed(0)} px > ${limit} px`, { prop, value: r.height, expected: limit })
      }
    }
  })

  run('D2', () => {
    for (const el of all) {
      if (el.matches(cfg.k4) || el.matches('img, svg, canvas, video, iframe, input, progress, meter') || !hasBox(el)) continue
      const r = el.getBoundingClientRect()
      if (r.width < 14 || r.height < 14) continue
      const s = css(el)
      const corners = ['TopLeft', 'TopRight', 'BottomRight', 'BottomLeft'].map(corner => { const value = s[`border${corner}Radius`].split(' ')[0]; return value.endsWith('%') ? (parseFloat(value) / 100) * r.width : px(value) })
      const pill = Math.min(r.width, r.height) / 2 - tol
      const bad = corners.filter(value => value > tol && value < pill && !cfg.radii.some(step => Math.abs(value - step) <= 0.5))
      if (!bad.length) continue
      const parent = el.parentElement && css(el.parentElement)
      if (parent && parent.borderTopLeftRadius === s.borderTopLeftRadius) continue // inherits its holder's corner
      add('D2', el, `köşe yarıçapı ${[...new Set(corners.map(value => +value.toFixed(1)))].join('/')} px; 7, 12, 14 ya da yuvarlak olmalı`, { prop: 'border-radius', value: bad[0], expected: '7/12/14' })
    }
  })

  run('D3', () => {
    const twins = new Map()
    for (const el of all) {
      if (!ownText(el).length) continue
      const s = css(el)
      if (s.display === 'contents') continue
      const size = px(s.fontSize)
      if (size === 0) continue // text hidden on purpose (font-size: 0: a phone card shows an icon or a pseudo-element instead), not a size
      tally(stats.fonts, size, sigOf(el))
      if (!near(size, cfg.fontScale)) add('D3', el, `yazı boyu ${size} px ölçek dışında`, { prop: 'font-size', value: size, expected: 'ölçek' })
      if (el.parentElement && typeof el.className === 'string' && el.className.trim()) {
        const key = el.parentElement
        if (!twins.has(key)) twins.set(key, [])
        twins.get(key).push(el)
      }
    }
    for (const kids of twins.values()) {
      const groups = new Map()
      for (const kid of kids) { const key = kid.tagName + '|' + kid.className; if (!groups.has(key)) groups.set(key, []); groups.get(key).push(kid) }
      for (const group of groups.values()) {
        if (group.length < 3) continue
        const sizes = group.map(kid => px(css(kid).fontSize))
        const countOf = size => sizes.filter(value => Math.abs(value - size) <= 0.3).length
        const common = [...sizes].sort((a, b) => countOf(b) - countOf(a))[0]
        // Judged against a majority only (as D4 does): twins split evenly set no norm, and which half is "wrong" would depend on DOM order.
        for (const kid of group) if (Math.abs(px(css(kid).fontSize) - common) > 0.3 && countOf(px(css(kid).fontSize)) < countOf(common)) add('D3', kid, `yazı boyu ${css(kid).fontSize}, aynı sınıftaki kardeşleri ${common} px`, { prop: 'font-size', value: px(css(kid).fontSize), expected: common })
      }
    }
  })

  const isDivider = el => {
    const s = css(el)
    const lines = ['Top', 'Right', 'Bottom', 'Left'].filter(side => px(s[`border${side}Width`]) > 0 && s[`border${side}Style`] !== 'none' && alpha(s[`border${side}Color`]) > 0)
    return lines.length === 1 && alpha(s.backgroundColor) === 0 && (s.backgroundImage === 'none' || s.backgroundImage.startsWith('url(')) && px(s.borderTopLeftRadius) === 0
  }

  // Cards: a box of some size with a background or a border holding other elements.
  const isCard = el => { const r = el.getBoundingClientRect(); return r.width >= 120 && r.height >= 48 && el.children.length > 0 && hasBox(el) && !el.matches('main, .app-shell, section.content, button, a, input, select, textarea, table, thead, tbody, tr, td, th, img, svg, ul, ol, li, label') }
  const cards = all.filter(isCard)

  run('D4', () => {
    const pads = el => { const s = css(el); return [s.paddingTop, s.paddingRight, s.paddingBottom, s.paddingLeft].map(px) }
    for (const card of cards) {
      const p = pads(card)
      for (const value of p) tally(stats.paddings, value, sigOf(card))
      const off = p.filter(value => !near(value, cfg.paddingScale))
      if (off.length) add('D4', card, `kart iç boşluğu ${p.join(' ')} px ölçek dışında (${off.join(', ')})`, { prop: 'padding', value: off[0], expected: 'ölçek' })
    }
    const seen = new Set()
    for (const card of cards) {
      const parent = card.parentElement
      if (!parent || seen.has(parent) || !/(flex|grid)/.test(css(parent).display)) continue
      seen.add(parent)
      // A tab row keeps its padding for its tabs and a heading divided by one border line is no card: neither is judged against the cards beside it.
      const siblings = [...parent.children].filter(kid => cards.includes(kid) && inFlow(kid) && !kid.matches('.rv-tabs') && !isDivider(kid))
      if (siblings.length < 2) continue
      const keys = siblings.map(kid => pads(kid).join(' '))
      const counts = keys.reduce((map, key) => map.set(key, (map.get(key) ?? 0) + 1), new Map())
      if (counts.size < 2) continue
      const common = [...counts].sort((a, b) => b[1] - a[1])[0][0]
      if (common === '0 0 0 0') continue // frames whose rows carry the padding (lists, tables) set no norm for a card beside them
      siblings.forEach((kid, index) => { if (keys[index] !== common && counts.get(keys[index]) < counts.get(common)) add('D4', kid, `kart iç boşluğu ${keys[index]} px, yanındaki kartlar ${common} px`, { prop: 'padding', value: keys[index], expected: common }) })
    }
  })

  run('D5', () => {
    for (const el of all) {
      const s = css(el)
      if (!/(flex|grid)/.test(s.display) || el.children.length < 2) continue
      for (const [name, value] of [['row-gap', px(s.rowGap)], ['column-gap', px(s.columnGap)]]) {
        if (s[name === 'row-gap' ? 'rowGap' : 'columnGap'] === 'normal') continue
        tally(stats.gaps, value, sigOf(el))
        if (!near(value, cfg.gapScale)) add('D5', el, `${name} ${value} px ölçek dışında`, { prop: 'gap', value, expected: 'ölçek' })
      }
    }
  })

  run('D6', () => {
    const content = el => ownText(el).length || hasBox(el) || el.matches('img, svg, button, input, select')
    for (const parent of all) {
      // A sticky bar rests over the content only until the pane scrolls: it is not an overlap.
      const kids = [...parent.children].filter(kid => kid instanceof HTMLElement && !kid.closest(cfg.skip) && shown(kid) && inFlow(kid) && css(kid).position !== 'sticky' && !/^(inline|contents)$/.test(css(kid).display) && content(kid))
      if (kids.length < 2 || kids.length > 60) continue
      const rects = kids.map(kid => kid.getBoundingClientRect())
      for (let i = 0; i < kids.length; i += 1) for (let j = i + 1; j < kids.length; j += 1) {
        const a = rects[i]; const b = rects[j]
        const x = Math.min(a.right, b.right) - Math.max(a.left, b.left)
        const y = Math.min(a.bottom, b.bottom) - Math.max(a.top, b.top)
        if (x > 3 && y > 3) { add('D6', kids[j], `"${short(kids[i].innerText ?? '') || sigOf(kids[i])}" ile ${x.toFixed(0)}×${y.toFixed(0)} px üst üste biniyor`, { value: Math.round(x * y) }); break }
      }
    }
  })

  run('D7', () => {
    for (const el of all) {
      if (el.matches('button, [role="tab"], td, th, p, li, textarea, option') || el.closest('td, th, p')) continue
      const nodes = ownText(el)
      if (!nodes.length) continue
      const text = nodes.map(node => node.textContent).join(' ').trim()
      if (text.length > 60 || !nodes.some(node => lineCount(node) > 1)) continue
      const s = css(el)
      if (s.display === 'inline' || s.display === 'contents' || s.whiteSpace.startsWith('pre')) continue
      const parent = el.parentElement
      if (!parent) continue
      const ps = css(parent)
      const room = parent.clientWidth - px(ps.paddingLeft) - px(ps.paddingRight)
      const need = maxContent(el)
      const width = el.getBoundingClientRect().width
      let free = 0
      if (/flex/.test(ps.display) && !ps.flexDirection.startsWith('column')) {
        const top = el.getBoundingClientRect().top
        const line = [...parent.children].filter(kid => kid !== el && shown(kid) && inFlow(kid) && Math.abs(kid.getBoundingClientRect().top - top) < el.getBoundingClientRect().height)
        free = room - line.reduce((sum, kid) => sum + kid.getBoundingClientRect().width, 0) - px(ps.columnGap) * line.length - width
      } else if (/^(block|flow-root|list-item)$/.test(ps.display) && /^(block|inline-block|flex|grid|inline-flex|inline-grid|flow-root)$/.test(s.display)) free = room - width
      else continue
      if (need - width > tol && free >= need - width - tol) add('D7', el, `"${short(text)}" ${nodes.map(lineCount).reduce((a, b) => Math.max(a, b), 0)} satıra kırıldı; satırda ${free.toFixed(0)} px boş, ${(need - width).toFixed(0)} px yetiyordu`, { prop: 'width', value: Math.round(width), expected: Math.round(need) })
    }
  })

  // A card stands on its own: a frame on at least three sides, or rounded corners. A side column of a workbench (a surface
  // divided from its neighbour by one border, like the label designer's library and inspector) takes the workbench's height by design.
  const stands = el => {
    const s = css(el)
    const sides = ['Top', 'Right', 'Bottom', 'Left'].filter(side => px(s[`border${side}Width`]) > 0 && s[`border${side}Style`] !== 'none' && alpha(s[`border${side}Color`]) > 0).length
    return sides >= 3 || ['TopLeft', 'TopRight', 'BottomRight', 'BottomLeft'].some(corner => px(s[`border${corner}Radius`].split(' ')[0]) > 0)
  }
  run('D9', () => {
    for (const card of cards) {
      const parent = card.parentElement
      if (!parent || !/(flex|grid)/.test(css(parent).display) || /(auto|scroll)/.test(css(card).overflowY) || !stands(card)) continue
      const deadOf = el => {
        const s = css(el)
        const kids = [...el.children].filter(kid => kid instanceof HTMLElement && shown(kid) && inFlow(kid))
        if (!kids.length || /(center|end|space)/.test(s.alignContent + s.justifyContent) && s.flexDirection?.startsWith('column')) return 0
        const r = el.getBoundingClientRect()
        const bottom = Math.max(...kids.map(kid => kid.getBoundingClientRect().bottom + px(css(kid).marginBottom)))
        const top = Math.min(...kids.map(kid => kid.getBoundingClientRect().top - px(css(kid).marginTop)))
        const above = top - r.top - px(s.borderTopWidth) - px(s.paddingTop)
        const below = r.bottom - px(s.borderBottomWidth) - px(s.paddingBottom) - bottom
        return above > 8 && Math.abs(above - below) < 8 ? 0 : below // content centred on purpose: no dead gap below it
      }
      const dead = deadOf(card)
      if (dead <= cfg.deadGap) continue
      const top = card.getBoundingClientRect().top
      const tight = [...parent.children].some(kid => kid !== card && cards.includes(kid) && Math.abs(kid.getBoundingClientRect().top - top) < 4 && deadOf(kid) <= 4)
      if (tight) add('D9', card, `kart içeriğinin altında ${dead.toFixed(0)} px ölü boşluk (yanındaki kart içerik yüksekliğinde)`, { prop: 'align-self', value: Math.round(dead), expected: '≤ 24' })
    }
  })

  run('D10', () => {
    if (!cfg.layer) return
    for (const el of all) {
      const s = css(el)
      if (!/(auto|scroll|hidden|clip)/.test(s.overflowX) || el.scrollWidth <= el.clientWidth + tol) continue
      if (s.textOverflow === 'ellipsis' || el.matches('input, textarea, select')) continue
      if (/(hidden|clip)/.test(s.overflowX) && ![...el.children].some(kid => shown(kid) && kid.getBoundingClientRect().right > el.getBoundingClientRect().right + tol)) continue
      add('D10', el, `${/(auto|scroll)/.test(s.overflowX) ? 'yana kayıyor' : 'yanda kesiliyor'}: içerik ${el.scrollWidth} px, kutu ${el.clientWidth} px`, { prop: 'width', value: el.scrollWidth, expected: el.clientWidth })
    }
  })

  run('D11', () => {
    if (!phone) return
    for (const el of all.filter(node => node.matches('button, a[href], [role="button"], [role="tab"], [role="option"], [role="checkbox"], [role="switch"], summary, select, input:not([type="hidden"])'))) {
      if (el.closest('.rv-dock-layer') || el.closest('[inert]')) continue
      let target = el
      if (el.matches('input[type="checkbox"], input[type="radio"]')) target = el.closest('label') ?? el
      const box = target.getBoundingClientRect()
      // An invisible ::before / ::after laid over the control widens its hit area (phone-spacing.css "Touch targets").
      const r = { width: box.width, height: box.height }
      for (const pseudo of ['::before', '::after']) {
        const p = getComputedStyle(target, pseudo)
        if (p.content === 'none' || p.position !== 'absolute' || p.pointerEvents === 'none') continue
        r.width = Math.max(r.width, px(p.width)); r.height = Math.max(r.height, px(p.height))
      }
      if (Math.min(r.width, r.height) < cfg.tap - 0.5 && !(el.matches('a') && el.closest('p'))) add('D11', el, `dokunma hedefi ${r.width.toFixed(0)}×${r.height.toFixed(0)} px < ${cfg.tap} px`, { prop: 'min-height', value: Math.round(Math.min(r.width, r.height)), expected: cfg.tap })
    }
  })

  run('D12', () => {
    const minor = new Set(cfg.minor)
    const units = new Set(cfg.units)
    const upper = c => c.toLocaleUpperCase('tr-TR')
    const lower = c => c.toLocaleLowerCase('tr-TR')
    for (const el of all.filter(node => node.matches(cfg.titled))) {
      if (el.closest(`td, .rv-topbar input, [contenteditable], ${cfg.userText}`)) continue // text the owner wrote (a reply template's name) is not a label
      if (el.matches('label') && el.querySelector('input[type="checkbox"], input[type="radio"]') && (el.innerText ?? '').length > 30) continue
      const text = (el.innerText ?? '').split('\n').map(line => line.trim()).filter(Boolean)[0] ?? ''
      const words = text.split(/\s+/).filter(Boolean)
      if (!words.length || words.length > 6 || /[.!?:]$/.test(text) && words.length > 3) continue
      const bad = []
      words.forEach((raw, index) => {
        const word = raw.replace(/^[("'«“‘[]+/, '')
        const first = word[0]
        if (!first || !/\p{L}/u.test(first)) return
        const bare = lower(word.replace(/[),.;:'"»”’\]]+$/, ''))
        if (index > 0 && (minor.has(bare) || /\d/.test(words[index - 1]))) return // a conjunction, or the counted word right after a number ("2 adet · 3 çeşit")
        if (/^(e-|n11|iOS|iPhone|iPad)/.test(word)) return
        // Technical identifiers are written as they are (a model id such as "claude-sonnet-4-5", a code with a digit), and
        // a unit in brackets is a unit, not a word ("Sticker Genişliği (mm)") (UX audit 6 Dec 2026, 06-ux §3.2).
        if (/\d/.test(word) || /^[a-z0-9]+(?:[-_.][a-z0-9]+)+$/.test(word)) return
        if (raw.startsWith('(') && (units.has(bare) || /^(mm|m|km|g|gr|ml|lt|desi)$/.test(bare))) return
        if (first !== upper(first) && first === lower(first)) bad.push(raw)
      })
      if (bad.length) add('D12', el, `"${short(text)}": küçük harfle başlayan ${bad.map(word => `"${word}"`).join(', ')}`, { value: bad.join(' '), expected: 'Title Case' })
    }
  })

  run('D8', () => {
    if (!cfg.layer || !cfg.trigger || phone) return
    const t = cfg.trigger
    if (!t.field) return
    for (const root of roots) {
      const r = root.getBoundingClientRect()
      if (r.width >= innerWidth - 4 || root.matches('[role="menu"], [role="dialog"], .rr-menu') || root.querySelector('[role="menu"], [role="menuitem"]')) continue
      const options = [...root.querySelectorAll('[role="option"], [role="menuitem"], [role="radio"], .rr-opt, li, button')].filter(shown)
      const s = css(root)
      const need = options.length ? Math.max(...options.map(maxContent)) + px(s.paddingLeft) + px(s.paddingRight) + px(s.borderLeftWidth) + px(s.borderRightWidth) : 0
      if (r.width < t.width - tol && need <= t.width + tol) add('D8', root, `açılır liste ${r.width.toFixed(0)} px, alanı ${t.width.toFixed(0)} px (aynı genişlikte olmalı)`, { prop: 'width', value: Math.round(r.width), expected: Math.round(t.width) })
      else if (r.width > t.width + tol && r.width > need + 2) add('D8', root, `açılır liste ${r.width.toFixed(0)} px, alanı ${t.width.toFixed(0)} px, en uzun seçenek ${need.toFixed(0)} px istiyor`, { prop: 'min-width', value: Math.round(r.width), expected: Math.round(Math.max(t.width, need)) })
      if (Math.abs(r.left - t.left) > tol && r.right < innerWidth - 8) add('D8', root, `açılır liste sol kenarı ${r.left.toFixed(0)} px, alanınki ${t.left.toFixed(0)} px`, { prop: 'left', value: Math.round(r.left), expected: Math.round(t.left) })
    }
  })

  run('D13', () => {
    if (!cfg.layer) return
    const vv = window.visualViewport
    const view = { width: vv ? vv.width : innerWidth, height: vv ? vv.height : innerHeight }
    const dock = document.querySelector('.rv-dock')
    const dockTop = phone && dock && getComputedStyle(dock).visibility !== 'hidden' && !dock.closest('[inert]') ? dock.getBoundingClientRect().top : innerHeight
    for (const root of roots) {
      let box = root
      const r0 = root.getBoundingClientRect()
      if (r0.width >= view.width - 2 && r0.height >= view.height - 2) box = [...root.querySelectorAll(':scope > *, :scope > * > *')].find(kid => shown(kid) && kid.getBoundingClientRect().height > 40) ?? root
      const r = box.getBoundingClientRect()
      if (r.left < -tol || r.right > view.width + tol) add('D13', box, `pencerenin yanından taşıyor (${r.left.toFixed(0)}..${r.right.toFixed(0)} / ${view.width.toFixed(0)})`, { value: Math.round(r.right) })
      // Page chrome (a plain absolute box in the document's flow, e.g. the top bar's running-jobs trigger) that the page
      // scrolled out of the window is not a misplaced layer: only fixed / sticky boxes and real layers (dialog, menu,
      // listbox, tooltip, popover) are judged when they sit completely above or below the window.
      let anchored = false
      for (let node = box; node && node !== document.documentElement; node = node.parentElement) {
        const position = getComputedStyle(node).position
        // Page chrome (top bar, dock, sidebar) is fixed too, but a bar the page slid out of the window (transform) is not a layer: only a real layer inside it counts.
        if (((position === 'fixed' || position === 'sticky') && !node.closest('.rv-topbar, .rv-dock, .rv-sidebar, .app-sidebar')) || node.matches(':popover-open, dialog[open], [role="dialog"], [role="alertdialog"], [role="menu"], [role="listbox"], [role="tooltip"], .rr-modal')) { anchored = true; break }
      }
      const scrolledAway = !anchored && (r.bottom <= tol || r.top >= view.height - tol)
      if (!scrolledAway && (r.top < -tol || r.bottom > view.height + tol)) add('D13', box, `pencerenin altından/üstünden taşıyor (${r.top.toFixed(0)}..${r.bottom.toFixed(0)} / ${view.height.toFixed(0)})`, { value: Math.round(r.bottom) })
      else if (!scrolledAway && r.bottom > dockTop + tol && r.top < dockTop) {
        const hit = document.elementFromPoint(Math.min(Math.max(r.left + r.width / 2, 1), innerWidth - 1), Math.min((r.bottom + dockTop) / 2 + 1, innerHeight - 1))
        if (hit && hit.closest('.rv-dock-layer')) add('D13', box, `alt çubuğun altında kalıyor (alt kenar ${r.bottom.toFixed(0)}, çubuk ${dockTop.toFixed(0)})`, { value: Math.round(r.bottom) })
      }
    }
  })

  return { findings, stats }
}
