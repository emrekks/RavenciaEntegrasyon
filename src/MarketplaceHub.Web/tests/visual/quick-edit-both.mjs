// Toplu Düzenleme on the panel price (two boxes a row: Satış, Liste): the steps that reach its states (used by the style snapshot's
// prod-quick-both-* scenarios and the layout stability check).
const modal = '.rr-modal.rr-qe-modal'

/** In the open window: picks the panel price (Satış and Liste). */
export async function pickBothPrices(page) {
  await page.locator(`${modal} .rr-mx-pickfld .pm-trigger`).click()
  await page.locator('.pm-pop [role="option"]', { hasText: 'Panel Fiyatı' }).first().click()
  await page.locator(`${modal} .rr-pc-row .rr-mx-pair`).first().waitFor()
}

/** Opens the window from the first product row (it opens on the panel price). */
export async function openBothPrices(page) {
  await page.locator('.rr-qbtn[title="Fiyatı hızlı düzenle"]').first().click()
  await page.locator(`${modal} .rr-pc-row`).first().waitFor()
}

const typeInto = async (page, input, text) => { await input.click(); await page.keyboard.press('Control+a'); await page.keyboard.type(text); await input.blur() }

/**
 * Two ticked rows, a changed sale price in one row and a changed list price in another (each marks its own box only),
 * then İşlem "Yüzde Artır" with a percent that more than doubles the selected prices: the warning line is on screen.
 */
export async function bothPricesStates(page) {
  const rows = page.locator(`${modal} .rr-pc-row`)
  await rows.nth(1).locator('.rr-pc-size').click(); await rows.nth(2).locator('.rr-pc-size').click()
  await typeInto(page, rows.nth(0).locator('input.rr-mx-in').nth(0), '2100,90')
  await typeInto(page, rows.nth(3).locator('input.rr-mx-in').nth(1), '3450')
  await page.locator(`${modal} .rr-qe-applyrow .pm-trigger`).click()
  await page.locator('.pm-pop [role="option"]', { hasText: 'Yüzde Artır' }).first().click()
  await typeInto(page, page.locator(`${modal} .rr-qe-applyrow input.rr-in`).first(), '150')
  await page.locator(`${modal} .rv-draftbar-warn[role="alert"]`).first().waitFor()
}
