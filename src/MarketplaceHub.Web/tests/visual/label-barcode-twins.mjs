// The label's two barcodes are twins wherever the label is drawn: the designer's paper (a block selected and not), the
// order's label window and the print. A contract of css-contracts.mjs (CI's ui-layout job) that measures both barcode svgs'
// rendered boxes.
//
//   npm run test:label-twins        # build + only this contract

/** The mocked label settings: one label a page, the given default format. */
export const labelSettings = format => [['GET /settings/shipping-label', { settings: { senderName: 'Ravencia', senderAddress: '', defaultFormat: format, showA4Button: true, showStickerButton: true, a4LabelsPerPage: 1, stickerWidthMm: 100, stickerHeightMm: 100, showCustomerPhone: true, sectionGapMm: 4 }, version: 1 }]]

/** Siparişler: opens the first order's label window and waits until it can print. */
export async function openLabelWindow(page) {
  await page.getByRole('button', { name: 'Etiket', exact: true }).first().click()
  await page.locator('.shipping-label-modal').getByRole('button', { name: 'Yazdır' }).waitFor()
  await page.waitForFunction(() => !document.querySelector('.shipping-label-modal .rr-primary')?.hasAttribute('disabled'))
  await page.locator('.shipping-label-print-surface').waitFor()
}

const mm = px => Math.round(px * 25.4 / 96 * 100) / 100

// Length along the bars and thickness across them, in px of the label, for each barcode of the first label drawn.
const measure = page => page.evaluate(() => {
  const sheet = document.querySelector('.lbl-sheet')
  const scale = sheet.getBoundingClientRect().width / sheet.offsetWidth
  return Array.from(sheet.querySelectorAll('.lbl-barcode svg')).map(svg => {
    const rect = svg.getBoundingClientRect(), turned = svg.closest('.lbl-block, .shipping-designer-block').style.transform.includes('rotate')
    return { turned, length: (turned ? rect.height : rect.width) / scale, bar: (turned ? rect.width : rect.height) / scale }
  })
})

export const labelTwinsContract = {
  id: 'label-barcode-twins',
  note: 'Kargo etiketinin iki barkodu her yerde aynı uzunlukta ve aynı kalınlıkta: tasarımcı (seçili ve seçisiz), sipariş etiketi penceresi, baskı',
  states: [
    { name: 'designer', path: '/settings?tab=designer', width: 1440, height: 1000, ready: '.ss-dz-canvas .shipping-designer-block', api: labelSettings('sticker') },
    { name: 'order', path: '/orders', width: 1440, height: 1000, ready: 'main .rr-orders tbody tr', api: labelSettings('sticker') },
  ],
  async measure(page, state) {
    const found = []
    const check = async where => {
      const list = await measure(page)
      if (list.length !== 2 || Math.abs(list[0].length - list[1].length) > 0.5 || Math.abs(list[0].bar - list[1].bar) > 0.5) found.push(`${where}: barkodlar eş değil (${list.map(item => `${item.turned ? 'yan' : 'üst'} ${mm(item.length)} x ${mm(item.bar)} mm`).join(' | ') || 'barkod yok'})`)
    }
    if (state.name === 'designer') {
      await check('tasarımcı, seçim yok')
      await page.locator('.ss-dz-canvas .shipping-designer-block').first().click()
      await page.locator('.ss-itabs').waitFor()
      await check('tasarımcı, üst blok seçili')
    } else {
      await openLabelWindow(page)
      await check('sipariş etiketi penceresi')
      await page.emulateMedia({ media: 'print' })
      await check('baskı')
    }
    return { found, data: null }
  },
  seeded: [
    { name: 'yan barkod daha ince çizilir', css: ':is(.lbl-block, .shipping-designer-block)[style*="rotate"] .lbl-barcode > svg { height: 20px !important; }', on: ['designer', 'order'], expect: /barkodlar eş değil/ },
  ],
}
