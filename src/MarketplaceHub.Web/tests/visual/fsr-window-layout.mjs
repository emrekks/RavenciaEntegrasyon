// The "Stok ve Fiyat Kontrolü" window's run blocks (sync-policy-modal-telemetry > .fsr-run-body) hold plain lists (Kanıt Sonuçları,
// Kapanmayan Teklifler...) whose h3 must not take the block's header strip, whose rows must lie fully inside their section, the
// section inside the run block and the block inside the scrollable body (a clipped row fails). The window's markup is
// injected with the real class names (the fixtures reach no finished run), at desktop and phone width.
//   node tests/visual/fsr-window-layout.mjs [--dist dist] [--shot prefix]
import { resolve } from 'node:path'
import { readdirSync, readFileSync } from 'node:fs'
import { launchChromium } from './browser.mjs'
import { startStaticServer } from './server.mjs'
import { installApiMock } from './api-mock.mjs'
import { frozenNow } from './scenarios.mjs'

const args = Object.fromEntries(process.argv.slice(2).reduce((pairs, value, index, all) => {
  if (value.startsWith('--')) pairs.push([value.slice(2), all[index + 1] && !all[index + 1].startsWith('--') ? all[index + 1] : 'true'])
  return pairs
}, []))
const root = resolve(import.meta.dirname, '../..')
const browser = await launchChromium()
const server = await startStaticServer(resolve(root, args.dist ?? 'dist'))
const failures = []
let measured = 0
const assets = resolve(root, args.dist ?? 'dist', 'assets')
const fsrCss = readdirSync(assets).find(name => name.endsWith('.css') && readFileSync(resolve(assets, name), 'utf8').includes('fsr-run-body'))
if (!fsrCss) { await browser.close(); await server.close(); console.error('FAIL no built stylesheet names fsr-run-body: the window would be measured without its own sheet'); process.exit(1) }
const rows = n => Array.from({ length: n }, (_, i) => `<li><b>${55 + i}</b><span>Okunamadı, gönderilemez ${i}</span></li>`).join('')
const markup = count => `<div class="rr-layer" id="fsr-probe"><div class="rr-overlay"><div class="rr-modal rr-lg sync-policy-modal sp-sade fsr-window" role="dialog">
<header class="rr-m-head"><div><h2>Stok ve Fiyat Kontrolü</h2></div></header>
<div class="rr-m-body sync-policy-modal-body">
<section class="sync-policy-modal-telemetry fsr-run" aria-label="Gece"><h3>Gece Kontrolü · 06.12.2026 03:00</h3><div class="fsr-run-body">
<dl class="fsr-summary"><div><dt>Fiyatı Farklı Olup Tutulan</dt><dd>0</dd></div><div class="fsr-warn"><dt>Kanıtlanamadı</dt><dd>0</dd></div></dl>
<section class="fsr-excluded" aria-label="Kanıt sonuçları"><h3>Kanıt Sonuçları</h3><ul>${rows(count)}</ul></section>
<section class="fsr-excluded" aria-label="Kapanmayan teklifler"><h3>Kapanmayan Teklifler (${count})</h3><ul>${rows(count)}</ul></section>
</div></section></div>
<footer class="rr-m-foot"><button type="button" class="rr-btn">Kapat</button></footer></div></div></div>`

for (const [width, height] of [[1262, 800], [375, 700]]) {
  for (const count of [1, 12]) {
    const context = await browser.newContext({ viewport: { width, height }, locale: 'tr-TR', timezoneId: 'Europe/Istanbul', hasTouch: width <= 760, isMobile: width <= 760 })
    const page = await context.newPage()
    await page.clock.setFixedTime(frozenNow)
    await installApiMock(page, { unhandled: new Set() })
    await page.goto(server.origin + '/integrations/c-ty?sekme=akis')
    await page.locator('.app-shell main').first().waitFor({ timeout: 15000 })
    // The window's own sheet is a lazy chunk (it loads after the page's sheets): added last, as the real window does.
    const styled = await page.evaluate(async ([html, href]) => {
      const link = document.createElement('link')
      const loaded = await new Promise(done => { link.rel = 'stylesheet'; link.href = href; link.onload = () => done(true); link.onerror = () => done(false); document.head.append(link) })
      document.body.insertAdjacentHTML('beforeend', html)
      // The static server answers a missing file with index.html (200): the sheet must hold the window's own rules.
      return loaded && [...link.sheet?.cssRules ?? []].some(rule => rule.cssText.includes('fsr-run-body'))
    }, [markup(count), '/assets/' + fsrCss])
    if (!styled) { failures.push(`${width} px, ${count} row(s): the window's stylesheet /assets/${fsrCss} did not load, not measured`); await context.close(); continue }
    measured++
    await page.waitForTimeout(300)
    const result = await page.evaluate(() => {
      const box = element => { const r = element.getBoundingClientRect(); return { top: r.top, bottom: r.bottom } }
      const body = document.querySelector('#fsr-probe .sync-policy-modal-body')
      body.scrollTop = body.scrollHeight
      const issues = []
      const bodyBox = box(body)
      const block = document.querySelector('#fsr-probe .fsr-run')
      const blockStyle = getComputedStyle(block)
      for (const section of document.querySelectorAll('#fsr-probe .fsr-excluded')) {
        const sectionBox = box(section)
        const h3 = section.querySelector('h3')
        const h3Style = getComputedStyle(h3)
        if (h3Style.borderBottomWidth !== '0px' || h3Style.backgroundColor !== 'rgba(0, 0, 0, 0)') issues.push('the list title takes the run block\'s header strip')
        const list = section.querySelector('ul')
        if (list.scrollHeight > list.clientHeight + 1) issues.push('the list scrolls inside itself')
        for (const li of section.querySelectorAll('li')) { const b = box(li); if (b.top < sectionBox.top - 0.5 || b.bottom > sectionBox.bottom + 0.5) issues.push('a row lies outside its section') }
        const h3Box = box(h3), firstRow = box(section.querySelector('li'))
        if (firstRow.top < h3Box.bottom) issues.push('the first row lies under the title')
      }
      const blockBox = box(block)
      const last = box(block.querySelector('.fsr-excluded:last-of-type'))
      if (blockBox.bottom - last.bottom < 8) issues.push('the last section has no room above the block\'s bottom edge')
      if (body.scrollHeight > body.clientHeight + 1 && body.scrollTop + body.clientHeight < body.scrollHeight - 1) issues.push('the body cannot scroll to its end')
      return { issues, overflow: blockStyle.overflow, bodyBottom: bodyBox.bottom, blockBottom: blockBox.bottom }
    })
    for (const issue of result.issues) failures.push(`${width} px, ${count} row(s): ${issue}`)
    if (args.shot) await page.screenshot({ path: `${args.shot}-${width}-${count}.png` })
    await context.close()
  }
}
await browser.close()
console.log(`fsr-window-layout: ${measured} of 4 windows checked`)
for (const failure of [...new Set(failures)]) console.error('FAIL ' + failure)
process.exit(failures.length ? 1 : 0)
