// The Ürünler cards (tablet 761-1024 px, phone) never overflow at any card width from 240 px up: the six platform logos and
// the status chip share a line only while they fit, else the status takes its own line (container query on .rr-tblwrap).
//   node tests/visual/product-card-fit.mjs [--dist dist]
// Measures, against the mocked API: card widths 240, 253, 280, 320 and 378 px (the list's container narrowed on a 402 px
// phone) and the viewports 761, 800, 900 and 1024 px with the menu open and collapsed. A card fails when one of its parts
// reaches its inner right/left edge (the 12 px padding), when the page scrolls sideways, or when the cards of one row differ in height.
// Needs a build in dist/ (vite build).
import { resolve } from 'node:path'
import { chromium } from '@playwright/test'
import { chromiumExecutable } from './browser.mjs'
import { startStaticServer } from './server.mjs'
import { installApiMock } from './api-mock.mjs'
import { frozenNow } from './scenarios.mjs'

const args = Object.fromEntries(process.argv.slice(2).reduce((pairs, value, index, all) => {
  if (value.startsWith('--')) pairs.push([value.slice(2), all[index + 1] && !all[index + 1].startsWith('--') ? all[index + 1] : 'true'])
  return pairs
}, []))
const cases = [[761, 0], [800, 0], [900, 0], [1024, 0], [402, 240], [402, 253], [402, 280], [402, 320], [402, 378]]
const browser = await chromium.launch({ executablePath: await chromiumExecutable() })
const server = await startStaticServer(resolve(process.cwd(), args.dist ?? 'dist'))
const failures = []
try {
  for (const [width, card] of cases) for (const collapsed of width > 760 ? [false, true] : [false]) {
    const context = await browser.newContext({ viewport: { width, height: 900 }, locale: 'tr-TR', timezoneId: 'Europe/Istanbul', reducedMotion: 'reduce' })
    await context.addInitScript(value => { try { if (value) localStorage.setItem('ravencia.sidebarPinned', 'false') } catch { /* no storage */ } }, collapsed)
    await context.route(url => !url.href.startsWith(server.origin), route => route.abort())
    const page = await context.newPage()
    await page.clock.setFixedTime(frozenNow)
    await installApiMock(page)
    await page.goto(server.origin + '/products')
    await page.locator('.rr-ptbl > tbody > tr').first().waitFor({ timeout: 15000 })
    await page.waitForTimeout(700)
    if (card) await page.evaluate(w => { const el = document.querySelector('.rr-tblwrap'); el.style.width = `${w}px`; el.style.maxWidth = `${w}px` }, card)
    const result = await page.evaluate(() => {
      const rows = [...document.querySelectorAll('.rr-ptbl > tbody > tr')].filter(row => row.querySelector('td[data-l]'))
      const inside = []
      const lines = new Map()
      for (const row of rows) {
        const box = row.getBoundingClientRect()
        const top = Math.round(box.top)
        lines.set(top, [...(lines.get(top) ?? []), Math.round(box.height)])
        for (const element of row.querySelectorAll('td *')) {
          const rect = element.getBoundingClientRect()
          if (rect.width === 0 || element.closest('.rr-tip')) continue
          if (rect.right > box.right - 11 || rect.left < box.left + 11) inside.push(`${element.className || element.tagName} ${Math.round(rect.right - box.right)}`)
        }
      }
      return { cards: rows.length, width: Math.round(rows[0]?.getBoundingClientRect().width ?? 0), inside: [...new Set(inside)].slice(0, 4), unequal: [...lines.values()].some(heights => Math.max(...heights) - Math.min(...heights) > 1), pageOverflow: document.documentElement.scrollWidth > innerWidth + 1 && getComputedStyle(document.documentElement).overflowX !== 'hidden' ? document.documentElement.scrollWidth - innerWidth : 0 }
    })
    const label = `${width}px${card ? ` kart ${card}` : ''}${collapsed ? ' menü kapalı' : ''} (kart ${result.width})`
    if (!result.cards) failures.push(`${label}: kart bulunamadı`)
    if (result.inside.length) failures.push(`${label}: kartın iç kenarına değiyor/taşıyor: ${result.inside.join(', ')}`)
    if (result.unequal) failures.push(`${label}: aynı satırdaki kartlar farklı yükseklikte`)
    if (result.pageOverflow > 0 && !card) failures.push(`${label}: sayfa yana kayıyor (${result.pageOverflow} px)`)
    await context.close()
  }
} finally { await browser.close(); await server.close() }
if (failures.length) { console.log(failures.join('\n')); process.exit(1) }
console.log(`ürün kartları: ${cases.length} genişlik, taşma yok`)
