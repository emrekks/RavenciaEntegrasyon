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
