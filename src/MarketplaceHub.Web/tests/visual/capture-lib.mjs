// The page side of the visual captures, shared by capture.mjs (computed styles and screenshot) and style-snapshot.mjs (the
// flat computed-style snapshot): one scenario opened at one width on the mocked API with a frozen clock and no motion.
import { installApiMock } from './api-mock.mjs'
import { frozenNow } from './scenarios.mjs'
import { readWaitingPanels } from './settle.mjs'

export const heights = { 375: 812, 390: 844, 768: 1024, 1024: 768, 1280: 800, 1440: 900, 1920: 1080 }

// Runs in the page: every element in document order with its computed style (interned) and its box.
export function snapshot() {
  const values = new Map()
  const valueList = []
  const vectors = new Map()
  const vectorList = []
  const intern = value => {
    let id = values.get(value)
    if (id === undefined) { id = valueList.length; values.set(value, id); valueList.push(value) }
    return id
  }
  const probe = getComputedStyle(document.documentElement)
  const properties = Array.from({ length: probe.length }, (_, index) => probe.item(index)).filter(name => !name.startsWith('--')).sort()
  const styleId = style => {
    const vector = properties.map(name => intern(style.getPropertyValue(name))).join(',')
    let id = vectors.get(vector)
    if (id === undefined) { id = vectorList.length; vectors.set(vector, id); vectorList.push(vector) }
    return id
  }
  const elements = []
  const walk = (element, path) => {
    const tag = element.tagName.toLowerCase()
    if (['head', 'script', 'style', 'link', 'meta', 'title', 'noscript'].includes(tag)) return
    const rect = element.getBoundingClientRect()
    const before = getComputedStyle(element, '::before')
    const after = getComputedStyle(element, '::after')
    const draws = style => style.content !== 'none' && style.content !== 'normal'
    const className = typeof element.className === 'string' ? element.className : element.getAttribute('class') ?? ''
    elements.push([path, className, styleId(getComputedStyle(element)), [rect.x, rect.y, rect.width, rect.height].map(value => Math.round(value * 10) / 10).join(','), draws(before) ? styleId(before) : -1, draws(after) ? styleId(after) : -1])
    const counts = new Map()
    for (const child of element.children) {
      const childTag = child.tagName.toLowerCase()
      const index = counts.get(childTag) ?? 0
      counts.set(childTag, index + 1)
      walk(child, `${path}>${childTag}${index ? `[${index}]` : ''}`)
    }
  }
  walk(document.documentElement, 'html')
  return { properties, values: valueList, vectors: vectorList, elements, scroll: [document.documentElement.scrollWidth, document.documentElement.scrollHeight] }
}

// Raporlar draws blocks below the first screen a moment after it (src/features/reports/reports-page/Deferred.tsx, a
// waiting box marked data-deferred): a capture waits until none is left, 10 s at most, and fails beyond that.
async function waitForDeferred(page, limit = 10000) {
  const start = Date.now()
  while (await page.locator('[data-deferred]').count()) {
    if (Date.now() - start > limit) throw new Error(`${await page.locator('[data-deferred]').count()} deferred blocks still waiting after ${limit} ms`)
    await page.waitForTimeout(100)
  }
}

export async function settle(page) {
  await page.waitForLoadState('networkidle').catch(() => undefined)
  await page.evaluate(() => document.fonts.ready)
  await waitForDeferred(page)
  let previous = ''
  for (let attempt = 0; attempt < 40; attempt += 1) {
    await page.waitForTimeout(250)
    // Lazy pictures would start loading while the full-page screenshot is taken: load them all now, then wait.
    const current = await page.evaluate(async () => {
      // SMIL animations (the sign-in screen's moving packets) ignore the no-motion style sheet: stop them at their first frame.
      for (const svg of document.querySelectorAll('svg')) if (svg.pauseAnimations) { svg.pauseAnimations(); svg.setCurrentTime(0) }
      for (const image of document.images) if (image.loading === 'lazy') image.loading = 'eager'
      await Promise.all([...document.images].map(image => image.decode().catch(() => undefined)))
      // A scroll made by a step (a click scrolls its target into view) shows the scrollbar for a moment.
      return `${document.body.innerHTML.length}:${document.querySelectorAll('*').length}:${document.querySelectorAll('.is-scrolling, .is-scrollbar-hover').length}`
    })
    if (current === previous && current.endsWith(':0')) return
    previous = current
  }
}

const noMotion = '*,*::before,*::after{animation-duration:0s!important;animation-delay:0s!important;transition:none!important;caret-color:transparent!important}'

/**
 * Opens one scenario at one width in a fresh context (frozen clock, no motion, only the local server reachable), runs its
 * `act` and leaves the page settled with the pointer outside it. The caller reads the page and closes `context`.
 */
export async function openScenario(browser, server, scenario, width, unhandled) {
  const context = await browser.newContext({ viewport: { width, height: heights[width] ?? 900 }, deviceScaleFactor: 1, locale: 'tr-TR', timezoneId: 'Europe/Istanbul', colorScheme: 'light', reducedMotion: 'reduce' })
  try {
    await context.addInitScript(entries => { for (const [key, value] of entries) localStorage.setItem(key, value) }, Object.entries(scenario.storage ?? {}))
    // Nothing leaves the machine: images or logos on other hosts would make the layout depend on the network.
    await context.route(url => !url.href.startsWith(server.origin), route => route.abort())
    const page = await context.newPage()
    await page.clock.setFixedTime(frozenNow)
    await installApiMock(page, { signedIn: scenario.signedIn !== false, unhandled, overrides: scenario.api, me: scenario.me })
    const errors = []
    page.on('pageerror', error => errors.push(String(error)))
    // A scenario's `before` sets the page up ahead of the first request (a failing endpoint, a held answer).
    if (scenario.before) await scenario.before(page)
    await page.goto(server.origin + scenario.path)
    await page.addStyleTag({ content: noMotion })
    await settle(page)
    await readWaitingPanels(page)
    if (scenario.act) await scenario.act(page)
    // The pointer leaves the page, so no :hover style depends on where the last step clicked; a scenario that is about a
    // hover state names the element to rest the pointer on (`hover`, a selector).
    if (scenario.hover) await page.locator(scenario.hover).first().hover({ timeout: scenario.hoverOptional ? 4000 : 30000 }).catch(error => { if (!scenario.hoverOptional) throw error })
    else await page.mouse.move(-10, -10)
    await settle(page)
    // The top bar hides while the page scrolls down and comes back on a scroll up: it is read in its place, whichever way the last step scrolled.
    await page.evaluate(() => document.querySelector('.rv-topbar.is-hidden')?.classList.remove('is-hidden'))
    // A busy machine can lose the page (a chunk that failed to load reloads it): that capture is tried again.
    if (scenario.signedIn !== false && !(await page.$('.app-shell main'))) throw new Error('the signed-in shell did not render')
    return { context, page, errors }
  } catch (error) {
    await context.close()
    throw error
  }
}
