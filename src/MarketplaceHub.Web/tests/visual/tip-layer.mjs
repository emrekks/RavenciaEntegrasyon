// The Genel Bakış cards' store breakdown (.rr-tip.rr-bd) is the top layer over the next section from its very first frame,
// also while that section is still in its page-entry reveal (a later sibling that animates opacity/translate is a stacking
// context and outranks everything inside the earlier section until the animation ends). The reveal of the Performans
// section is frozen at time 0 (Web Animations API) and every card is hovered, focused and "?"-opened in turn.
//   node tests/visual/tip-layer.mjs [--dist dist] [--widths 1262,1024,820] [--shot out.png]
import { resolve } from 'node:path'
import { launchChromium } from './browser.mjs'
import { startStaticServer } from './server.mjs'
import { installApiMock } from './api-mock.mjs'
import { frozenNow } from './scenarios.mjs'

const args = Object.fromEntries(process.argv.slice(2).reduce((pairs, value, index, all) => {
  if (value.startsWith('--')) pairs.push([value.slice(2), all[index + 1] && !all[index + 1].startsWith('--') ? all[index + 1] : 'true'])
  return pairs
}, []))
const root = resolve(import.meta.dirname, '../..')
const widths = (args.widths ?? '1262,1024,820').split(',').map(Number)
const browser = await launchChromium()
const server = await startStaticServer(resolve(root, args.dist ?? 'dist'))
const failures = []
let checked = 0

for (const width of widths) {
  const context = await browser.newContext({ viewport: { width, height: 900 }, locale: 'tr-TR', timezoneId: 'Europe/Istanbul' })
  const page = await context.newPage()
  await page.clock.setFixedTime(frozenNow)
  await installApiMock(page, { unhandled: new Set() })
  await page.goto(server.origin + '/dashboard')
  await page.locator('.rr-opgrid > .rr-opcard').first().waitFor({ timeout: 15000 })
  await page.waitForTimeout(1200)
  const count = await page.locator('.rr-opgrid > .rr-opcard').count()
  for (const mode of ['hover', 'focus']) {
    let shown = 0
    for (let index = 0; index < count; index++) {
      await page.mouse.move(2, 2)
      await page.evaluate(() => document.activeElement instanceof HTMLElement && document.activeElement.blur())
      await page.waitForTimeout(150)
      // Frame 0 of the entry reveal on the sections after the cards: the later sibling is mid-animation, a stacking context.
      await page.evaluate(() => {
        for (const section of document.querySelectorAll('.rr-dsect, .rr-dsect ~ section')) {
          section.classList.remove('rv-reveal'); void section.offsetWidth; section.classList.add('rv-reveal')
          for (const animation of section.getAnimations()) { animation.pause(); animation.currentTime = 0 }
        }
      })
      const card = page.locator('.rr-opgrid > .rr-opcard').nth(index)
      const box = await card.boundingBox()
      if (!box) continue
      if (mode === 'hover') await page.mouse.move(box.x + 30, box.y + box.height / 2)
      else await card.focus()
      const verdict = await page.evaluate(i => {
        const node = document.querySelectorAll('.rr-opgrid > .rr-opcard')[i]
        const tip = node.querySelector(':scope > .rr-tip.rr-bd')
        const rect = tip?.getBoundingClientRect()
        if (!tip || !rect || !rect.width || getComputedStyle(tip).display === 'none') return { shown: false }
        const next = document.querySelector('.rr-dsect ~ section')?.getBoundingClientRect()
        let covered = ''
        let over = 0
        for (let fx = 0.05; fx < 1; fx += 0.15) for (let fy = 0.05; fy < 1; fy += 0.15) {
          const x = rect.left + rect.width * fx, y = rect.top + rect.height * fy
          if (next && y > next.top && y < next.bottom) over++
          const top = document.elementsFromPoint(x, y)[0]
          if (top && !tip.contains(top)) covered = (top.className?.toString() || top.tagName).slice(0, 40)
        }
        return { shown: true, covered, over }
      }, index)
      if (!verdict.shown) continue
      checked++
      shown++
      if (verdict.covered) failures.push(`${width} px, card ${index} (${mode}): the breakdown is under "${verdict.covered}" at frame 0 (${verdict.over} sample points lie over the next section)`)
      if (args.shot && width === widths[0] && mode === 'hover' && verdict.over) await page.screenshot({ path: args.shot.replace('.png', `-${index}.png`) })
    }
    if (!shown) failures.push(`${width} px (${mode}): no breakdown opened on ${count} cards, nothing was measured`)
  }
  await context.close()
}
await browser.close()
console.log(`tip-layer: ${checked} breakdowns checked over ${widths.join(', ')} px`)
for (const failure of failures) console.error('FAIL ' + failure)
process.exit(failures.length ? 1 : 0)
