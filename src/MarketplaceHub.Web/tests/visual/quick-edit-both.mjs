// Toplu Düzenleme with the value "Satış ve Liste Fiyatı": every cell holds two price boxes (sale above list). The steps that
// reach its states (used by the style snapshot's prod-quick-both-* scenarios) and the measurement of what must hold: the pair
// stays inside its 88 px column and inside the cell's one rounded shape, both boxes are 36 px, every row has one height, a cell
// sits under its size heading, and neither the window nor the page scrolls sideways.
const modal = '.rr-modal.rr-qe-modal'

/** In the open window: picks the panel's "Satış ve Liste Fiyatı". */
export async function pickBothPrices(page) {
  await page.locator(`${modal} .rr-mx-pickfld .pm-trigger`).click()
  await page.locator('.pm-pop [role="option"]', { hasText: 'Panel Fiyatı' }).first().click()
  await page.locator(`${modal} .rr-cr-body .rr-mx-pair`).first().waitFor()
}

/** Opens the window from the first product row and picks the panel's "Satış ve Liste Fiyatı". */
export async function openBothPrices(page) {
  await page.locator('.rr-qbtn[title="Fiyatı hızlı düzenle"]').first().click()
  await page.locator(`${modal} .rr-cr-body .rr-cr-pair`).first().waitFor()
  await pickBothPrices(page)
}

const typeInto = async (page, input, text) => { await input.click(); await page.keyboard.press('Control+a'); await page.keyboard.type(text); await input.blur() }

/**
 * Two ticked cells, a changed sale price in one cell and a changed list price in another (each marks its own box only),
 * then İşlem "Yüzde Artır" with a percent that more than doubles the selected prices: the warning line is on screen.
 */
export async function bothPricesStates(page) {
  const pairs = page.locator(`${modal} .rr-cr-body .rr-cr-pair`)
  // The size label ticks its variant (on a phone the tick itself is not drawn).
  await pairs.nth(1).locator('.rr-cr-size > span').click(); await pairs.nth(2).locator('.rr-cr-size > span').click()
  await typeInto(page, pairs.nth(0).locator('input.rr-mx-in').nth(0), '2100,90')
  await typeInto(page, pairs.nth(3).locator('input.rr-mx-in').nth(1), '3450')
  await page.locator(`${modal} .rr-qe-applyrow .pm-trigger`).click()
  await page.locator('.pm-pop [role="option"]', { hasText: 'Yüzde Artır' }).first().click()
  await typeInto(page, page.locator(`${modal} .rr-qe-applyrow input.rr-in`).first(), '150')
  await page.locator(`${modal} .rv-draftbar-warn[role="alert"]`).first().waitFor()
}

/** Runs inside the page with the window open on "Satış ve Liste Fiyatı": the findings (empty when all holds) and the numbers. */
export function measureBothPrices() {
  const found = []
  const modal = document.querySelector('.rr-modal.rr-qe-modal')
  const phone = innerWidth <= 760
  const box = element => element.getBoundingClientRect()
  const round = value => Math.round(value * 100) / 100
  const cells = [...modal.querySelectorAll('.rr-cr-body .rr-cr-pair')]
  const heights = new Set(); const widths = new Set(); const rowHeights = []
  let worstOut = 0
  for (const cell of cells) {
    const shape = box(cell); const pair = cell.querySelector('.rr-mx-pair')
    if (!pair) { found.push('hücrede iki fiyat kutusu yok'); continue }
    const inputs = [...pair.querySelectorAll('.rr-mx-in, .rr-mx-follow')]
    if (inputs.length !== 2) found.push(`hücrede ${inputs.length} kutu var (2 olmalı)`)
    for (const part of [pair, ...inputs, cell.querySelector('.rr-cr-size'), cell.querySelector('.rr-cr-bc')].filter(Boolean)) {
      const r = box(part); const out = Math.max(shape.left - r.left, r.right - shape.right, shape.top - r.top, r.bottom - shape.bottom, 0)
      worstOut = Math.max(worstOut, out)
      if (out > 0.5) found.push(`${String(part.className).split(' ')[0]} hücre şeklinin dışına ${out.toFixed(1)} px taşıyor`)
    }
    for (const input of inputs) { heights.add(round(box(input).height)); widths.add(round(box(input).width)) }
    if (inputs.length === 2 && box(inputs[1]).top < box(inputs[0]).bottom - 0.5) found.push('iki kutu üst üste biniyor')
    for (const input of inputs) if (!phone && box(input).width > 88.5) found.push(`kutu ${box(input).width.toFixed(1)} px: 88 px sütunu aşıyor`)
  }
  for (const height of heights) if (Math.abs(height - 36) > 0.5) found.push(`kutu yüksekliği ${height} px (36 olmalı)`)
  // Every row one height; on a wide screen a cell's left edge is its size heading's left edge.
  for (const row of modal.querySelectorAll('.rr-cr-body .rr-cr-row')) {
    const inRow = [...row.querySelectorAll('.rr-cr-pair')].map(cell => round(box(cell).height))
    if (new Set(inRow).size > 1) found.push(`satırdaki hücreler eşit yükseklikte değil (${[...new Set(inRow)].join(', ')})`)
    rowHeights.push(round(box(row.querySelector('.rr-cr-sizes')).height))
  }
  let worstColumn = 0
  if (!phone) {
    const heads = [...modal.querySelectorAll('.rr-cr-hrow .rr-cr-hpair')].map(head => box(head).left)
    for (const row of modal.querySelectorAll('.rr-cr-body .rr-cr-row')) [...row.querySelector('.rr-cr-sizes').children].forEach((cell, index) => {
      const off = Math.abs(box(cell).left - (cell.classList.contains('rr-cr-pair') ? heads[index] : box(cell).left))
      worstColumn = Math.max(worstColumn, off)
      if (off > 0.5) found.push(`hücre beden başlığının altında değil (${off.toFixed(1)} px kayık)`)
    })
    if (new Set(rowHeights).size > 1) found.push(`renk satırları eşit yükseklikte değil (${[...new Set(rowHeights)].join(', ')})`)
  }
  const band = [...modal.querySelectorAll('.rr-cr-band')].map(item => item.textContent.trim()).join(' | ')
  if ((modal.textContent.match(/Satış ve Liste Fiyatı \(₺\)/g) ?? []).length !== 1) found.push(`başlık "Satış ve Liste Fiyatı (₺)" bir kez yazmıyor: ${band}`)
  const body = modal.querySelector('.rr-m-body'); const list = modal.querySelector('.rr-cr-list')
  const overflow = { modal: modal.scrollWidth - modal.clientWidth, body: body.scrollWidth - body.clientWidth, page: document.documentElement.scrollWidth - innerWidth, modalRight: round(box(modal).right - innerWidth) }
  if (overflow.modal > 0 || overflow.body > 0 || overflow.page > 0 || overflow.modalRight > 0.5) found.push(`yatay taşma: pencere ${overflow.modal}, gövde ${overflow.body}, sayfa ${overflow.page} px`)
  const changed = [...modal.querySelectorAll('.rr-cr-body .rr-mx-in')].filter(input => input.classList.contains('rr-mx-changed')).map(input => input.getAttribute('aria-label'))
  return { found: [...new Set(found)], data: { cells: cells.length, inputHeights: [...heights], inputWidths: [...widths], rowHeights: [...new Set(rowHeights)], worstOutsideShape: round(worstOut), worstColumnOffset: round(worstColumn), overflow, listScrolls: list.scrollWidth - list.clientWidth, band, changed } }
}
