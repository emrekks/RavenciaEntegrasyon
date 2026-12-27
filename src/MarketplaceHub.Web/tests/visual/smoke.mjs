// Opens every main route against the mocked API (fixtures) and fails when a page shows the error boundary, throws, logs a
// console error or lands on the sign-in screen: a fixture whose shape a page no longer accepts is caught here.
//   node tests/visual/smoke.mjs [--dist dist] [--only reports,jobs] [--widths 1280,375]   (npm run test:smoke builds first)
import { resolve } from 'node:path'
import { launchChromium } from './browser.mjs'
import { startStaticServer } from './server.mjs'
import { installApiMock } from './api-mock.mjs'
import { frozenNow } from './scenarios.mjs'
import { routes } from './routes.mjs'
import { appFontFaces, appFontProblem, readWaitingPanels, settle, settleInPage } from './settle.mjs'
import { missingFixtureReporter } from './fixture-coverage.mjs'

const args = Object.fromEntries(process.argv.slice(2).reduce((pairs, value, index, all) => {
  if (value.startsWith('--')) pairs.push([value.slice(2), all[index + 1] && !all[index + 1].startsWith('--') ? all[index + 1] : 'true'])
  return pairs
}, []))
const root = resolve(import.meta.dirname, '../..')
const only = args.only ? new Set(args.only.split(',')) : null
const widths = (args.widths ?? '1280,375').split(',').map(Number)
// A mistyped name or width would measure nothing and end green.
const unknown = [...(only ?? [])].filter(name => !routes.some(([route]) => route === name))
if (unknown.length) { console.error(`Unknown route: ${unknown.join(', ')} (${routes.map(([name]) => name).join(', ')})`); process.exit(2) }
if (widths.some(width => !Number.isInteger(width) || width < 200 || width > 4000)) { console.error(`Unusable --widths: ${args.widths} (whole pixels between 200 and 4000)`); process.exit(2) }

const missingFixtures = await missingFixtureReporter()
const browser = await launchChromium()
const server = await startStaticServer(resolve(root, args.dist ?? 'dist'))
const failures = []
const measured = routes.filter(([name]) => !only || only.has(name))
const queue = measured.flatMap(route => widths.map(width => [route, width]))
// Opens a page and waits for the part a step needs. A page that did not come up (a busy runner) is opened once more, and the log
// and the closing line say so; what it threw or logged the first time still counts.
const reopened = []
async function visit(page, path, ready) {
  const open = async () => { await page.goto(server.origin + path); await ready(page).first().waitFor({ timeout: 15000 }) }
  try { await open() } catch (error) {
    reopened.push(`${path}@${page.viewportSize().width}`)
    console.log(`opened again: ${path} (${String(error.message).split(/\r?\n/)[0]})`)
    await open()
  }
}
// Not the skeleton drawn while the session is asked for (ShellSkeleton has a main too): the page itself.
const mainArea = page => page.locator('.app-shell:not([data-shell-skeleton]) main')
async function worker() {
  for (let job = queue.shift(); job; job = queue.shift()) {
    const [[name, path], width] = job
    const context = await browser.newContext({ viewport: { width, height: width < 768 ? 812 : 800 }, locale: 'tr-TR', timezoneId: 'Europe/Istanbul', reducedMotion: 'reduce' })
    await context.route(url => !url.href.startsWith(server.origin), route => route.abort())
    const page = await context.newPage()
    await page.clock.setFixedTime(frozenNow)
    const unhandled = new Set()
    await installApiMock(page, { unhandled })
    const problems = []
    page.on('pageerror', error => problems.push(`page error: ${error.message}`))
    page.on('console', message => { if (message.type() === 'error' && !/Failed to load resource|net::ERR|negotiation|Failed to start the connection/.test(message.text())) problems.push(`console: ${message.text().split('\n')[0]}`) })
    // The browser reports a missing chunk or stylesheet as "Failed to load resource", which the console filter above drops.
    page.on('response', response => { const { pathname } = new URL(response.url()); if (response.status() >= 400 && pathname.startsWith('/assets/')) problems.push(`missing file: ${pathname} (${response.status()})`) })
    try {
      await visit(page, path, mainArea)
      await page.waitForLoadState('networkidle').catch(() => undefined)
      await readWaitingPanels(page)
      await page.evaluate(settleInPage)
      const fontProblem = appFontProblem(await page.evaluate(appFontFaces))
      if (fontProblem) problems.push(fontProblem)
      // Raporlar's blocks below the first screen come a moment later (data-deferred boxes): all of them, within 10 s.
      await page.waitForFunction(() => !document.querySelector('[data-deferred]'), undefined, { timeout: 10000 }).catch(() => undefined)
      if (await page.locator('[data-deferred]').count()) problems.push(`${await page.locator('[data-deferred]').count()} deferred blocks still waiting after 10 s`)
      if (await page.locator('.rv-state.is-error, [role="alert"].rv-state').count()) problems.push(`error screen: ${(await page.locator('.rv-state.is-error').first().innerText()).replace(/\s+/g, ' ').slice(0, 160)}`)
      if (!(await mainArea(page).first().innerText()).trim()) problems.push('empty page')
    } catch (error) { problems.push(`did not render: ${error.message.split('\n')[0]}`) }
    for (const request of unhandled) if (missingFixtures.reports(request)) problems.push(`no fixture: ${request} (add its answer to tests/visual/fixtures/)`)
    if (problems.length) failures.push(`${name}@${width} (${path}): ${[...new Set(problems)].join(' | ')}`)
    await context.close()
  }
}
// A phone's bottom bar is hidden while a layer is open (a filter sheet, a window) and comes back when it closes.
async function layerStep(name, path, open, close) {
  const context = await browser.newContext({ viewport: { width: 375, height: 812 }, locale: 'tr-TR', timezoneId: 'Europe/Istanbul', reducedMotion: 'reduce', hasTouch: true, isMobile: true })
  await context.route(url => !url.href.startsWith(server.origin), route => route.abort())
  const page = await context.newPage()
  await page.clock.setFixedTime(frozenNow)
  await installApiMock(page, { unhandled: new Set() })
  try {
    await visit(page, path, mainArea)
    await page.waitForLoadState('networkidle').catch(() => undefined)
    await settle(page)
    // Whether the bar gets hidden (or comes back) within 5 s.
    const dockBecomes = hidden => page.waitForFunction(wanted => { const layer = document.querySelector('.rv-dock-layer'); return Boolean(layer && layer.hasAttribute('inert') && getComputedStyle(layer).visibility === 'hidden') === wanted }, hidden, { timeout: 5000 }).then(() => true, () => false)
    if (!(await dockBecomes(false))) failures.push(`layer step ${name}: the bar is hidden before the layer opens`)
    await open(page)
    if (!(await dockBecomes(true))) failures.push(`layer step ${name}: the bar stays visible while the layer is open`)
    await close(page)
    if (!(await dockBecomes(false))) failures.push(`layer step ${name}: the bar does not come back when the layer closes`)
  } catch (error) { failures.push(`layer step ${name}: ${String(error.message).split(/\r?\n/)[0]}`) }
  await context.close()
}
// The dock's counts stay inside the capsule (5 px from the capsule's top and right edge by design, ring included: 4.5 is checked, so sub-pixel rounding cannot flip it; 3 px from the others) with one, two and three characters.
async function badgeStep() {
  const context = await browser.newContext({ viewport: { width: 375, height: 812 }, locale: 'tr-TR', timezoneId: 'Europe/Istanbul', reducedMotion: 'reduce', hasTouch: true, isMobile: true })
  await context.route(url => !url.href.startsWith(server.origin), route => route.abort())
  const page = await context.newPage()
  await page.clock.setFixedTime(frozenNow)
  await installApiMock(page, { unhandled: new Set() })
  try {
    await visit(page, '/dashboard', view => view.locator('.rv-dock'))
    await page.evaluate(async () => { await document.fonts.ready; await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))) })
    for (const text of ['5', '12', '99+']) {
      const bad = await page.evaluate(label => {
        const parts = [...document.querySelectorAll('.rv-dock-slot')]
        const problems = []
        for (const part of parts) {
          let badge = part.querySelector('.rv-dock-badge')
          if (!badge) { badge = document.createElement('span'); badge.className = 'rv-dock-badge'; part.querySelector('.rv-dock-icon').append(badge) }
          badge.textContent = label
          const box = part.closest('.rv-dock').getBoundingClientRect()
          const rect = badge.getBoundingClientRect()
          if (rect.top < box.top + 6 || rect.right > box.right - 6 || rect.left < box.left + 3 || rect.bottom > box.bottom - 3) problems.push((part.getAttribute('aria-label') ?? '?') + ' ' + label)
        }
        return problems
      }, text)
      for (const item of bad) failures.push('dock count out of its part: ' + item)
    }
  } catch (error) { failures.push('dock count step: ' + String(error.message).split(/\r?\n/)[0]) }
  await context.close()
}
// The dock's inner pill (the glide) in every slot: it keeps 4 px from the capsule's inner edge on every side (4.5 px by design; 3.5 is checked),
// is never wider than its slot, is concentric with the capsule's round ends in the first and the last slot, and leaves its label room at both sides.
// The room is the layout's own arithmetic, measured at the phone widths (13 Dec 2026, Windows Chromium; the widest label, "Ana Sayfa", is 49.2 px, Linux Chromium
// draws the same 10 px label up to ~1.8 px wider): the capsule is the screen less 20 px up to 348 px, the pill a fifth of it less 9 px, so the room a side is
// 4.1 px at 320, 6.1 at 340, 8.1 at 360, 8.9 from 375 up. From 360 up it must be 6 px (a longer label or a narrower pill is caught; Linux keeps 7.2 at 360); at 320 and
// 340 px the same dock cannot give 6 px without redrawing it (a wider capsule or a smaller label are design changes), so there the floor is 3 px: the label
// never reaches the pill's edge. The old check ran at 360 only, so the narrower phones were not measured at all.
const glideRoom = width => (width >= 360 ? 6 : 3)
// The count badge ("99+" in the last slot) keeps 4.5 px from the capsule's edge from 360 px up; at 320 the same geometry leaves 3.2 px (inside the capsule, never cut), so the floor there is 3 px.
async function glideStep(width) {
  const context = await browser.newContext({ viewport: { width, height: 780 }, locale: 'tr-TR', timezoneId: 'Europe/Istanbul', reducedMotion: 'reduce', hasTouch: true, isMobile: true })
  await context.route(url => !url.href.startsWith(server.origin), route => route.abort())
  const page = await context.newPage()
  await page.clock.setFixedTime(frozenNow)
  await installApiMock(page, { unhandled: new Set() })
  try {
    await visit(page, '/dashboard', view => view.locator('.rv-dock'))
    await page.evaluate(async () => { await document.fonts.ready; await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))) })
    const measure = () => page.evaluate(() => {
      const dockEl = document.querySelector('.rv-dock'); const slotsEl = [...dockEl.querySelectorAll('.rv-dock-slot')]; const early = []
      const box = dockEl.getBoundingClientRect()
      if (Math.abs(box.height - 62) > 0.5) early.push('capsule height ' + box.height.toFixed(1))
      const iconY = slotsEl.map(slotEl => { const r = slotEl.querySelector('.ui-icon').getBoundingClientRect(); return r.top + r.height / 2 })
      const labelY = slotsEl.map(slotEl => slotEl.querySelector('.rv-dock-label').getBoundingClientRect().bottom)
      if (Math.max(...iconY) - Math.min(...iconY) > 0.5) early.push('icons not on one line ' + iconY.map(v => v.toFixed(1)).join('/'))
      if (Math.max(...labelY) - Math.min(...labelY) > 0.5) early.push('labels not on one baseline ' + labelY.map(v => v.toFixed(1)).join('/'))
      slotsEl.forEach((slotEl, i) => {
        const icon = slotEl.querySelector('.ui-icon').getBoundingClientRect(); const text = slotEl.querySelector('.rv-dock-label').getBoundingClientRect(); const slotBox = slotEl.getBoundingClientRect()
        if (Math.abs(icon.width - 22) > 0.5 || Math.abs(icon.height - 22) > 0.5) early.push(i + ' icon size ' + icon.width.toFixed(1))
        if (text.height < 11 || text.width > slotBox.width - 4) early.push(i + ' label cut ' + text.width.toFixed(1) + '/' + slotBox.width.toFixed(1) + '/' + text.height.toFixed(1))
      })
      return early
    })
      const bad = await page.evaluate(({ minRoom, minEdge }) => {
        const dockEl = document.querySelector('.rv-dock'); const slotsEl = [...dockEl.querySelectorAll('.rv-dock-slot')]; const early = []
        for (const label of ['5', '14', '99+']) {
          const offsets = []
          slotsEl.forEach((slotEl, i) => {
            let badge = slotEl.querySelector('.rv-dock-badge'); if (!badge) { badge = document.createElement('span'); badge.className = 'rv-dock-badge'; slotEl.querySelector('.rv-dock-icon').append(badge) } badge.textContent = label
            const box = dockEl.getBoundingClientRect(); const slotBox = slotEl.getBoundingClientRect(); const icon = slotEl.querySelector('.ui-icon').getBoundingClientRect(); const b = badge.getBoundingClientRect()
            const mode = i + ' ' + label
            offsets.push([b.left - icon.right, b.top - icon.top])
            if (Math.abs(icon.left + icon.width / 2 - (slotBox.left + slotBox.width / 2)) > 0.5) early.push(mode + ' icon not centred in x ' + (icon.left + icon.width / 2 - (slotBox.left + slotBox.width / 2)).toFixed(2))
            if (b.top - box.top - 1.5 < minEdge || box.right - b.right - 1.5 < minEdge) early.push(mode + ' count too near the capsule edge ' + (b.top - box.top - 1.5).toFixed(1) + '/' + (box.right - b.right - 1.5).toFixed(1))
          })
          for (const axis of [0, 1]) { const values = offsets.map(o => o[axis]); if (Math.max(...values) - Math.min(...values) > 0.5) early.push(label + ' count offset differs between the slots (' + (axis ? 'y' : 'x') + ') ' + values.map(v => v.toFixed(1)).join('/')) }
        }
        const dock = document.querySelector('.rv-dock'); const glide = dock.querySelector('.rv-dock-glide'); const problems = [...early]
        for (let index = 0; index < 5; index += 1) {
          dock.style.setProperty('--rv-dock-i', String(index))
          const box = dock.getBoundingClientRect(); const pill = glide.getBoundingClientRect(); const slot = dock.querySelectorAll('.rv-dock-slot')[index].getBoundingClientRect()
          const gaps = [pill.left - box.left, box.right - pill.right, pill.top - box.top, box.bottom - pill.bottom]
          if (Math.min(...gaps) < 3.5) problems.push(index + ' gap ' + gaps.map(g => g.toFixed(1)).join('/'))
          if (pill.width > slot.width || pill.left < slot.left - 0.01 || pill.right > slot.right + 0.01) problems.push(index + ' pill outside its slot ' + [pill.left - slot.left, slot.right - pill.right, pill.width, slot.width].map(v => v.toFixed(2)).join('/'))
          const labelBox = dock.querySelectorAll('.rv-dock-slot')[index].querySelector('.rv-dock-label').getBoundingClientRect()
          const room = Math.min(labelBox.left - pill.left, pill.right - labelBox.right)
          if (room < minRoom) problems.push(index + ' label too close to its pill edge ' + room.toFixed(1) + ' (< ' + minRoom + ')')
          if ((index === 0 || index === 4) && Math.abs((index === 0 ? gaps[0] : gaps[1]) - gaps[2]) > 0.5) problems.push(index + ' not concentric')
        }
        return problems
      }, { minRoom: glideRoom(width), minEdge: width >= 360 ? 4.5 : 3 })
      for (const item of bad) failures.push('dock pill @' + width + ': ' + item)
      for (const item of await measure()) failures.push('dock still @' + width + ': ' + item)
      // Scrolled down: the capsule, its icons and its labels are exactly the same (the dock has one size).
      const scrolled = () => page.evaluate(() => new Promise(done => requestAnimationFrame(() => requestAnimationFrame(() => done(window.scrollY)))))
      for (let step = 0; step < 60 && await scrolled() < 1000; step += 1) await page.mouse.wheel(0, 120)
      if (await scrolled() < 1000) failures.push('dock scrolled @' + width + ': the page did not scroll')
      await settle(page)
      for (const item of await measure()) failures.push('dock scrolled @' + width + ': ' + item)
  } catch (error) { failures.push('dock pill step @' + width + ': ' + String(error.message).split(String.fromCharCode(10))[0]) }
  await context.close()
}
// A question's detail on a phone: nothing inside the body runs past its content edge (a nowrap line used to widen the grid column and cut the bubbles, times and note), and the body itself does not scroll sideways.
async function questionDetailStep() {
  for (const width of [320, 360, 375, 393, 430]) {
    const context = await browser.newContext({ viewport: { width, height: 812 }, locale: 'tr-TR', timezoneId: 'Europe/Istanbul', reducedMotion: 'reduce', hasTouch: true, isMobile: true })
    await context.route(url => !url.href.startsWith(server.origin), route => route.abort())
    const page = await context.newPage()
    await page.clock.setFixedTime(frozenNow)
    await installApiMock(page, { unhandled: new Set() })
    try {
      const question = view => view.getByText('Merhaba, tuniği', { exact: false })
      await visit(page, '/questions', question)
      await question(page).first().click()
      await page.locator('.qi-detail-body .qi-history-item').first().waitFor({ timeout: 15000 })
      await page.evaluate(async () => { await document.fonts.ready; await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))) })
      const bad = await page.evaluate(() => {
        const body = document.querySelector('.qi-detail-body'); const style = getComputedStyle(body); const box = body.getBoundingClientRect()
        const edge = box.right - parseFloat(style.paddingRight) - parseFloat(style.borderRightWidth)
        const problems = []
        if (body.scrollWidth > body.clientWidth) problems.push('body scrolls sideways ' + body.scrollWidth + '/' + body.clientWidth)
        for (const el of body.querySelectorAll('*')) {
          const rect = el.getBoundingClientRect()
          if (rect.width && rect.right > edge + 0.5) problems.push((el.className && String(el.className).split(' ')[0] || el.tagName.toLowerCase()) + ' +' + (rect.right - edge).toFixed(1) + 'px')
        }
        return problems
      })
      if (bad.length) failures.push('question detail @' + width + ': ' + [...new Set(bad)].slice(0, 8).join(', '))
    } catch (error) { failures.push('question detail @' + width + ': ' + String(error.message).split(String.fromCharCode(10))[0]) }
    await context.close()
  }
}
// The question page's store strip on a phone: long store names are cut with an ellipsis inside their own cell and the record
// count stays whole beside them (a nowrap name used to push the count into the next column).
async function questionSyncStripStep() {
  const longStates = [
    { connectionId: 'c-ty', platformCode: 'TRENDYOL', storeName: 'Ravencia Moda Trendyol Premium Mağaza Uzun Ad', historyImported: true, progressStatus: 'COMPLETED', importedCount: 1284, productQuestionCount: 1284, orderQuestionCount: 0, lastSuccessAt: '2026-10-20T06:21:00Z', lastError: null },
    { connectionId: 'c-hb', platformCode: 'HEPSIBURADA', storeName: 'Ravencia Moda Hepsiburada Resmi Satıcı Mağazası', historyImported: true, progressStatus: 'COMPLETED', importedCount: 642, productQuestionCount: 518, orderQuestionCount: 124, lastSuccessAt: '2026-10-20T06:19:00Z', lastError: null },
  ]
  for (const width of [320, 360, 375, 393, 430]) {
    const context = await browser.newContext({ viewport: { width, height: 812 }, locale: 'tr-TR', timezoneId: 'Europe/Istanbul', reducedMotion: 'reduce', hasTouch: true, isMobile: true })
    await context.route(url => !url.href.startsWith(server.origin), route => route.abort())
    const page = await context.newPage()
    await page.clock.setFixedTime(frozenNow)
    await installApiMock(page, { unhandled: new Set(), overrides: [['GET /questions/sync-state', longStates]] })
    try {
      await visit(page, '/questions', view => view.locator('.qi-sync .rv-questions-sync-item'))
      await page.evaluate(async () => { await document.fonts.ready; await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))) })
      const bad = await page.evaluate(() => {
        const problems = []
        for (const cell of document.querySelectorAll('.qi-sync .rv-questions-sync-item')) {
          const box = cell.getBoundingClientRect()
          for (const el of cell.querySelectorAll('*')) {
            const rect = el.getBoundingClientRect()
            if (rect.width && getComputedStyle(el).display !== 'none' && rect.right > box.right + 0.5) problems.push((el.className && String(el.className).split(' ')[0] || el.tagName.toLowerCase()) + ' +' + (rect.right - box.right).toFixed(1) + 'px')
          }
        }
        return problems
      })
      if (bad.length) failures.push('question store strip @' + width + ': ' + [...new Set(bad)].slice(0, 6).join(', '))
    } catch (error) { failures.push('question store strip @' + width + ': ' + String(error.message).split(String.fromCharCode(10))[0]) }
    await context.close()
  }
}
// The question page's head on the narrowest phones: the page does not scroll sideways and Hazır Cevaplar and Yenile keep
// their icon, label and count inside their own boxes, side by side.
async function questionHeadStep() {
  for (const width of [320, 360, 375]) {
    const context = await browser.newContext({ viewport: { width, height: 812 }, locale: 'tr-TR', timezoneId: 'Europe/Istanbul', reducedMotion: 'reduce', hasTouch: true, isMobile: true })
    await context.route(url => !url.href.startsWith(server.origin), route => route.abort())
    const page = await context.newPage()
    await page.clock.setFixedTime(frozenNow)
    await installApiMock(page, { unhandled: new Set() })
    try {
      await visit(page, '/questions', view => view.locator('.qi-acts > button').nth(1))
      await page.evaluate(async () => { await document.fonts.ready; await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))) })
      const bad = await page.evaluate(() => {
        const problems = []
        if (document.documentElement.scrollWidth > innerWidth) problems.push('page scrolls sideways ' + document.documentElement.scrollWidth + '/' + innerWidth)
        const buttons = [...document.querySelectorAll('.qi-acts > button')]
        for (const button of buttons) if (button.scrollWidth > button.clientWidth) problems.push('"' + button.textContent.trim() + '" runs past its button ' + button.scrollWidth + '/' + button.clientWidth)
        const [first, second] = buttons.map(button => button.getBoundingClientRect())
        if (first && second && (Math.abs(first.top - second.top) > 1 || first.right > second.left || second.right > innerWidth)) problems.push('buttons are not side by side inside the page')
        return problems
      })
      if (bad.length) failures.push('question head @' + width + ': ' + bad.join(', '))
    } catch (error) { failures.push('question head @' + width + ': ' + String(error.message).split(String.fromCharCode(10))[0]) }
    await context.close()
  }
}
// Siparişler' summary cards on tablets and phones: no text runs past its card (the İptal card's "N Paket | N Kısmi İptal | N Adet Ürün" line
// used to be cut at 761-1099 px).
async function orderCardsStep() {
  for (const width of [375, 761, 900, 1024, 1050, 1099]) {
    const context = await browser.newContext({ viewport: { width, height: width < 768 ? 812 : 900 }, locale: 'tr-TR', timezoneId: 'Europe/Istanbul', reducedMotion: 'reduce' })
    await context.route(url => !url.href.startsWith(server.origin), route => route.abort())
    const page = await context.newPage()
    await page.clock.setFixedTime(frozenNow)
    await installApiMock(page, { unhandled: new Set() })
    try {
      await visit(page, '/orders', view => view.locator('.rr-metrics > article'))
      await page.evaluate(async () => { await document.fonts.ready; await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))) })
      const bad = await page.evaluate(() => {
        const problems = []
        for (const card of document.querySelectorAll('.rr-metrics > article')) {
          const box = card.getBoundingClientRect()
          for (const el of card.querySelectorAll(':scope > :not(.rv-card-bg):not(.rr-metric-tip) *, :scope > :not(.rv-card-bg):not(.rr-metric-tip)')) {
            const rect = el.getBoundingClientRect()
            if (rect.width && getComputedStyle(el).display !== 'none' && rect.right > box.right + 0.5) problems.push((card.querySelector('small')?.textContent ?? 'card') + ': ' + (el.className && String(el.className).split(' ')[0] || el.tagName.toLowerCase()) + ' +' + (rect.right - box.right).toFixed(1) + 'px')
          }
        }
        return problems
      })
      if (bad.length) failures.push('order cards @' + width + ': ' + [...new Set(bad)].slice(0, 6).join(', '))
    } catch (error) { failures.push('order cards @' + width + ': ' + String(error.message).split(String.fromCharCode(10))[0]) }
    await context.close()
  }
}
// The bell on phones, at 320, 375 and 430 px, in both themes: the four tabs show their whole word beside a count that covers nothing,
// every row's round button and tab is a 44 px target inside the sheet, and an open row's footer is one line (action link, then Kaldır),
// also when the action label is long (the link's text then ends in an ellipsis; Kaldır never drops to a second line).
async function bellFooterStep() {
  for (const theme of ['light', 'dark']) for (const width of [320, 375, 430]) {
    const context = await browser.newContext({ viewport: { width, height: 812 }, locale: 'tr-TR', timezoneId: 'Europe/Istanbul', reducedMotion: 'reduce', hasTouch: true, isMobile: true, colorScheme: theme })
    await context.route(url => !url.href.startsWith(server.origin), route => route.abort())
    const page = await context.newPage()
    await page.clock.setFixedTime(frozenNow)
    await installApiMock(page, { unhandled: new Set() })
    await page.addInitScript(value => { try { localStorage.setItem('ravencia.visualTheme', value) } catch { /* no storage */ } }, theme)
    try {
      await visit(page, '/dashboard', mainArea)
      await page.waitForLoadState('networkidle').catch(() => undefined)
      await settle(page)
      if ((await page.evaluate(() => document.documentElement.dataset.theme)) !== theme) { await page.locator('.rv-topbar-theme').click(); await page.locator(`html[data-theme="${theme}"]`).waitFor() }
      await page.getByRole('button', { name: 'Bildirim geçmişini aç' }).click()
      await page.locator('.rv-notification-open').first().click({ timeout: 10000 })
      await page.locator('.rv-notification-foot').first().waitFor({ timeout: 10000 })
      await settle(page)
      const measure = longLabel => page.evaluate(long => {
        const problems = []
        let cards = 0
        for (const foot of document.querySelectorAll('.rv-notification-foot')) {
          const go = foot.querySelector('.rv-notification-go')
          if (long && go) go.querySelector('span').textContent = 'Siparişlere Git ve Tüm Ayrıntıları İncele'
          const remove = foot.querySelector('.rv-notification-remove')
          const box = foot.getBoundingClientRect()
          const items = [go, remove].filter(Boolean)
          if (!go || !remove) continue
          cards += 1
          const tallest = Math.max(...items.map(item => item.getBoundingClientRect().height))
          const style = getComputedStyle(foot)
          const inner = foot.clientHeight - parseFloat(style.paddingTop) - parseFloat(style.paddingBottom)
          if (inner > tallest + 1) problems.push(`footer wraps (${Math.round(inner)} px for ${Math.round(tallest)} px controls)`)
          for (const item of items) {
            const rect = item.getBoundingClientRect()
            if (rect.right > box.right + 0.5 || rect.left < box.left - 0.5) problems.push(`${item.className.split(' ')[0]} leaves the footer`)
            if (rect.height < 43.5) problems.push(`${item.className.split(' ')[0]} is under 44 px`)
          }
          const label = go.querySelector('span')
          if (long && label.scrollWidth <= label.clientWidth && width <= 375) problems.push('long label neither fits nor is cut')
          const cardBox = foot.closest('.rv-notification-history-item').getBoundingClientRect()
          if (cardBox.bottom - box.bottom > 16) problems.push(`gap under the footer (${Math.round(cardBox.bottom - box.bottom)} px)`)
        }
        const sheet = document.querySelector('.rv-notification-history').getBoundingClientRect()
        const list = document.querySelector('.rv-notification-timeline')
        if (list.scrollWidth > list.clientWidth) problems.push('the list scrolls sideways')
        for (const target of document.querySelectorAll('.rv-notification-mark, .rv-notification-filters > button, .rv-notification-history-heading > button')) {
          const rect = target.getBoundingClientRect()
          if (rect.height < 43.5 || rect.left < sheet.left || rect.right > sheet.right) problems.push(`${target.className || target.textContent} is under 44 px or outside the sheet`)
        }
        for (const tab of document.querySelectorAll('.rv-notification-filters > button')) {
          const [box, word, count] = [tab, tab.querySelector('span'), tab.querySelector('b')].map(part => part?.getBoundingClientRect())
          if (word.left < box.left || word.right > box.right) problems.push(`tab word cut: ${tab.textContent}`)
          if (count && count.bottom > word.top && count.top < word.bottom && count.right > word.left && count.left < word.right) problems.push(`tab count covers its word: ${tab.textContent}`)
        }
        return { problems, cards }
      }, longLabel)
      for (const long of [false, true]) {
        const { problems, cards } = await measure(long)
        if (!cards) failures.push(`bell footer @${width} ${theme}: no card with a footer`)
        for (const problem of [...new Set(problems)]) failures.push(`bell footer @${width} ${theme}${long ? ' (long label)' : ''}: ${problem}`)
      }
    } catch (error) { failures.push(`bell footer @${width} ${theme}: ${String(error.message).split(/\r?\n/)[0]}`) }
    await context.close()
  }
}
try {
  await Promise.all(Array.from({ length: 4 }, worker))
  if (!only) await bellFooterStep()
  if (!only) await badgeStep()
  if (!only) for (const width of [320, 360, 390]) await glideStep(width)
  if (!only) await questionDetailStep()
  if (!only) await questionSyncStripStep()
  if (!only) await questionHeadStep()
  if (!only) await orderCardsStep()
  if (!only) {
    await layerStep('filter sheet', '/orders', page => page.getByRole('button', { name: /^Filtre/ }).first().click(), page => page.getByRole('button', { name: /^Filtrele$/ }).first().click())
    await layerStep('window', '/orders', page => page.getByRole('button', { name: /Detayları Aç/ }).first().click(), page => page.keyboard.press('Escape'))
  }
} finally { await browser.close(); await server.close() }
if (missingFixtures.note()) console.log(missingFixtures.note())
const again = reopened.length ? `; opened again ${reopened.length}: ${reopened.join(', ')}` : ''
console.log(failures.length ? `Smoke failures:\n  ${failures.join('\n  ')}\nsmoke failed: ${failures.length}${again}` : `smoke ok: ${measured.length} routes x ${widths.length} widths${again}`)
process.exitCode = failures.length ? 1 : 0
