import { pickProducts } from './scenarios.mjs'
import { settle } from './settle.mjs'
import { sales } from './fixtures/sales.mjs'

// The screens the layout check measures (plan §3, page level: 1, 4, 5, 6, 9, 10). `ready` is what must be on screen
// before measuring; `expect` names the containers the rules must find (a selector that finds nothing is a finding, so
// a renamed class cannot switch a rule off silently; `desktop: true` when the phone layout has no such part: the
// filter buttons live in the filter sheet, the invoice list is cards); `equalRows` holds card rows of one height whose
// parts line up.
export const layoutWidths = [1440, 1085, 375]
/**
 * The list pages with a table: also measured at 1262 px (a laptop with the menu open), where their tables must fit without
 * scrolling sideways (K1), and at 1920 px, the rendered replacement of the former orders-table-width and returns-table-width vitest tests
 * (QA-009: those read the CSS text; this measures that the tables really fit a wide window with the menu pinned).
 */
export const tableWidths = [1920, 1440, 1262, 1085, 375]
/** 1231 px: a laptop window with the menu open, a 951 px content area. Siparişler and Faturalar tables fit it (13 Dec 2026: each scrolled 7-16 px sideways and cut a checkbox or the İşlemler button). Ürünler fitted it too until 16 Dec 2026: see productsTableCheck. */
export const fitWidth = 1231
export const layoutThemes = ['dark', 'light']
/**
 * Tablet widths (UX-001, 6 Dec 2026: pages slid sideways at 800-1084 px and no check measured there). Every screen that
 * is not phone-only is also measured at these, and their findings gate like every other width (since 14 Dec 2026: the 108
 * open findings were fixed or recorded in layout-baseline.json / layout-allow.mjs).
 */
export const tabletWidths = [1024, 800]

// A popover or window an act opened: on screen (its root carries the test id), then still. Measuring it while it was opening
// read it at 90 % size or before its content drew (the flaky K6 of products-tag-manage under four workers), and an expectation
// that only names the page behind it passes when it never opened at all.
const opened = async (page, testId) => {
  await page.getByTestId(testId).waitFor({ state: 'visible' })
  await settle(page)
  await page.waitForFunction(() => !document.getAnimations().some(animation => animation.playState === 'running' && Number.isFinite(animation.effect?.getComputedTiming().endTime ?? Infinity)))
}

const listPage = ({ name, path, table, strip = '.rr-metrics', widths, checks }) => ({
  name, path, widths, checks,
  ready: [`${strip} > *`, `${table} tbody tr`],
  expect: [
    { rule: 'K6', selector: '.rr-filters' },
    { rule: 'K6', selector: '.rr-fbtns', desktop: true },
    { rule: 'K9', selector: strip },
    { rule: 'K11', selector: table },
  ],
})

// At the 1231 px fit width (runs inside the page): the table wrapper does not scroll sideways (table <= wrapper), the first and last cells are whole inside it,
// an order cell's "Alıcı: name [tag]" is one line, the Faturalar buyer button keeps the cell padding on both sides, and a product row shows its model code whole without a label.
export function fitWidthCheck() {
  const out = []
  if (innerWidth !== 1231) return out
  const wrap = document.querySelector('.rr-tblwrap, .invoice-reference-table')
  if (!wrap) return ['tablo sarmalayıcısı bulunamadı']
  const table = wrap.querySelector('table') ?? wrap
  // Ürünler scrolls its table inside the wrapper below 1434 px since 16 Dec 2026 (productsTableCheck holds what it must keep there).
  if (!table.matches('.rr-ptbl') && (table.getBoundingClientRect().width > wrap.clientWidth + 0.5 || wrap.scrollWidth > wrap.clientWidth + 0.5)) out.push(`tablo sarmalayıcıya sığmıyor: tablo ${table.getBoundingClientRect().width.toFixed(1)} px, sarmalayıcı ${wrap.clientWidth} px, kaydırma ${wrap.scrollWidth} px`)
  const lines = [...document.querySelectorAll('.rr-ordercell small.rr-buyer-inline')].filter(el => el.getBoundingClientRect().height > 24)
  if (lines.length) out.push(`alıcı satırı tek satır değil (${lines.length} satır, ilki ${lines[0].getBoundingClientRect().height.toFixed(0)} px)`)
  for (const row of document.querySelectorAll('.invoice-reference-row')) {
    const cell = row.querySelector('.invoice-reference-buyer'); const button = cell?.querySelector('button')
    if (!cell || !button) continue
    const c = cell.getBoundingClientRect(); const b = button.getBoundingClientRect(); const style = getComputedStyle(cell)
    const left = b.left - c.left; const right = c.right - b.right
    if (left < parseFloat(style.paddingLeft) - 0.5 || right < parseFloat(style.paddingRight) - 1.5) out.push(`alıcı düğmesi hücre boşluğunu aşıyor: sol ${left.toFixed(1)} px, sağ ${right.toFixed(1)} px (boşluk ${style.paddingLeft})`)
    break
  }
  // Sample names of 13, 17 and 22 characters in the first order row (restored afterwards): 13 and 17 show whole (90% of real names are up to 17), 22 stays on one line.
  const name = document.querySelector('.rr-ordercell small.rr-buyer-inline > .rr-buyer-name')
  if (name) {
    const original = name.textContent
    for (const [text, whole] of [['Zeynep Kaya Yılm'.slice(0, 13), true], ['Mehmet Ali Yıldırım'.slice(0, 17), true], ['Muhammed Emin Karakaya'.slice(0, 22), false]]) {
      name.textContent = text
      const line = name.parentElement
      if (line.getBoundingClientRect().height > 24) out.push(`${text.length} karakterlik alıcı adı tek satır değil (${line.getBoundingClientRect().height.toFixed(0)} px)`)
      if (whole && name.scrollWidth > name.clientWidth + 0.5) out.push(`${text.length} karakterlik alıcı adı kısalıyor: ${name.clientWidth} px alanda ${name.scrollWidth} px gerekli`)
      const tag = line.querySelector('.rr-buyer-tag')
      if (tag && tag.getBoundingClientRect().right > line.getBoundingClientRect().right + 0.5) out.push(`${text.length} karakterlik adta etiket hücreden taşıyor`)
    }
    name.textContent = original
  }
  const strong = document.querySelector('.invoice-reference-row > .invoice-reference-buyer > strong')
  if (strong) {
    const original = strong.textContent
    strong.textContent = 'Muhammed Emin Karakaya Yıldız'
    if (strong.getBoundingClientRect().height > 24) out.push(`Faturalar alıcı adı uzun adta tek satır değil (${strong.getBoundingClientRect().height.toFixed(0)} px)`)
    strong.textContent = original
  }
  for (const small of document.querySelectorAll('.rr-prodcell small')) {
    const code = small.querySelector('b')
    if (/Model Kodu:/.test(small.textContent)) out.push('ürün hücresinde "Model Kodu:" etiketi var')
    if (code && (code.scrollWidth > code.clientWidth + 1 || code.getBoundingClientRect().right > small.getBoundingClientRect().right + 1)) out.push(`model kodu kesiliyor: ${code.textContent}`)
  }
  return out
}

// Ürünler (owner, 16 Dec 2026: "Ürünler sayfasını cok daraltmayalım sağ sola kaymasına izin verelim"). In the table layout (above 1024 px) a price range is one
// line at 13 px and its quick-edit button lies inside its cell, a five-digit range's text too (sampled in the first range, restored afterwards); the table fits
// its wrapper from a 1434 px window up; below that it may scroll sideways inside its own wrapper only (never the page or its content box), by no more than its columns
// need. Every column keeps its minimum width, nothing stands past a cell's padding, and what a cell or a heading centres has the same gap on its left and right (owner,
// 16 Dec 2026: "sağ gap ile sol gap aynı değil, eşitle": the İşlemler button touched the right edge), "12 seçenek / 120 varyant" too. In the card layouts a range
// may break at its dash but is never cut. (Runs inside the page: no outer references.)
export function productsTableCheck() {
  const out = []
  const table = document.querySelector('table.rr-ptbl')
  const wrap = table?.closest('.rr-tblwrap')
  if (!table || !wrap) return ['ürün tablosu bulunamadı']
  const ranges = [...table.querySelectorAll('td[data-l="Fiyat"] .rr-qbtn > b.rr-price-range')]
  if (!ranges.length) return ['fiyat aralığı olan satır yok (örnek veri değişti)']
  const lines = el => { const range = document.createRange(); range.selectNodeContents(el); return new Set([...range.getClientRects()].map(rect => Math.round(rect.top))).size }
  const textBox = el => { const range = document.createRange(); range.selectNodeContents(el); return range.getBoundingClientRect() }
  const outside = (inner, outer) => Math.max(outer.left - inner.left, inner.right - outer.right, 0)
  const tableLayout = getComputedStyle(table).display === 'table'
  const measure = label => {
    for (const b of ranges) {
      const cell = b.closest('td').getBoundingClientRect()
      if (outside(textBox(b), cell) > 0.5) out.push(`${label}: fiyat aralığı hücresinden ${outside(textBox(b), cell).toFixed(1)} px taşıyor`)
      if (!tableLayout) continue
      if (getComputedStyle(b).fontSize !== '13px') out.push(`${label}: fiyat aralığı ${getComputedStyle(b).fontSize} (13px olmalı)`)
      if (lines(b) !== 1) out.push(`${label}: fiyat aralığı ${lines(b)} satır (tek satır olmalı)`)
    }
  }
  measure('fiyat aralığı')
  if (tableLayout) {
    const button = ranges[0].closest('.rr-qbtn')
    if (outside(button.getBoundingClientRect(), button.closest('td').getBoundingClientRect()) > 0.5) out.push('fiyat aralığının hızlı düzenleme düğmesi hücresinden taşıyor')
    if (button.getBoundingClientRect().height < 29) out.push(`fiyat düğmesi ${button.getBoundingClientRect().height.toFixed(1)} px yüksek (en az 29,5)`)
    const original = ranges[0].textContent
    ranges[0].textContent = '₺12.499,90 – ₺12.599,90'
    measure('beş haneli örnek')
    ranges[0].textContent = original
    const widths = [...table.querySelectorAll(':scope > thead > tr > th')].map(th => th.getBoundingClientRect().width)
    // Each column at the table's minimum: its content plus 12 px on both sides and its line.
    const floors = [243, 95, 186.4, 106, 184, 129, 115]
    widths.forEach((width, index) => { if (width < floors[index] - 0.6) out.push(`${index + 1}. sütun ${width.toFixed(1)} px: en az ${floors[index]} px olmalı`) })
    // The gaps of every cell: what is drawn in it (text, buttons, pictures, marks; what an ancestor clips does not count) against the cell's box less its line.
    const gaps = cell => {
      let left = Infinity; let right = -Infinity
      const add = (rect, el) => {
        let [from, to] = [rect.left, rect.right]
        if (!rect.width || !rect.height) return
        for (let box = el; box && box !== cell; box = box.parentElement) if (getComputedStyle(box).overflowX !== 'visible') { const clip = box.getBoundingClientRect(); from = Math.max(from, clip.left); to = Math.min(to, clip.right) }
        if (to > from) { left = Math.min(left, from); right = Math.max(right, to) }
      }
      const walk = node => {
        for (const child of node.childNodes) {
          if (child.nodeType === 3 && child.textContent.trim()) { const range = document.createRange(); range.selectNodeContents(child); for (const rect of range.getClientRects()) add(rect, node) }
          if (child.nodeType !== 1 || child.matches('.rr-tip, .rr-menu, .sr-only') || getComputedStyle(child).display === 'none') continue
          if (child.matches('.rr-trigger, .rr-pm, img, svg, input')) add(child.getBoundingClientRect(), child)
          walk(child)
        }
      }
      walk(cell)
      const box = cell.getBoundingClientRect()
      return [left - box.left, box.right - parseFloat(getComputedStyle(cell).borderRightWidth) - right]
    }
    const counts = table.querySelectorAll(':scope > tbody > tr:first-child .rr-varcell > :is(b, small)')
    const counted = [...counts].map(el => el.textContent)
    counts.forEach((el, index) => { el.textContent = ['12 seçenek', '120 varyant'][index] })
    const padding = parseFloat(getComputedStyle(table.querySelector(':scope > tbody > tr > td')).paddingLeft)
    const bad = new Map()
    for (const row of table.querySelectorAll(':scope > thead > tr, :scope > tbody > tr')) [...row.cells].forEach((cell, index) => {
      const [left, right] = gaps(cell)
      if (!Number.isFinite(left)) return
      const apart = index === 0 ? 0 : Math.abs(left - right); const past = padding - Math.min(left, right)
      const key = `${index + 1}. sütun ${cell.tagName === 'TH' ? 'başlığı' : 'hücresi'}`
      if ((apart > 1 || past > 0.6) && Math.max(apart, past) > (bad.get(key)?.size ?? 0)) bad.set(key, { size: Math.max(apart, past), text: `${key}: sol boşluk ${left.toFixed(1)} px, sağ boşluk ${right.toFixed(1)} px (eşit ve en az ${padding} px olmalı)` })
    })
    out.push(...[...bad.values()].map(item => item.text))
    counts.forEach((el, index) => { el.textContent = counted[index] })
    const scroll = wrap.scrollWidth - wrap.clientWidth
    if (innerWidth >= 1440 && scroll > 0.5) out.push(`ürün tablosu ${innerWidth} px'te sarmalayıcısına sığmıyor (${scroll} px kayıyor)`)
    const most = { 1100: 242, 1231: 111, 1262: 80, 1280: 64, 1300: 51 }[innerWidth]
    if (scroll > most) out.push(`ürün tablosu ${innerWidth} px'te ${scroll} px kayıyor (sütunların gereği ${most} px)`)
    if (scroll > 0.5 && !/(auto|scroll)/.test(getComputedStyle(wrap).overflowX)) out.push('ürün tablosu taşıyor ama sarmalayıcısı kaydırmıyor')
    wrap.scrollLeft = wrap.scrollWidth
    const content = document.querySelector('.app-shell main section.content')
    if (document.documentElement.scrollWidth > innerWidth + 0.5 || (content && content.scrollWidth > content.clientWidth + 0.5)) out.push('ürün tablosu kayarken sayfa da yana kayıyor')
    // İşlemler stays at the right edge while the table is wider than its box (owner's 1300 px window: its button was cut in half at rest): its header and
    // button are whole and uncovered at rest and at the scroll's end, its cell is opaque, and at the end no other column is left under it.
    const row = table.querySelector(':scope > tbody > tr'); const act = row.cells[6]
    for (const [name, left] of [['başta', 0], ['sona kaydırılınca', wrap.scrollWidth]]) {
      wrap.scrollLeft = left
      for (const [what, el] of [['İşlemler başlığı', table.tHead.rows[0].cells[6].querySelector('.rr-hf')], ['İşlemler düğmesi', act.querySelector('.rr-trigger')]]) {
        const cut = el ? outside(el.getBoundingClientRect(), wrap.getBoundingClientRect()) : 0
        if (cut > 0.5) out.push(`${name} ${what} sarmalayıcının dışında kalıyor (${cut.toFixed(1)} px)`)
      }
    }
    // Nothing of the sliding columns is drawn over it (a heading's filter button carries its own z-index): sampled across the column, at every scroll step.
    if (scroll > 1) {
      const steps = [0, 12, 24, 36, 48, scroll].filter(left => left <= scroll)
      for (const cell of [table.tHead.rows[0].cells[6], act]) {
        cell.scrollIntoView({ block: 'center' })
        const over = steps.flatMap(left => { wrap.scrollLeft = left; const box = cell.getBoundingClientRect(); return [2, 8, 14, 22].filter(x => !cell.contains(document.elementFromPoint(box.left + x, box.top + box.height / 2))).map(x => `${left}/${x}`) })
        if (over.length) out.push(`kayan sütunun öğesi İşlemler ${cell.tagName === 'TH' ? 'başlığının' : 'hücresinin'} üstüne çiziliyor (kaydırma/soldan px: ${over.join(', ')})`)
      }
    }
    const style = getComputedStyle(act); const under = row.cells[5].getBoundingClientRect().right - act.getBoundingClientRect().left
    if (under > 0.6) out.push(`sona kaydırılınca Durum sütunu İşlemler sütununun ${under.toFixed(1)} px altında kalıyor`)
    if ((scroll > 1) !== (style.position === 'sticky')) out.push(`İşlemler sütunu ${scroll > 1 ? 'tablo taşarken sağda sabit değil' : 'tablo sığarken sabitlenmiş'} (position ${style.position})`)
    if (scroll > 1 && /rgba?\([^)]*, 0(\.\d+)?\)|transparent|\/ 0?\.\d+\)/.test(style.backgroundColor)) out.push(`sabit İşlemler hücresi saydam: altından kayan sütun görünür (${style.backgroundColor})`)
    wrap.scrollLeft = 0
  }
  return out
}

// Entegrasyon Durumu on a phone (İşlem Takibi › API Sağlık): every connection is a card of equal columns. Inside a card the cells of one grid
// row are one height (±1), each value is one line with its dot at its column's left edge, nothing is cut or leaves its cell.
// (Runs inside the page: no outer references.)
export function integrationCardsCheck() {
  const out = []
  const cards = [...document.querySelectorAll('.api-health-rr .rr-mxt tbody tr')].filter(tr => getComputedStyle(tr).display === 'grid')
  if (!cards.length) return ['bağlantı kartı bulunamadı']
  for (const [index, card] of cards.entries()) {
    const cells = [...card.children].filter(td => td.matches('td[data-l]') && td.getBoundingClientRect().height > 0 && td.childElementCount)
    const rows = new Map()
    for (const td of cells) { const r = td.getBoundingClientRect(); const key = Math.round(r.top / 4); rows.set(key, [...(rows.get(key) ?? []), td]) }
    for (const row of rows.values()) {
      const heights = row.map(td => td.getBoundingClientRect().height)
      if (Math.max(...heights) - Math.min(...heights) > 1) out.push(`kart ${index + 1}: aynı satırdaki hücre yükseklikleri eşit değil (${row.map(td => td.dataset.l + ' ' + td.getBoundingClientRect().height.toFixed(0)).join(', ')})`)
    }
    for (const td of cells) {
      const box = td.getBoundingClientRect()
      for (const value of td.querySelectorAll(':scope > .rr-mx, :scope > .psm-chip')) {
        const r = value.getBoundingClientRect()
        if (r.height > 24) out.push(`kart ${index + 1} ${td.dataset.l}: değer tek satır değil (${r.height.toFixed(0)} px)`)
        // Cut: the value clips (overflow not visible) and its content is wider than it. Out of its cell: the value, or what
        // it draws past its own edge (its open marker), passes the cell's right edge. A value whose marker reaches a few px past
        // the value but stays inside the cell is neither (it read as 26 findings on 6 Dec 2026 while nothing was cut).
        const clips = getComputedStyle(value).overflowX !== 'visible'
        if (r.right > box.right + 1 || r.left + value.scrollWidth > box.right + 1 || (clips && value.scrollWidth > value.clientWidth + 1)) out.push(`kart ${index + 1} ${td.dataset.l}: değer hücreden taşıyor ya da kesiliyor`)
        const dot = value.querySelector(':scope > i')
        if (dot && value.matches('.rr-mx') && getComputedStyle(dot).display !== 'none' && Math.abs(dot.getBoundingClientRect().left - box.left) > 1.5) out.push(`kart ${index + 1} ${td.dataset.l}: nokta sütunun sol kenarında değil`)
      }
    }
  }
  if (document.documentElement.scrollWidth > innerWidth + 1) out.push('sayfa yatay kayıyor')
  return out
}

// Hakediş > Geçmiş Ödemeler on a phone: the rows of one day are one height, a state chip sits in the amount column (never under the
// logo), the amount is never cut, and a chip that only repeats the day's heading is not drawn. (Runs inside the page.)
export function payoutRowsCheck() {
  const out = []
  const lists = [...document.querySelectorAll('.reports-payout-rows')]
  if (!lists.length) return ['ödeme satırı bulunamadı']
  for (const [index, list] of lists.entries()) {
    const rows = [...list.querySelectorAll('.reports-payout-row')]
    const heights = rows.map(row => row.getBoundingClientRect().height)
    if (Math.max(...heights) - Math.min(...heights) > 1) out.push(`gün ${index + 1}: satır yükseklikleri eşit değil (${heights.map(h => h.toFixed(0)).join(', ')})`)
    for (const row of rows) {
      const logo = row.querySelector('.platform-square-mark')?.getBoundingClientRect()
      const amount = row.querySelector('.reports-payout-amount')
      for (const chip of row.querySelectorAll('.reports-payout-state .reports-payout-chip')) {
        const r = chip.getBoundingClientRect()
        if (logo && r.left < logo.right) out.push(`gün ${index + 1}: durum çipi logonun altına düştü`)
        if (amount && r.right > amount.getBoundingClientRect().right + 1) out.push(`gün ${index + 1}: durum çipi tutar sütunundan taşıyor`)
        const header = list.closest('.reports-payout-day')?.querySelector('header .reports-payout-chip:not(.is-next)')
        if (header && header.textContent.trim() === chip.textContent.trim()) out.push(`gün ${index + 1}: gün başlığındaki durum satırda tekrarlandı (${chip.textContent.trim()})`)
      }
      if (amount && amount.scrollWidth > amount.clientWidth + 1) out.push(`gün ${index + 1}: tutar kesiliyor`)
    }
  }
  return out
}

export const layoutScenarios = [
  listPage({ name: 'orders', path: '/orders', table: 'table.rr-tbl', widths: [...tableWidths, fitWidth], checks: [{ rule: 'K1', run: fitWidthCheck }] }),
  listPage({ name: 'returns', path: '/returns', table: 'table.rr-tbl', widths: tableWidths }),
  ...[['invoices', '/invoices', [...tableWidths, fitWidth]], ['invoices-cancelled', '/invoices?tab=CANCELLED', [1440, 1262]]].map(([name, path, widths]) => ({
    name, path, widths,
    checks: [{ rule: 'K1', run: fitWidthCheck }],
    ready: ['.invoice-reference-metrics > *', '.invoice-reference-row'],
    expect: [
      { rule: 'K6', selector: '.rr-filters' },
      { rule: 'K9', selector: '.invoice-reference-metrics' },
      { rule: 'K11', selector: '.invoice-reference-head', desktop: true },
    ],
  })),
  listPage({ name: 'products', path: '/products', table: 'table.rr-ptbl', widths: [...layoutWidths, 1100, fitWidth, 1262, 1280, 1300], checks: [{ rule: 'K1', run: fitWidthCheck }, { rule: 'K1', run: productsTableCheck }] }),
  // Ürün etiketleri: a row's Etiket Ata popover (ticked and plain tags, its footer), the Etiket filter open
  // with a tag picked (the list cut to the tagged rows, the "Bu Etikete Sahip Tüm Ürünleri Seç" link on the count line) and
  // Etiketleri Yönet.
  {
    name: 'products-tag-assign', path: '/products',
    ready: ['table.rr-ptbl tbody tr .ptag-trigger'],
    act: async page => { await page.locator('table.rr-ptbl tbody tr .ptag-trigger').first().click(); await opened(page, 'ptag-pop'); await page.locator('.ptag-pop .ptag-opt').first().waitFor() },
    expect: [{ rule: 'K11', selector: 'table.rr-ptbl' }, { rule: 'K6', selector: '[data-testid="ptag-pop"] .ptag-foot' }, { rule: 'K6', selector: '[data-testid="ptag-pop"] .ptag-opt' }],
  },
  {
    name: 'products-tag-filter', path: '/products?tags=tag-penye',
    ready: ['table.rr-ptbl tbody tr', '.ptag-selall'],
    act: async page => {
      if (await page.locator('.rr-ftoggle').isVisible()) await page.locator('.rr-ftoggle').click()
      await page.locator('.ptag-fld .rr-trigger').click()
      await page.locator('.ptag-fpop .ptag-opt').first().waitFor()
    },
    expect: [{ rule: 'K6', selector: '.rr-filters' }, { rule: 'K6', selector: '.rr-fbtns', desktop: true }],
  },
  {
    name: 'products-tag-manage', path: '/products',
    ready: ['table.rr-ptbl tbody tr'],
    act: async page => {
      if (await page.locator('.rr-ftoggle').isVisible()) await page.locator('.rr-ftoggle').click()
      await page.locator('.ptag-fld .rr-trigger').click()
      await page.locator('.ptag-fpop .ptag-foot .rr-btn').click()
      await opened(page, 'ptag-manage')
      await page.locator('.ptag-manage .ptag-mlist > li').first().waitFor()
    },
    // The window's own parts (a window that did not open fails here): the new-tag line, and on a desktop each tag's line.
    expect: [{ rule: 'K6', selector: '[data-testid="ptag-manage"] .ptag-new' }, { rule: 'K6', selector: '[data-testid="ptag-manage"] .ptag-mlist > li', desktop: true }],
  },
  // Ürünler with two cards picked: the selection bar with its group buttons (a wide, a medium and the phone's dock bar).
  { ...listPage({ name: 'products-selection', path: '/products', table: 'table.rr-ptbl', widths: [1920, 1440, 1262, 1085, 375] }), act: pickProducts },
  // The bar's Etiket group: its button opens the tag list on a wide bar; on a medium bar and the phone sheet it is the Etiketler item.
  {
    name: 'products-selection-tags', path: '/products', widths: [1920, 1440, 1262, 1085, 375],
    ready: ['table.rr-ptbl tbody tr'],
    act: async page => {
      await pickProducts(page)
      const own = page.locator('main .rr-pbulk .pbulk-anchor:not(.pbulk-medium, .pbulk-narrow) > .pbulk-trigger', { hasText: 'Etiket' })
      const wide = (page.viewportSize()?.width ?? 1280) > 760 && await own.isVisible()
      // DOM clicks: on a narrow tablet bar the buttons' line sits under the screen's edge, where a pointer click lands on nothing.
      if (wide) await own.evaluate(button => button.click())
      else {
        // A medium bar keeps the item in its second Diğer, a narrow one (a tablet beside the sidebar) in its one İşlemler button.
        const medium = page.locator('main .rr-pbulk .pbulk-medium > .pbulk-trigger')
        const menu = (page.viewportSize()?.width ?? 1280) <= 760 ? page.locator('.rv-taskbar-actions button', { hasText: 'İşlemler' }) : (await medium.isVisible()) ? medium : page.locator('main .rr-pbulk .pbulk-narrow > .pbulk-trigger')
        await menu.evaluate(button => button.click())
        const item = page.locator('[role="menuitem"][data-action="tags.edit"]')
        await item.waitFor({ state: 'attached' })
        await item.evaluate(button => button.click())
      }
      await opened(page, 'ptag-pop')
      await page.locator('.pbulk-panel .ptag-opt').first().waitFor()
    },
    // Desktop: the list's parts are measured. Phone: the sheet is drawn on the page body, outside what the rules measure, so the
    // act's own wait is the check there (a sheet without the tag list fails the scenario as K13).
    expect: [{ rule: 'K6', selector: '.pbulk-panel [data-testid="ptag-pop"] .ptag-foot', desktop: true }, { rule: 'K6', selector: '.pbulk-panel [data-testid="ptag-pop"] .ptag-opt', desktop: true }],
  },
  {
    name: 'jobs', path: '/jobs',
    ready: ['.jobs-reference-table tbody tr'],
    expect: [
      { rule: 'K6', selector: '.rv-tabs' },
      { rule: 'K6', selector: '.jobs-category-segment' },
      { rule: 'K6', selector: '.rr-filters' },
      { rule: 'K11', selector: 'table.jobs-reference-table' },
    ],
  },
  {
    name: 'jobs-api-health-phone', path: '/jobs?sekme=api-saglik', widths: [375],
    ready: ['.api-health-rr .rr-mxt tbody tr'],
    expect: [],
    checks: [{ rule: 'K11', run: integrationCardsCheck }],
  },
  // İşlem Takibi › Sorunlar (stage 4): the tabs and filters on one line where they fit, rows aligned, phone cards with nothing cut.
  {
    name: 'jobs-problems', path: '/jobs?sekme=sorunlar',
    ready: ['.pb-page .md-tbl tbody tr'],
    expect: [
      { rule: 'K6', selector: '.pb-page .md-tabs' },
      { rule: 'K6', selector: '.pb-page .md-filters' },
      { rule: 'K11', selector: '.pb-page .md-tbl' },
    ],
  },
  {
    name: 'jobs-comparison', path: '/jobs?sekme=pazaryeri-karsilastirma',
    ready: ['.mpc-runs > .mpc-card'],
    expect: [
      { rule: 'K6', selector: '.rv-tabs' },
      { rule: 'K6', selector: '.mpc-card-foot' },
      { rule: 'K9', selector: '.mpc-runs' },
    ],
    equalRows: [{ container: '.mpc-runs', align: ['.mpc-card-figures', '.mpc-card-foot'], heightTol: 2 }],
    // The heading's action sits on the title's row, at the right, as wide as its content (not a full-width bar under the title), at every width.
    sameRow: [{ first: '.jobs-reference-heading h1', second: '.jobs-reference-heading-actions button', maxWidth: 260 }],
  },
  {
    name: 'reports-payouts-past', path: '/reports?view=payouts', widths: [375],
    ready: ['.reports-kpis > *', '.reports-payout-row'],
    act: async page => { await page.getByRole('tab', { name: 'Geçmiş Ödemeler' }).click(); await page.locator('.reports-payout-row').first().waitFor() },
    expect: [],
    checksOnly: true, // the page's other findings belong to the reports-payouts scenario
    checks: [{ rule: 'K11', run: payoutRowsCheck }],
  },
  {
    name: 'reports-payouts', path: '/reports?view=payouts',
    ready: ['.reports-kpis > *', '.reports-payout-row'],
    expect: [{ rule: 'K9', selector: '.reports-kpis' }],
    // Payout days: every marketplace row of a day list is one height (owner, 3 Dec 2026), the amounts are never cut.
    equalRows: [{ container: '.reports-payout-rows', align: [], heightTol: 1 }],
  },
]

// Siparişler shows every product of an order in its row at every width (owner, 16 Dec 2026: the phone card showed three and
// "N Ürün Daha"). The first order of the list gets 12 products and the second 5, in the fixture's own line shape.
const orderList = sales.find(([matcher]) => matcher === 'GET /orders')[1]
const manyLines = (order, count) => ({ ...order, lineCount: count, productQuantity: count, lines: Array.from({ length: count }, (_, index) => ({ ...order.lines[index % order.lines.length], id: `${order.id}-many-${index + 1}`, title: `${index + 1}. Ürün · ${order.lines[index % order.lines.length].title}` })) })
export const manyLineOrders = ['GET /orders', context => { const page = orderList(context); return { ...page, items: page.items.map((order, index) => index === 0 && order.lines?.length ? manyLines(order, 12) : index === 1 && order.lines?.length ? manyLines(order, 5) : order) } }]
/** Runs inside the page: the first row draws its 12 products (the second its 5) whole, in order, with equal thumbnails, no inner scroll and no "more" control. */
export function manyLinesCheck() {
  const out = []
  const rows = [...document.querySelectorAll('main .rr-orders table.rr-tbl tbody tr')]
  for (const [index, count] of [[0, 12], [1, 5]]) {
    const row = rows[index]
    if (!row) { out.push(`${index + 1}. sipariş satırı yok`); continue }
    const name = `${index + 1}. sipariş (${count} ürün)`
    const cell = row.querySelector('td[data-l="Bilgiler"]'), list = cell?.querySelector('.rr-plines')
    const lines = [...(list?.querySelectorAll(':scope > .rr-pline') ?? [])]
    if (lines.length !== count) out.push(`${name}: ${lines.length} ürün çiziliyor`)
    if (row.querySelector('.rr-more-lines') || /Ürün Daha|Daha Az Göster/.test(row.textContent)) out.push(`${name}: "N Ürün Daha" düğmesi duruyor`)
    const order = lines.map(line => Number.parseInt(line.querySelector('b')?.textContent ?? '', 10))
    if (order.some((value, at) => value !== at + 1)) out.push(`${name}: ürünler geldiği sırada değil (${order.join(',')})`)
    if (!cell || !list) continue
    const box = cell.getBoundingClientRect()
    for (const holder of [cell, list]) { const style = getComputedStyle(holder); if (holder.scrollHeight > holder.clientHeight + 1 || /auto|scroll|hidden|clip/.test(style.overflowY) || style.maxHeight !== 'none') out.push(`${name}: ${holder === cell ? 'hücre' : 'ürün listesi'} ürünleri kesiyor ya da kendi içinde kayıyor (içerik ${holder.scrollHeight} px, kutu ${holder.clientHeight} px, overflow-y ${style.overflowY}, max-height ${style.maxHeight})`) }
    const thumbs = lines.map(line => line.firstElementChild?.getBoundingClientRect()).filter(Boolean)
    lines.forEach((line, at) => {
      const rect = line.getBoundingClientRect()
      if (rect.height < 1 || rect.top < box.top - 0.5 || rect.bottom > box.bottom + 0.5 || rect.left < box.left - 0.5 || rect.right > box.right + 0.5) out.push(`${name}: ${at + 1}. ürün hücresinin dışında ya da görünmüyor`)
      if (at && rect.top < lines[at - 1].getBoundingClientRect().bottom - 0.5) out.push(`${name}: ${at + 1}. ürün bir öncekinin üstüne biniyor`)
    })
    if (thumbs.some(thumb => Math.abs(thumb.width - thumbs[0].width) > 0.5 || Math.abs(thumb.height - thumbs[0].height) > 0.5 || thumb.width < 1)) out.push(`${name}: ürün görselleri aynı boyda değil (${[...new Set(thumbs.map(thumb => `${thumb.width.toFixed(0)}x${thumb.height.toFixed(0)}`))].join(', ')})`)
    // The table (above 1024 px): the price column has one price per product.
    if (innerWidth > 1024) {
      const prices = row.querySelectorAll('.rr-prices > .rr-pr').length
      if (prices !== count) out.push(`${name}: Birim Fiyat sütununda ${prices} fiyat`)
    }
  }
  return out
}
layoutScenarios.push(
  { ...listPage({ name: 'orders-many-lines', path: '/orders', table: 'table.rr-tbl', widths: [1440, 1024, 375], checks: [{ rule: 'K2', run: manyLinesCheck }] }), api: [manyLineOrders] },
  // Genel Bakış on a phone with an operation card's store breakdown open from the mark beside its name (16 Dec 2026).
  { name: 'dashboard-breakdown-open', path: '/dashboard', widths: [375], ready: ['.rr-opgrid .rr-op-q'], expect: [], act: async page => { await page.locator('.rr-opgrid .rr-op-q').first().tap(); await page.locator('.rr-opcard.rr-bd-open > .rr-tip.rr-bd').waitFor({ state: 'visible' }); await settle(page) } },
)

// The pages UX-001 measured sliding sideways at tablet widths (6 Dec 2026), measured only there.
const tabletPage = (name, path) => ({ name, path, widths: tabletWidths, ready: ['.app-shell main section.content > *'], expect: [] })
layoutScenarios.push(
  tabletPage('dashboard', '/dashboard'),
  tabletPage('orders-unreadable', '/orders/unreadable'),
  tabletPage('reports-orders', '/reports?view=orders'),
  tabletPage('integrations', '/integrations'),
  tabletPage('mappings-brands', '/mappings/categories?view=brands'),
  tabletPage('promotions', '/promotions'),
)

export const scenarioNames = layoutScenarios.map(scenario => scenario.name)
