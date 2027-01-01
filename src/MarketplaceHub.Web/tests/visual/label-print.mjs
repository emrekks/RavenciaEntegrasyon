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

// Toplu Yazdırma: the labels of the bulk window are laid out out of sight, so Yazıyı Kutuya Sığdır fits them as it fits the single label.
const longBuyer = {
  customerName: 'Örnekoğlu Uzunsoyadlı Denemekaraosmanoğlu', customerEmail: null, derivedStatus: 'NEW',
  shipmentAddress: { fullName: null, fullAddress: 'Örnek Mahallesi Çok Uzun Deneme Bulvarı Uzatılmış Test Sokağı Numara 123 Blok B Kat 14 Daire 56 Büyük Deneme Sitesi Arkası',
    address1: null, address2: null, neighborhood: null, district: 'Deneme İlçesi', city: 'Örnek İl', postalCode: null, countryCode: 'TR', isDeliveryPoint: false, deliveryPointType: null },
}
const batchState = (format, size, perPage) => {
  const [[endpoint, answer]] = labelSettings(format)
  return { name: format, path: '/orders', width: 1280, height: 800, ready: 'main .rr-orders tbody tr', size, perPage,
    api: [[endpoint, { ...answer, settings: { ...answer.settings, a4LabelsPerPage: perPage } }], ['GET ^/orders/([0-9a-f-]{36})$', ({ match }) => ({ id: match[1], ...longBuyer })]] }
}
const textSizes = page => page.evaluate(() => [...document.querySelectorAll('.shipping-label-print-surface')].map(sheet => [...sheet.querySelectorAll('.lbl-body')].map(body => `${body.dataset.blockId} ${getComputedStyle(body).fontSize}`).join(', ')))

export const labelBatchPrintContract = {
  id: 'label-batch-print',
  note: 'Toplu etiket baskısı: yazı boyutları tek baskıyla aynıdır, her sayfada doğru sayıda etiket basılır, etiketler ekranda yer tutmaz ve ekran okuyucuya görünmez',
  states: [batchState('sticker', [100, 100], 1), batchState('a4', [210, 297], 2)],
  async measure(page, { size, perPage }) {
    const found = []
    await openLabelWindow(page)
    const [single] = await textSizes(page)
    await page.locator('.shipping-label-modal').getByRole('button', { name: 'Vazgeç' }).click()
    await page.getByRole('checkbox', { name: 'Sayfadaki siparişleri seç' }).check()
    await page.getByRole('button', { name: /^Etiketleri Yazdır/ }).first().click()
    await openBatchReady(page)
    const labels = await textSizes(page)
    if (labels.length < 2) found.push(`toplu pencerede ${labels.length} etiket var; en az 2 olmalı`)
    for (const other of labels.filter(label => label !== single)) found.push(`toplu baskının yazı boyutu tek baskıdan farklı (${other}; tek: ${single})`)
    const screen = await page.evaluate(() => {
      const box = document.querySelector('.shipping-label-batch-preview')
      const body = box.closest('.rr-m-body')
      const before = [body.scrollHeight, body.scrollWidth, document.documentElement.scrollWidth]
      const style = getComputedStyle(box).visibility
      box.style.display = 'none'
      const after = [body.scrollHeight, body.scrollWidth, document.documentElement.scrollWidth]
      box.style.display = ''
      return { style, moved: before.join() !== after.join() }
    })
    if (screen.style !== 'hidden') found.push('etiketler ekranda görünüyor')
    if (screen.moved) found.push('etiketler ekranda yer tutuyor')
    await page.emulateMedia({ media: 'print' })
    const { pages, sizes, fonts } = pdfSummary(await page.pdf({ preferCSSPageSize: true, printBackground: true }))
    const wanted = Math.ceil(labels.length / perPage)
    if (pages !== wanted || !fonts) found.push(`${labels.length} etiket ${pages} sayfa basılıyor (${fonts} yazı tipi); ${wanted} sayfa olmalı`)
    if (sizes.some(item => item.join('x') !== size.join('x'))) found.push(`sayfalar ${sizes.map(item => item.join(' x ')).join(', ')} mm; ${size.join(' x ')} mm olmalı`)
    return { found, data: null }
  },
  seeded: [
    { name: 'etiketler ekranda hiç yerleşmez (display: none), yazı sığdırılmaz', css: '@media screen { .shipping-label-batch-preview { display: none !important; } }', on: ['sticker', 'a4'], expect: /yazı boyutu tek baskıdan farklı/ },
    { name: 'etiketler pencerede yer tutar', css: '@media screen { .shipping-label-batch-preview { position: static !important; width: auto !important; height: auto !important; contain: none !important; } }', on: ['sticker'], expect: /yer tutuyor/ },
  ],
}

async function openBatchReady(page) {
  await page.waitForFunction(() => document.querySelector('.shipping-label-batch-modal .rr-primary')?.hasAttribute('disabled') === false)
  await page.locator('.shipping-label-batch-preview .shipping-label-print-surface').first().waitFor({ state: 'attached' })
}
