// Brings a page to the still state a person sees before any tool measures it: web fonts loaded, every finite animation
// and transition run to its end (an opening window grows from .9 and fades in over 300 ms, and the panel's tokens keep
// that motion even under prefers-reduced-motion), then two frames drawn. Measuring two frames after a window appeared
// read it at 90 % size or at opacity 0 on a slow runner (Validate 6 Dec 2026: every K15 difference exactly 10 %, and the
// self-test's window cases found nothing), so the result depended on the machine's speed. Endless animations (spinners)
// are left running: they move nothing that is measured.
export async function settle(page) {
  await page.evaluate(settleInPage)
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
