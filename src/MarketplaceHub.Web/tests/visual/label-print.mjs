// The shipping label's print contract, run by css-contracts.mjs (CI's ui-layout job): the label prints as one page of its own
// size with the label on it (its barcodes: label-barcode-twins.mjs).
//
//   npm run test:label-print        # build + only this contract
import { labelSettings, openLabelWindow } from './label-barcode-twins.mjs'

// Page count and page sizes in mm, read from the PDF itself, and whether its pages use a font (a page without any text
// on it has none).
function pdfSummary(pdf) {
  const text = pdf.toString('latin1')
  const pages = (text.match(/\/Type\s*\/Page(?!s)/g) ?? []).length
  const sizes = [...text.matchAll(/\/MediaBox\s*\[\s*([\d.\s-]+)\]/g)].slice(0, pages).map(match => {
    const [x0, y0, x1, y1] = match[1].trim().split(/\s+/).map(Number)
    return [Math.round((x1 - x0) / 72 * 25.4), Math.round((y1 - y0) / 72 * 25.4)]
  })
  return { pages, sizes, fonts: (text.match(/\/Type\s*\/Font\b/g) ?? []).length }
}

// The first printed page as the printer lays it out: the window is the page (print media, the page's size in CSS
// pixels, scrolled to the top), so a page-sized fixed body clips the same way. Returns the share of dark pixels in it.
async function firstPageInk(page, sizeMm) {
  const px = mm => Math.round(mm * 96 / 25.4)
  await page.setViewportSize({ width: px(sizeMm[0]), height: px(sizeMm[1]) })
  await page.evaluate(() => window.scrollTo(0, 0))
  const shot = await page.screenshot()
  return page.evaluate(async source => {
    const image = new Image()
    image.src = `data:image/png;base64,${source}`
    await image.decode()
    const canvas = new OffscreenCanvas(image.width, image.height)
    const context = canvas.getContext('2d')
    context.drawImage(image, 0, 0)
    const data = context.getImageData(0, 0, image.width, image.height).data
    let dark = 0
    for (let index = 0; index < data.length; index += 4) if (data[index] + data[index + 1] + data[index + 2] < 200) dark++
    return dark / (data.length / 4)
  }, shot.toString('base64'))
}

const state = (format, size, leastInk) => ({ name: format, path: '/orders', width: 1280, height: 800, ready: 'main .rr-orders tbody tr', api: labelSettings(format), size, leastInk })

export const labelPrintContract = {
  id: 'label-print',
  note: 'Kargo etiketi (100 x 100 mm etiket ve tek etiketli A4): kendi boyunda tek sayfa basılır, etiket sayfanın başındadır, sayfa boş değildir',
  states: [state('sticker', [100, 100], 0.05), state('a4', [210, 297], 0.01)],
  async measure(page, { size, leastInk }) {
    const found = []
    // An open window pins the body at the scroll position it had (overlay-scroll-lock.ts): the print must not keep that.
    await page.evaluate(() => window.scrollTo(0, 400))
    await openLabelWindow(page)
    await page.emulateMedia({ media: 'print' })
    const placed = await page.evaluate(() => ({
      top: Math.round(document.querySelector('.shipping-label-print-surface').getBoundingClientRect().top - document.body.getBoundingClientRect().top + window.scrollY),
      body: getComputedStyle(document.body).position,
    }))
    const { pages, sizes, fonts } = pdfSummary(await page.pdf({ preferCSSPageSize: true, printBackground: true }))
    const ink = await firstPageInk(page, size)
    if (pages !== 1) found.push(`${pages} sayfa basılıyor; tek sayfa olmalı`)
    if (sizes[0]?.join('x') !== size.join('x')) found.push(`sayfa ${sizes[0]?.join(' x ')} mm; ${size.join(' x ')} mm olmalı`)
    // The label's barcode bars and bold text cover a good part of the page; a blank page has next to none.
    if (ink < leastInk || !fonts) found.push(`ilk sayfa boş ya da boşa yakın (%${(ink * 100).toFixed(1)} mürekkep, ${fonts} yazı tipi)`)
    if (placed.body === 'fixed') found.push('baskıda gövde sabit kalıyor (position: fixed)')
    if (placed.top > 40) found.push(`etiket sayfanın ${placed.top} px altında başlıyor`)
    return { found, data: null }
  },
  seeded: [
    { name: 'etiketin altında kalan boşluk ikinci sayfaya taşar', css: '@media print { .shipping-label-preview-wrap::after { content: ""; display: block; height: 20mm; } }', on: ['sticker', 'a4'], expect: /[2-9] sayfa basılıyor/ },
    { name: 'açık pencerenin sabitlediği gövde baskıda da sabit kalır', css: '@media print { html:has(body > .shipping-label-backdrop) body:not(#_) { position: fixed !important; } }', on: ['sticker'], expect: /gövde sabit kalıyor/ },
    { name: 'etiket baskıda görünmez', css: '@media print { .shipping-label-print-surface * { visibility: hidden !important; } }', on: ['sticker'], expect: /ilk sayfa boş/ },
  ],
}
