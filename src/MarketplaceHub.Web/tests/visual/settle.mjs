// Brings a page to the still state a person sees before any tool measures it: web fonts loaded, every finite animation
// and transition run to its end (an opening window grows from .9 and fades in over 300 ms, and the panel's tokens keep
// that motion even under prefers-reduced-motion), then two frames drawn. Measuring two frames after a window appeared
// read it at 90 % size or at opacity 0 on a slow runner (Validate 6 Dec 2026: every K15 difference exactly 10 %, and the
// self-test's window cases found nothing), so the result depended on the machine's speed. Endless animations (spinners)
// are left running: they move nothing that is measured.
export async function settle(page) {
  await page.evaluate(settleInPage)
  const problem = appFontProblem(await page.evaluate(appFontFaces))
  if (problem) throw new Error(problem)
}

/**
 * A panel below the first screen can wait with its reads until it comes near it (data-waits-near: Genel Bakış, Entegrasyon
 * Durumu). A tool that measures the page as a person sees it scrolls to each such panel, waits for its answers (500 ms without
 * a request) and puts every scroll position back. Fails when a panel still waits or loads after 10 s: its empty state is not measured as if it were full.
 * Call it once the page itself is loaded.
 */
export async function readWaitingPanels(page, limit = 10000) {
  const waiting = page.locator('[data-waits-near]')
  if (!await waiting.count()) return
  const names = (await waiting.locator('h2').allInnerTexts()).join(', ')
  let open = 0
  let quietSince = Date.now()
  const began = () => { open += 1 }
  const ended = () => { open -= 1; quietSince = Date.now() }
  page.on('request', began); page.on('requestfinished', ended); page.on('requestfailed', ended)
  try {
    const start = Date.now()
    await page.evaluate(() => {
      window.__scrolledBefore = [...document.querySelectorAll('*')].filter(element => element.scrollHeight > element.clientHeight).map(element => [element, element.scrollTop])
    })
    while (await waiting.count()) {
      if (Date.now() - start > limit) throw new Error(`the panel "${names}" still waits to be read ${limit} ms after it was scrolled to ([data-waits-near])`)
      await page.evaluate(() => document.querySelector('[data-waits-near]')?.scrollIntoView({ block: 'center', behavior: 'instant' }))
      await page.waitForTimeout(50)
      quietSince = Date.now()
    }
    while (open > 0 || Date.now() - quietSince < 500) {
      if (Date.now() - start > limit) throw new Error(`the panel "${names}" is still loading after ${limit} ms (${open} requests open): it would be measured half-loaded`)
      await page.waitForTimeout(50)
    }
    await page.evaluate(() => {
      for (const [element, top] of window.__scrolledBefore) element.scrollTo({ top, behavior: 'instant' })
      delete window.__scrolledBefore
    })
    await page.waitForTimeout(100)
  } finally { page.off('request', began); page.off('requestfinished', ended); page.off('requestfailed', ended) }
}

/**
 * Waits until the page has finished drawing itself: 500 ms and at least 12 frames in a row without a new or removed element, the
 * main thread idle at the end of them. No open request is not enough: a slow runner still turns the answers into elements for a
 * second after the last one (reports with the CPU slowed 6x: 773 elements at "network idle", 1272 at rest 0.9 s later), and what a
 * tool marks as "already on the page" before that is missed (Validate 51643546986: report cards judged as a part of the bell's panel).
 * Throws when the page never comes to rest: it is not measured half-drawn.
 */
export async function waitForStill(page, limit = 20000) {
  const problem = await page.evaluate(async limit => {
    const count = () => document.querySelectorAll('body *').length
    const idle = () => new Promise(done => requestIdleCallback(() => done()))
    const start = performance.now()
    const first = count()
    let last = first, since = start, frames = 0
    while (performance.now() - start < limit) {
      await new Promise(done => requestAnimationFrame(() => done()))
      if (count() !== last) { last = count(); since = performance.now(); frames = 0; continue }
      frames += 1
      if (frames < 12 || performance.now() - since < 500) continue
      await idle()
      if (count() === last) return ''
    }
    return `the page is still drawing after ${limit} ms (${first} elements at first, ${last} now)`
  }, limit)
  if (problem) throw new Error(problem)
}

/**
 * Waits until an opened layer stands still: no finite animation or transition runs anywhere on the page (the top bar's dim and a
 * backdrop are not inside the window, and start after it), two frames in a row. `lock`: a window is there only when it holds the page
 * (html[data-rv-layer]), which it does an effect after its first frame; the bar's dim starts with that mark (Validate 51655934742:
 * the bar measured before its dim began). After `limit` ms the page is measured as it is, so a mark or a dim that never comes fails the check itself.
 */
export async function waitForLayerAtRest(page, { lock = false, limit = 3000 } = {}) {
  await page.evaluate(async ({ lock, limit }) => {
    const frame = () => new Promise(done => requestAnimationFrame(() => done()))
    const moving = () => document.getAnimations().some(animation => (animation.pending || animation.playState === 'running') && Number.isFinite(animation.effect?.getComputedTiming().endTime ?? Infinity))
    const start = performance.now()
    for (let still = 0; still < 2 && performance.now() - start < limit;) {
      await frame()
      still = moving() || (lock && !document.documentElement.hasAttribute('data-rv-layer')) ? 0 : still + 1
    }
  }, { lock, limit })
}

/** Chromium arguments of every measuring tool (browser.mjs launchChromium): see the comment there. */
export const measureArgs = ['--font-render-hinting=none']

/** Runs inside the page: the panel's own font faces (Inter, public/fonts/inter.css) and whether each one loaded. */
export function appFontFaces() {
  return [...document.fonts].filter(face => face.family.replaceAll('"', '') === 'Inter').map(face => ({ status: face.status }))
}

/**
 * Measurements are only comparable between machines when every one of them lays the text out in the font the panel ships
 * (Inter, served from public/fonts): a runner that fell back to a wider system font moves boxes by pixels and turns
 * edge-of-pixel rules red (Validate, 6-8 Dec 2026). A page that declares no Inter face at all (a bare self-test fixture) has
 * nothing to check; a page that declares it must have a face loaded and none in error.
 */
export function appFontProblem(faces) {
  if (!faces.length) return ''
  const failed = faces.filter(face => face.status === 'error')
  if (failed.length) return `the panel's Inter font failed to load (${failed.length} of ${faces.length} faces in error): measurements would use a fallback font`
  if (!faces.some(face => face.status === 'loaded')) return `the panel's Inter font did not load (faces: ${faces.map(face => face.status).join(', ')}): measurements would use a fallback font`
  return ''
}

/** The same, to run inside the page (page.evaluate(settleInPage)); uses nothing from outside. */
export async function settleInPage() {
  await document.fonts.ready
  const frame = () => new Promise(done => requestAnimationFrame(() => done()))
  // An animation that ends can start another (a window's content reveals after the window): a few rounds.
  for (let round = 0; round < 5; round += 1) {
    const running = document.getAnimations().filter(animation => animation.playState !== 'finished' && Number.isFinite(animation.effect?.getComputedTiming().endTime ?? Infinity))
    if (!running.length) break
    for (const animation of running) { try { animation.finish() } catch { /* an animation removed meanwhile */ } }
    await frame()
  }
  await document.fonts.ready
  await frame(); await frame()
}
