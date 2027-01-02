// K15 durumlar arası sabitlik: Hızlı Stok / Hızlı Fiyat penceresi düzenleme → onay → kaydediliyor → kaydedildi / hata
// durumlarından geçerken (onay, pencerenin üstünde küçük bir iletişim kutusudur) alt çubuk, iki düğme, ilk giriş kutusu, gövde ve pencere dikdörtgenleri ve kaydırma konumu
// değişmez (≤ 0,5 px); düğme sırası da aynı kalır. Kayıt isteği tutulur ki "Kaydediliyor…" ölçülsün.
import { pickBothPrices } from './quick-edit-both.mjs'
import { settle } from './settle.mjs'

export const stabilityTolerance = 0.5
export const stabilityCases = [
  { name: 'stock', button: '.rr-qbtn[title="Stoğu hızlı düzenle"]' },
  { name: 'price', button: '.rr-qbtn[title="Fiyatı hızlı düzenle"]' },
  // "Satış ve Liste Fiyatı": two boxes a cell (the first, the sale price, is the one typed into).
  { name: 'price-both', button: '.rr-qbtn[title="Fiyatı hızlı düzenle"]', prepare: pickBothPrices },
]

const parts = {
  modal: '.rr-modal.rr-qe-modal',
  foot: '.rr-modal.rr-qe-modal > .rr-m-foot',
  text: '.rr-modal.rr-qe-modal > .rr-m-foot .rv-draftbar-text',
  secondary: '.rr-modal.rr-qe-modal > .rr-m-foot .rv-draftbar-actions > .rr-btn:not(.rr-primary)',
  primary: '.rr-modal.rr-qe-modal > .rr-m-foot .rv-draftbar-actions > .rr-btn.rr-primary',
  body: '.rr-modal.rr-qe-modal > .rr-m-body',
  input: '.rr-modal.rr-qe-modal .rr-pc-row input.rr-mx-in',
}

// Kaydet's confirmation: a small dialog over the window; its primary button saves.
const dialogSave = '[role="alertdialog"] .rr-btn.rr-primary'

const measureParts = page => page.evaluate(selectors => {
  const out = {}
  for (const [name, selector] of Object.entries(selectors)) {
    const el = document.querySelector(selector)
    if (!el) { out[name] = null; continue }
    const r = el.getBoundingClientRect()
    out[name] = { x: r.x, y: r.y, w: r.width, h: r.height, ...(name === 'body' ? { scrollTop: el.scrollTop } : {}), ...(name === 'primary' || name === 'secondary' ? { label: el.textContent.trim() } : {}) }
  }
  const actions = document.querySelector('.rr-modal.rr-qe-modal > .rr-m-foot .rv-draftbar-actions')
  out.order = actions ? [...actions.children].map(child => child.classList.contains('rr-primary') ? 'primary' : 'secondary').join(',') : null
  return out
}, parts)

export async function runStability(page, { shots, tag, name, button, prepare, hold }) {
  const states = []
  const take = async label => {
    await settle(page)
    states.push({ label, ...(await measureParts(page)) })
    if (shots) await page.screenshot({ path: `${shots}/${tag}-${name}-${label}.png` })
  }
  // What the window shows right now, in one line: a wait that runs out names its step and this (the report keeps one line, and
  // "locator.waitFor: Timeout 30000ms exceeded" alone named neither the step nor the state it was stuck in).
  const where = () => page.evaluate(() => {
    const text = selector => document.querySelector(selector)?.textContent?.replace(/\s+/g, ' ').trim().slice(0, 80) ?? '-'
    const save = document.querySelector('.rr-modal.rr-qe-modal > .rr-m-foot .rv-draftbar-actions > .rr-btn.rr-primary')
    return `satır "${text('.rr-modal.rr-qe-modal > .rr-m-foot .rv-draftbar-text-foot')}", düğme "${save?.textContent?.trim() ?? '-'}"${save?.disabled ? ' (kapalı)' : ''}, değişiklik ${save?.dataset.count ?? 0}, onay penceresi ${document.querySelector('[role="alertdialog"]') ? 'açık' : 'yok'}`
  }).catch(() => 'durum okunamadı')
  const fail = async (step, error) => new Error(`${step}: ${String(error.message).split(/\r?\n/)[0]} [${await where()}]`)
  const until = async (step, locator) => { try { await locator.waitFor() } catch (error) { throw await fail(step, error) } }
  // The write request stands at the hold. The foot says "Kaydediliyor…" the moment Kaydet is confirmed, but the request leaves a little
  // later (the page reads its token and builds the call first): releasing on the label alone let a late request run past the hold
  // and be answered by the mock as a success, so the failing turn never showed its red line (Validate 18 Dec 2026, twice).
  const caught = async step => {
    let timer
    try { await Promise.race([hold.caught(), new Promise((_, reject) => { timer = setTimeout(() => reject(new Error('kayıt isteği hiç gelmedi')), 15000) })]) } catch (error) { throw await fail(step, error) } finally { clearTimeout(timer) }
  }
  // A typed value is a draft once the save button counts it (data-count); only then is Kaydet pressed.
  const edit = async value => {
    await input.focus(); await input.fill(value); await input.blur()
    await until('taslak sayacı', page.locator(`${parts.primary}[data-count="1"]`))
  }
  // A confirm window ignores what is pressed in its first half second (dialog-surface.tsx, usePressGuard).
  const confirm = async () => { await page.waitForTimeout(600); await page.locator(dialogSave).click() }
  await page.locator(button).first().click()
  const input = page.locator(parts.input).first()
  await until('pencere açılışı (ilk giriş kutusu)', input)
  if (prepare) await prepare(page)
  // On a phone the first focus scrolls the box to the middle (250 ms later, smoothly): let it settle before the states are compared.
  await input.focus(); await page.waitForTimeout(800); await input.blur()
  await take('0-acik')
  await edit('7')
  await take('1-duzenleme')
  await page.locator(parts.primary).click()
  await until('onay penceresi', page.locator(dialogSave))
  await take('2-onay')
  hold.arm('ok')
  await confirm()
  await caught('kayıt isteği (ilk tur)')
  await until('Kaydediliyor durumu (ilk tur)', page.locator(`${parts.primary}:has-text("Kaydediliyor")`))
  await take('3-kaydediliyor')
  hold.release()
  await until('Kaydedildi satırı', page.locator('.rr-modal.rr-qe-modal > .rr-m-foot .rv-draftbar-text-foot.rv-draftbar-ok'))
  await take('4-kaydedildi')
  await edit('9')
  await page.locator(parts.primary).click()
  await until('onay penceresi (hata turu)', page.locator(dialogSave))
  hold.arm('fail')
  await confirm()
  await caught('kayıt isteği (hata turu)')
  await until('Kaydediliyor durumu (hata turu)', page.locator(`${parts.primary}:has-text("Kaydediliyor")`))
  hold.release()
  await until('Hata satırı', page.locator('.rr-modal.rr-qe-modal > .rr-m-foot .rv-draftbar-text-foot.rv-draftbar-warn'))
  await take('5-hata')
  return states
}

/** Compares every state with the editing state; returns the findings and the largest difference. */
export function judgeStability(states, name) {
  const base = states.find(state => state.label === '1-duzenleme')
  const findings = []
  let worst = 0
  for (const state of states) {
    if (state.order !== base.order) findings.push(`${name} ${state.label}: düğme sırası ${base.order} → ${state.order}`)
    for (const part of ['modal', 'foot', 'text', 'secondary', 'primary', 'body', 'input']) {
      const a = base[part]; const b = state[part]
      if (!a || !b) { findings.push(`${name} ${state.label}: ${part} yok`); continue }
      for (const key of ['x', 'y', 'w', 'h']) {
        const diff = Math.abs(a[key] - b[key]); worst = Math.max(worst, diff)
        if (diff > stabilityTolerance) findings.push(`${name} ${part} ${key}: ${state.label} durumunda ${b[key].toFixed(1)}, düzenlemede ${a[key].toFixed(1)} (fark ${diff.toFixed(1)} px)`)
      }
    }
    if (state.body && Math.abs(state.body.scrollTop - base.body.scrollTop) > stabilityTolerance) findings.push(`${name} gövde kaydırma konumu: ${state.label} ${state.body.scrollTop} ≠ ${base.body.scrollTop}`)
  }
  return { findings, worst }
}

/**
 * K17 (rendered replacement of the former quick-edit-scroll vitest test, QA-009): the quick edit window scrolls once, by its body. Nothing inside
 * the body is a scroll box of its own, caps its height or keeps the wheel (a wheel over the colour list was swallowed at its
 * end, so the second section could not be reached), and nothing sticks. Runs inside the page with the window open.
 */
export function singleScrollCheck() {
  const body = document.querySelector('.rr-modal.rr-qe-modal > .rr-m-body')
  if (!body) return ['pencere gövdesi bulunamadı']
  const out = []
  for (const el of body.querySelectorAll('*')) {
    const s = getComputedStyle(el)
    const name = `${el.tagName.toLowerCase()}${typeof el.className === 'string' && el.className.trim() ? `.${el.className.trim().split(/\s+/)[0]}` : ''}`
    // A row that scrolls sideways on purpose (the phone's pill heads) is not a second vertical scroll.
    if (/(auto|scroll)/.test(s.overflowY) && el.scrollHeight > el.clientHeight + 1) out.push(`${name} kendi içinde dikey kayıyor (${el.scrollHeight} > ${el.clientHeight} px)`)
    if (/(auto|scroll)/.test(s.overflowY) && s.maxHeight !== 'none') out.push(`${name} yüksekliği sınırlı bir kaydırma kutusu (max-height ${s.maxHeight})`)
    if (s.overscrollBehaviorY !== 'auto' && /(auto|scroll)/.test(s.overflowY)) out.push(`${name} tekerleği tutuyor (overscroll-behavior ${s.overscrollBehaviorY})`)
    // The matrix's colour column is the one sticky thing (left edge of the sideways-scrolling list).
    if (s.position === 'sticky' && !(false)) out.push(`${name} yapışkan (position: sticky); yalnız pencere alt çubuğu sabit kalır`)
  }
  return [...new Set(out)]
}

/**
 * Holds the next write request of the window until release() and answers it as ok (204) or as a refusal (500). caught() settles
 * once that request has reached the hold: release only after it, or a request that comes later passes the released hold unheld.
 */
export async function installWriteHold(page) {
  let mode = null; let gate = null; let open = () => undefined
  let caught = Promise.resolve(); let markCaught = () => undefined
  await page.route(url => /\/api\/v1\/(variants|channel-offers|inventory)\//.test(url.pathname), async (route, request) => {
    if (request.method() === 'GET' || !mode) return route.fallback()
    const answer = mode; markCaught(); await gate
    return answer === 'fail' ? route.fulfill({ status: 500, contentType: 'application/json', body: JSON.stringify({ title: 'Sunucu hatası', detail: 'Sunucu hatası' }) }) : /\/variants\/bulk-writes$/.test(new URL(request.url()).pathname) ? route.fallback() : route.fulfill({ status: 204 })
  })
  return {
    arm: next => { mode = next; gate = new Promise(done => { open = done }); caught = new Promise(done => { markCaught = done }) },
    caught: () => caught,
    release: () => { open(); mode = null },
  }
}
