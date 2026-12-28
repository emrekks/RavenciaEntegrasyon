// Windows, the notification panel, the filter sheet and the search opened over a SCROLLED page (phone-sheets.mjs measures at the top of the page only;
// the 16 Dec 2026 bug showed only when the document had scrolled: a layer's lock made <main> a scroll container, the sticky top bar jumped to the page's
// start and the top ~136 px showed the page undimmed). Run for every route by phone-sheets.mjs.
//   with the bar shown (scrolled down, then a little up): the bar's top stays 0, its strip and its first row are dimmed to ONE colour;
//   with the bar slid away (scrolled down): the dim is whole over the top of the page;
//   in both: the page is where it was after the layer closed, and no lock is left behind.
// The Home Screen app path (display-mode standalone: the body is not pinned) and the browser tab path (body pinned) are both measured for the
// notification panel; the other layers run as a Home Screen app. A page that scrolls less than 200 px, or a bar that cannot slide away
// (a sticky table head keeps it shown), is recorded as skipped; a bar that does not slide away or come back without that reason is a failure.

import { waitForLayerAtRest } from './settle.mjs'

const BAR_ROW = 30
// Colour of a pixel column of a PNG at x for each y (decoded in a blank page of the same browser).
async function pixels(browser, png, x, ys) {
  const holder = await browser.newPage()
  try {
    return await holder.evaluate(async ([base64, left, rows]) => {
      const image = new Image(); image.src = `data:image/png;base64,${base64}`; await image.decode()
      const canvas = new OffscreenCanvas(image.width, image.height); const context = canvas.getContext('2d'); context.drawImage(image, 0, 0)
      return rows.map(y => [...context.getImageData(left, y, 1, 1).data].slice(0, 3))
    }, [png.toString('base64'), x, ys])
  } finally { await holder.close() }
}
const distance = (a, b) => a.reduce((sum, value, i) => sum + Math.abs(value - b[i]), 0)
const hex = c => `#${c.map(v => v.toString(16).padStart(2, '0')).join('')}`

function probe() {
  const bar = document.querySelector('.rv-topbar')
  const main = document.querySelector('.app-shell.stitch-shell > main')
  const r = bar?.getBoundingClientRect()
  const inset = document.createElement('div')
  inset.style.cssText = 'position:fixed;top:0;left:0;width:1px;height:env(safe-area-inset-top,0px);visibility:hidden'
  document.body.append(inset); const insetTop = inset.getBoundingClientRect().height; inset.remove()
  return {
    y: Math.round(window.scrollY), max: document.documentElement.scrollHeight - window.innerHeight, insetTop,
    barTop: r ? Math.round(r.top) : null, barHeight: r ? Math.round(r.height) : 0, mark: document.documentElement.getAttribute('data-rv-topbar') ?? '',
    layer: document.documentElement.hasAttribute('data-rv-layer'), stuck: Boolean(document.querySelector('[data-stuck]')),
    mainOverflow: main?.style.overflow ?? '', bodyPosition: document.body.style.position, bodyOverflow: document.body.style.overflow,
  }
}

async function placeState(page, state, max) {
  const down = Math.min(820, Math.floor(max * 0.8))
  await page.evaluate(y => window.scrollTo(0, y), down)
  await page.waitForTimeout(450)
  if (state === 'shown') {
    await page.evaluate(y => window.scrollTo(0, y), down - 60)
    await page.waitForTimeout(700)
    // On a busy machine the bar can still be on its last pixels: waited for (3 s at most); one that stays away is reported by the caller.
    await page.waitForFunction(() => Math.round(document.querySelector('.rv-topbar')?.getBoundingClientRect().top ?? 0) === 0, undefined, { timeout: 3000 }).catch(() => {})
  }
}

const modeSetter = async (context, page) => {
  const client = await context.newCDPSession(page)
  return mode => client.send('Emulation.setEmulatedMedia', { features: [{ name: 'display-mode', value: mode }, { name: 'prefers-reduced-transparency', value: 'no-preference' }, { name: 'prefers-reduced-motion', value: 'no-preference' }] })
}

// What of a route is to be measured: one entry per layer and mode (each has the bar shown and slid away), or none when the page hardly scrolls.
// The entries are independent of each other: every state opens the route anew, so the caller may run them side by side on pages of their own.
export async function scrolledLayerParts({ context, page, load, path, name, width, windowOpener, records }) {
  const setMode = await modeSetter(context, page)
  const layers = [
    { key: 'notification', selector: '.rv-topbar-notification-trigger', index: 0, modes: ['standalone', 'browser'], inBar: true },
    { key: 'search', selector: '.rv-topbar-search', index: 0, modes: ['standalone'], inBar: true },
    { key: 'filter', selector: '.rr-ftoggle, .qf-toggle, .commission-filter-toggle', index: 0, modes: ['standalone'], inBar: false },
    ...(windowOpener ? [{ key: 'window', selector: windowOpener.selector, index: windowOpener.index, modes: ['standalone'], inBar: false }] : []),
  ]
  await load(page, path)
  await setMode('standalone')
  const first = await page.evaluate(probe)
  if (first.max < 200) { records.push({ route: name, size: `${width}`, sig: 'scrolled-layers', opener: '-', skipped: `page scrolls only ${Math.round(first.max)} px`, problems: [] }); return [] }
  return layers.flatMap(layer => layer.modes.map(mode => ({ layer, mode })))
}

export async function checkScrolledLayer({ browser, context, page, load, path, name, width, layer, mode, records, failures }) {
  const setMode = await modeSetter(context, page)
  const report = (state, text) => failures.push(`${name}@${width} scrolled ${layer.key} (${mode === 'standalone' ? 'home screen' : 'tab'}, bar ${state}) -> ${text}`)
  await setMode(mode)
  for (const state of ['shown', 'hidden']) {
    const record = { route: name, size: `${width}`, sig: `scrolled-${layer.key}`, opener: `${mode} ${state}`, problems: [] }
    records.push(record)
    const fail = text => { record.problems.push(text); report(state, text) }
    try {
      await load(page, path)
      await setMode(mode)
      const base = await page.evaluate(probe)
      if (!await page.evaluate(({ selector, index }) => Boolean(document.querySelectorAll(selector)[index]), layer)) { record.skipped = 'no opener'; continue }
      await placeState(page, state, base.max)
      const before = await page.evaluate(probe)
      if (state === 'hidden' && before.mark !== 'hidden') { if (before.stuck) record.skipped = 'bar stays shown (sticky head)'; else fail('the bar did not slide away on scrolling down'); continue }
      if (state === 'shown' && (before.barTop !== 0 || before.mark === 'hidden')) { fail(`the bar did not come back on scrolling up (top ${before.barTop})`); continue }
      // Fully visible under the bar: a button only partly in view is scrolled into view by the focus that goes back to it when the layer closes (not a lock's doing).
      const inView = await page.evaluate(({ selector, index, clear }) => { const r = document.querySelectorAll(selector)[index].getBoundingClientRect(); return r.top >= clear && r.bottom <= innerHeight && r.width > 0 }, { ...layer, clear: state === 'shown' ? before.barHeight : 0 })
      const ys = [Math.max(4, Math.round(before.insetTop / 2) || 10), before.insetTop + BAR_ROW]
      const closed = await pixels(browser, await page.screenshot(), 3, ys)
      await page.evaluate(({ selector, index }) => document.querySelectorAll(selector)[index].click(), layer)
      await page.waitForTimeout(1000)
      // The bell's panel and the search always hold the page: waited for (3 s at most) on a busy machine.
      await waitForLayerAtRest(page, { lock: layer.inBar })
      const open = await page.evaluate(probe)
      if (!open.layer) { if (layer.key !== 'notification' && layer.key !== 'search') { record.skipped = 'the opener took no page lock (no window, or a sheet that does not lock the page: the commission filters)'; continue } fail('the layer did not open'); continue }
      const dimmed = await pixels(browser, await page.screenshot(), 3, ys)
      record.pixels = { closed: closed.map(hex), open: dimmed.map(hex), barTop: open.barTop, mark: open.mark }
      if (state === 'shown') {
        if (open.barTop !== 0) fail(`the top bar left its place (top ${open.barTop}, was 0)`)
        if (distance(dimmed[0], dimmed[1]) > 8) fail(`strip and first row are not one colour (${hex(dimmed[0])} / ${hex(dimmed[1])})`)
      } else if (open.barTop > -open.barHeight + 1) fail(`the slid-away bar came back (top ${open.barTop})`)
      for (const [i, label] of ['strip', 'first row'].entries()) if (distance(dimmed[i], closed[i]) < 6) fail(`the ${label} is not dimmed (${hex(closed[i])} before, ${hex(dimmed[i])} open)`)
      await page.keyboard.press('Escape')
      await page.waitForTimeout(700)
      let after = await page.evaluate(probe)
      if (after.layer) { await page.touchscreen.tap(Math.round(width / 2), before.insetTop + 20); await page.waitForTimeout(700); after = await page.evaluate(probe) }
      if (after.layer) { fail('the layer did not close'); continue }
      if ((inView || layer.inBar) && Math.abs(after.y - before.y) > 1) fail(`the page moved (scrollY ${before.y} before, ${after.y} after closing)`)
      if (after.mainOverflow || after.bodyPosition || after.bodyOverflow) fail(`a lock was left behind (main overflow "${after.mainOverflow}", body position "${after.bodyPosition}", body overflow "${after.bodyOverflow}")`)
    } catch (error) { fail(String(error.message).split(/\r?\n/)[0]) }
  }
}
