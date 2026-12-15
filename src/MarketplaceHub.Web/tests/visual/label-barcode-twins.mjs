// The label's two barcodes are twins wherever the label is drawn: the designer's paper (a block selected and not), the
// order's label window and the print. Measures both barcode svgs' rendered boxes in Chromium; exit code 1 when any
// differs in length or bar height.
//
//   npx vite build && node tests/visual/label-barcode-twins.mjs [--dist dist]
import { resolve } from 'node:path'
import { chromium } from '@playwright/test'
import { chromiumExecutable } from './browser.mjs'
import { startStaticServer } from './server.mjs'
import { installApiMock } from './api-mock.mjs'

const argument = (name, fallback) => { const at = process.argv.indexOf(`--${name}`); return at > 0 ? process.argv[at + 1] : fallback }
const dist = resolve(import.meta.dirname, '../..', argument('dist', 'dist'))
const settings = { senderName: 'Ravencia', senderAddress: '', defaultFormat: 'sticker', showA4Button: true, showStickerButton: true, a4LabelsPerPage: 1, stickerWidthMm: 100, stickerHeightMm: 100, showCustomerPhone: true, sectionGapMm: 4 }
const mm = px => Math.round(px * 25.4 / 96 * 100) / 100

// Length along the bars and thickness across them, in mm of the label, for each barcode of the first label drawn.
const measure = page => page.evaluate(() => {
  const sheet = document.querySelector('.lbl-sheet')
  const scale = sheet.getBoundingClientRect().width / sheet.offsetWidth
  return Array.from(sheet.querySelectorAll('.lbl-barcode svg')).map(svg => {
    const rect = svg.getBoundingClientRect(), turned = svg.closest('.lbl-block, .shipping-designer-block').style.transform.includes('rotate')
    return { turned, length: (turned ? rect.height : rect.width) / scale, bar: (turned ? rect.width : rect.height) / scale }
  })
})

const server = await startStaticServer(dist)
const browser = await chromium.launch({ executablePath: await chromiumExecutable() })
const failures = []
const check = (where, list) => {
  const text = list.map(item => `${item.turned ? 'side' : 'top'} ${mm(item.length)} x ${mm(item.bar)} mm`).join(' | ')
  console.log(`${where}: ${text}`)
  if (list.length !== 2 || Math.abs(list[0].length - list[1].length) > 0.5 || Math.abs(list[0].bar - list[1].bar) > 0.5) failures.push(`${where}: ${text}`)
}
try {
  const page = await browser.newPage({ viewport: { width: 1440, height: 1000 } })
  await installApiMock(page, { overrides: [['GET /settings/shipping-label', { settings, version: 1 }]] })
  await page.goto(`${server.origin}/settings?tab=designer`)
  const blocks = page.locator('.ss-dz-canvas .shipping-designer-block')
  await blocks.first().waitFor()
  check('designer, nothing selected', await measure(page))
  await blocks.first().click()
  await page.locator('.ss-itabs').waitFor()
  check('designer, top block selected', await measure(page))
  await page.goto(`${server.origin}/orders`)
  const open = page.getByRole('button', { name: 'Etiket', exact: true }).first()
  await open.waitFor(); await open.click()
  await page.locator('.shipping-label-print-surface').waitFor()
  check('order label window', await measure(page))
  await page.emulateMedia({ media: 'print' })
  check('print media', await measure(page))
} finally {
  await browser.close()
  await server.close()
}
if (failures.length) { console.error(`barcodes are not twins:\n${failures.join('\n')}`); process.exitCode = 1 } else console.log('label barcodes: twins everywhere')
