// The layout check's own test: four layout bugs found by hand on the live panel (2 Dec 2026) are rebuilt inside a
// real page, each beside a correct twin, and the rule that must catch the bug has to name the bad one and stay quiet on
// the good one. A rule that stops catching them fails every layout run before any screen is measured.
//   1  status ring: inline-grid, text track minmax(0, 1fr), nowrap text slides left over the icon (gap 0)   → K2
//   2  table: a group row laid out on its own grid, its cells off the head's columns                         → K11
//   3  window: three fields fit on one line, the third drops to a line of its own                             → K6
//   4  window: an unstyled native <select> and a plain grey button (not 36 px, radius off the scale)          → K3, K4
//   6  table wrapper (overflow-x: auto) whose table is wider than it, at a desktop width                       → K1
//   5  phone (375 px): a 40 px button is caught; 36 px and 44 px buttons both pass                           → K3

const ring = (state, width) => `<span class="status-ring" data-case="1-${state}" style="display:inline-grid;grid-template-columns:16px minmax(0,1fr);align-items:center;gap:9px;width:${width}px;height:34px;padding:0 10px;border:1px solid currentColor;border-radius:17px">
  <svg width="16" height="16" viewBox="0 0 16 16" aria-hidden="false"><circle cx="8" cy="8" r="6" fill="currentColor"/></svg>
  <span style="white-space:nowrap;justify-self:end">Fatura Gönderilemedi</span></span>`

const table = state => `<table data-case="2-${state}" style="width:600px;border-collapse:collapse;table-layout:fixed">
  <thead><tr><th style="width:50%">Ürün</th><th>Stok</th><th>Fiyat</th></tr></thead>
  <tbody>${state === 'bad'
    ? '<tr style="display:grid;grid-template-columns:1fr 1fr 1fr"><td>Model A</td><td>3</td><td>₺10</td></tr>'
    : '<tr><td colspan="2">Model A</td><td>₺10</td></tr>'}<tr><td>Kırmızı S</td><td>1</td><td>₺10</td></tr></tbody></table>`

const wrapper = (state, inner) => `<div class="rr-tblwrap" data-case="6-${state}" style="width:300px;overflow-x:auto"><div style="width:${inner}px;height:24px">Tablo</div></div>`

const field = label => `<div class="lt-field" style="display:grid;gap:6px"><small>${label}</small><span style="display:block;height:36px;padding:0 12px;line-height:34px;border:1px solid currentColor;border-radius:7px">09:00</span></div>`
const fields = state => `<div class="sync-policy-modal-fields lt-${state}-fields" data-case="3-${state}">${field('Başlangıç')}${field('Bitiş')}${field('Sıklık')}</div>`

const phoneButton = (id, height) => `<button type="button" class="rr-btn" data-case="${id}" style="height:${height}px;min-height:0;border-radius:7px">Kaydet</button>`

export const selfTestHtml = {
  phone: `<div class="lt-fixture" style="display:flex;gap:8px;padding:16px;align-items:flex-start">${phoneButton('5-bad', 40)}${phoneButton('5-good', 36)}${phoneButton('5-good', 44)}</div>`,
  main: `<div class="lt-fixture" style="display:grid;gap:16px;padding:16px">${ring('bad', 110)}${ring('good', 240)}${table('bad')}${table('good')}${wrapper('bad', 620)}${wrapper('good', 280)}</div>`,
  layer: `<div class="rr-layer"><div class="rr-overlay" role="presentation"><div class="rr-modal lt-fixture" role="dialog" aria-label="Düzen öz-testi" style="width:760px;max-width:calc(100vw - 32px)">
    <style>
      .rr-layer .lt-fixture .lt-bad-fields.sync-policy-modal-fields { display: grid !important; grid-template-columns: repeat(auto-fill, minmax(260px, 1fr)) !important; grid-auto-flow: row !important; gap: 12px !important; }
      .rr-layer .lt-fixture .lt-good-fields.sync-policy-modal-fields { display: grid !important; grid-template-columns: none !important; grid-auto-flow: column !important; grid-auto-columns: minmax(0, 1fr) !important; gap: 12px !important; }
    </style>
    <header class="rr-m-head"><div><h2>Düzen Öz-Testi</h2></div></header>
    <div class="rr-m-body" style="display:grid;gap:16px">
      ${fields('bad')}${fields('good')}
      <div data-case="4-bad" style="display:flex;gap:8px;align-items:center"><select style="all:revert"><option>Seçiniz</option></select><button type="button">Gri Düğme</button></div>
      <div data-case="4-good" style="display:flex;gap:8px;align-items:center"><button type="button" class="rr-btn">Kaydet</button><button type="button" class="rr-btn rr-primary">Gönder</button></div>
    </div></div></div></div>`,
}

/** What each case must (bad) and must not (good) produce. */
export const selfTestExpectations = [
  { case: '1', rules: ['K2'], what: 'ikon–yazı boşluğu 0 (inline-grid halka, nowrap yazı sola taşıyor)' },
  { case: '2', rules: ['K11'], what: 'grup satırı hücreleri başlık sütunlarıyla hizasız' },
  { case: '3', rules: ['K6'], what: 'pencerede sığan üç alandan biri alt satıra düşüyor' },
  { case: '6', rules: ['K1'], what: 'tablo sarmalayıcısı yana kayıyor (masaüstü genişliğinde)' },
  { case: '5', rules: ['K3'], what: 'telefonda 40 px düğme yakalanır; 36 ve 44 px geçer' },
  { case: '4', rules: ['K3', 'K4'], what: 'pencerede stilsiz yerel select ve gri düğme (yükseklik ≠ 36, köşe kural dışı)' },
]

/** Compares the findings ({ rule, case }) with the expectations; returns the failures. */
export function judgeSelfTest(findings) {
  const failures = []
  for (const { case: id, rules, what } of selfTestExpectations) {
    for (const rule of rules) {
      if (!findings.some(finding => finding.case === `${id}-bad` && finding.rule === rule)) failures.push(`öz-test ${id} (${what}): ${rule} hatalı örneği yakalamadı`)
      const loud = findings.filter(finding => finding.case === `${id}-good` && finding.rule === rule)
      if (loud.length) failures.push(`öz-test ${id} (${what}): ${rule} doğru örneğe de bulgu verdi: ${loud.map(finding => finding.msg).join('; ')}`)
    }
  }
  return failures
}
