// The layout check's own test: four layout bugs found by hand on the live panel (2 Dec 2026) are rebuilt inside a
// real page, each beside a correct twin, and the rule that must catch the bug has to name the bad one and stay quiet on
// the good one. A rule that stops catching them fails every layout run before any screen is measured.
//   1  status ring: inline-grid, text track minmax(0, 1fr), nowrap text slides left over the icon (gap 0)   → K2
//   2  table: a group row laid out on its own grid, its cells off the head's columns                         → K11
//   3  window: three fields fit on one line, the third drops to a line of its own                             → K6
//   4  window: an unstyled native <select> and a plain grey button (not 36 px, radius off the scale)          → K3, K4
//   6  table wrapper (overflow-x: auto) whose table is wider than it, at a desktop width                       → K1
//   5  phone (375 px): a 40 px button is caught; 36 px and 44 px buttons both pass                           → K3
//   7  segment items inside their own 36 px bar pass; the same buttons on a plain row are caught            → K3
//   8  phone sheet footer: three buttons (first on its own row) pass; two buttons with a dropped one caught  → K6
//   9  API Sağlığı card: a value whose marker stays inside its cell passes; a value past its cell is caught  → K11
//  10  table: a cell past the head's last column is caught; a visibility: hidden cell that still holds its column passes  → K11
//  11  segments named like the panel's (.reports-segmented, .jobs-category-segment): the exemption is measured, not by class name:
//      a 36 px bar passes, the same class on a 44 px bar or on a plain row of small buttons is caught                   → K3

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

// 7: a segment control. Its items (28 px) sit inside the bar's own 36 px frame and are not controls of their own (good);
// the same two buttons on a plain row are 28 px controls (bad).
const segButton = label => `<button type="button" style="height:28px;min-height:0;padding:0 12px;border:1px solid currentColor;border-radius:7px;background:transparent;color:inherit">${label}</button>`
const segment = state => state === 'good'
  ? `<div class="lt-bar" data-case="7-good" style="display:inline-flex;align-items:center;gap:4px;box-sizing:border-box;height:36px;padding:3px;border:1px solid currentColor;border-radius:7px">${segButton('Bugün')}${segButton('Hafta')}</div>`
  : `<div class="lt-bar" data-case="7-bad" style="display:flex;align-items:center;gap:4px">${segButton('Bugün')}${segButton('Hafta')}</div>`

// 8: a phone sheet's footer with three buttons: the first on a row of its own, the other two side by side below it is the
// approved layout (styles/phone-sheets.css); two buttons whose second drops to a row of its own though both fit is a dropped line.
const sheetButton = (label, grow) => `<button type="button" style="${grow};height:36px;min-height:0;padding:0 12px;border:1px solid currentColor;border-radius:7px;background:transparent;color:inherit">${label}</button>`
const sheetFoot = (state, buttons) => `<div class="rr-m-foot" data-case="8-${state}" style="display:flex;flex-wrap:wrap;gap:8px;width:300px;padding:0">${buttons}</div>`

// 9: Entegrasyon Durumu cards on a phone (integrationCardsCheck). Card 1: a value 120 px wide in a 140 px cell whose open marker
// reaches 4 px past the value (scrollWidth 124, still inside the cell: good). Card 2: a one-line value of 200 px in the same cell (bad).
const apiValue = (width, text) => `<div class="rr-mx" style="position:relative;display:flex;align-items:center;gap:6px;width:${width}px;white-space:nowrap"><i style="flex:none;width:6px;height:6px;border-radius:50%;background:currentColor"></i><span>${text}</span><b style="position:absolute;top:0;right:-4px;width:8px;height:8px"></b></div>`
const apiCard = value => `<tr style="display:grid;grid-template-columns:140px 140px"><td data-l="Durum" style="display:block;padding:0">${value}</td><td data-l="Son Okuma" style="display:block;padding:0"><div class="rr-mx" style="display:flex;align-items:center;gap:6px;white-space:nowrap"><i style="flex:none;width:6px;height:6px;border-radius:50%;background:currentColor"></i><span>Dün</span></div></td></tr>`
const apiCards = `<div class="api-health-rr"><table class="rr-mxt"><tbody>${apiCard(apiValue(120, 'Sağlıklı'))}${apiCard(apiValue(140, 'Geride Kalma Sürüyor Uzun Metin'))}</tbody></table></div>`

// 10: K11 on a real table. Bad: the row has a third cell, the head two columns. Good: the middle cell is visibility: hidden (it keeps its column),
// head and row agree.
const table10 = state => state === 'bad'
  ? '<table data-case="10-bad" style="width:600px;border-collapse:collapse;table-layout:fixed"><thead><tr><th>Ürün</th><th>Stok</th></tr></thead><tbody><tr><td>Model A</td><td>3</td><td>₺10</td></tr></tbody></table>'
  : '<table data-case="10-good" style="width:600px;border-collapse:collapse;table-layout:fixed"><thead><tr><th>Ürün</th><th>Stok</th><th>Fiyat</th></tr></thead><tbody><tr><td>Model A</td><td style="visibility:hidden">3</td><td>₺10</td></tr></tbody></table>'

// 11: the panel's segment class names do not exempt on their own. Good: 36 px bar, 28 px items. Bad: 44 px bar with 28 px items; a plain row of 20 px buttons.
const segFrame = 'box-sizing:border-box;padding:3px;border:1px solid currentColor;border-radius:7px;align-items:center;gap:4px'
const segSmall = h => `<button type="button" style="height:${h}px;min-height:0;padding:0 12px;border:1px solid currentColor;border-radius:7px;background:transparent;color:inherit">Bugün</button>`.repeat(2)
const segments11 = `<div class="reports-segmented" data-case="11-good" style="display:inline-flex;height:36px;${segFrame}">${segSmall(28)}</div>
  <div class="reports-segmented" data-case="11-bad" style="display:inline-flex;height:44px;${segFrame}">${segSmall(28)}</div>
  <div class="jobs-category-segment" data-case="11-bad" style="display:flex;gap:4px">${segSmall(20)}</div>`

const phoneButton = (id, height) => `<button type="button" class="rr-btn" data-case="${id}" style="height:${height}px;min-height:0;border-radius:7px">Kaydet</button>`

export const selfTestHtml = {
  phone: `<div class="lt-fixture" style="display:grid;gap:16px;padding:16px"><div style="display:flex;gap:8px;align-items:flex-start">${phoneButton('5-bad', 40)}${phoneButton('5-good', 36)}${phoneButton('5-good', 44)}</div>${sheetFoot('good', `${sheetButton('Vazgeç', 'flex:1 0 100%')}${sheetButton('Sil', 'flex:1 1 0')}${sheetButton('Kaydet', 'flex:1 1 0')}`)}${sheetFoot('bad', `${sheetButton('Vazgeç', 'flex:1 0 100%')}${sheetButton('Kaydet', 'flex:1 1 0')}`)}${apiCards}</div>`,
  main: `<div class="lt-fixture" style="display:grid;gap:16px;padding:16px">${ring('bad', 110)}${ring('good', 240)}${table('bad')}${table('good')}${wrapper('bad', 620)}${wrapper('good', 280)}${segment('good')}${segment('bad')}${table10('bad')}${table10('good')}${segments11}</div>`,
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
  { case: '7', rules: ['K3'], what: '36 px çubuğun içindeki segment düğmeleri (28 px) kontrol sayılmaz; düz satırdaki 28 px düğmeler sayılır' },
  { case: '8', rules: ['K6'], what: 'telefon sayfasının üç düğmeli alt çubuğu (ilk düğme kendi satırında) tasarımdır; iki düğmeden ikincisi sığarken alt satıra düşerse bulgu' },
  { case: '10', rules: ['K11'], what: 'başlığın bittiği yerden sonra gelen hücre bulgu; visibility: hidden olup sütununu koruyan hücre hizayı bozmaz' },
  { case: '11', rules: ['K3'], what: 'segment düğmeleri sınıf adıyla değil ölçümle muaf: 36 px çubuk geçer; aynı sınıf 44 px çubukta ya da düz satırda küçük düğmeyle bulgu' },
  { case: '9', rules: ['K11'], what: 'API Sağlığı kartı: değer ucundaki işaret hücre içinde kalırsa sorun değil (scrollWidth hücreyi aşmaz); değer hücreyi aşarsa bulgu' },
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
