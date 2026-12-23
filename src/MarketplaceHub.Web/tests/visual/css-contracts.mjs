// Measured CSS contracts (QA-009, O13): each of these used to be a vitest test that read a stylesheet as TEXT and checked that
// a number or a selector was written in it (orders-table-width.test.ts failed on 6 Dec 2026 for a fraction that changed with the
// table still fitting; focus-and-hit-areas.test.ts passed for tablet/desktop hit-area rules that no browser applies, because
// phone-spacing.css is linked for phones only). A contract here renders the built panel in
// Chromium with the mocked API and measures what the person sees: the box, the computed style, the scroll width.
//
//   node tests/visual/css-contracts.mjs [--dist dist] [--only orders-table,returns-table] [--no-self-test] [--self-test-only]
//
// Every contract has seeded violations (`seeded`): the defect the old test existed for, written back as a stylesheet on top of
// the real one. A run first renders each seeded violation and fails when the contract does NOT catch it (the same discipline as
// layout-selftest.mjs and design-selftest.mjs), then runs the contracts on the panel as built.
import { resolve } from 'node:path'
import { readdirSync, readFileSync } from 'node:fs'
import { launchChromium } from './browser.mjs'
import { startStaticServer } from './server.mjs'
import { installApiMock } from './api-mock.mjs'
import { frozenNow } from './scenarios.mjs'
import { readWaitingPanels, settle } from './settle.mjs'
import { moreContracts } from './css-contracts-more.mjs'
import { labelPrintContract } from './label-print.mjs'
import { labelTwinsContract } from './label-barcode-twins.mjs'

const args = Object.fromEntries(process.argv.slice(2).reduce((pairs, value, index, all) => {
  if (value.startsWith('--')) pairs.push([value.slice(2), all[index + 1] && !all[index + 1].startsWith('--') ? all[index + 1] : 'true'])
  return pairs
}, []))
const root = resolve(import.meta.dirname, '../..')
const distribution = resolve(root, args.dist ?? 'dist')
const only = args.only ? new Set(args.only.split(',')) : null

// ---------------------------------------------------------------------------------------------------------------------------
// Page measurements (they run inside the page: no outer references).

/**
 * The Siparişler / İadeler table: fits its box, cells keep their padding, nothing leaves its cell, the one-line texts stay on one
 * line and the long ones break inside their cell. `mutate` first puts the worst realistic texts into the real rows.
 */
function tableProbe({ kind, fit, minPadding, mutate, selection }) {
  const found = []
  const table = document.querySelector(`main .rr-${kind} table.rr-tbl`)
  if (!table) return { found: ['tablo bulunamadı'], data: null }
  const wrap = table.closest('.rr-tblwrap')
  const px = value => Number.parseFloat(value) || 0
  if (selection) {
    // The selection mode of the page: the table class and the checkbox in front of every order cell.
    table.classList.add('rr-has-select')
    for (const cell of table.querySelectorAll('.rr-ordercell')) if (!cell.querySelector('input.rr-cb')) cell.insertAdjacentHTML('afterbegin', '<input type="checkbox" class="rr-cb" aria-label="Seç">')
  }
  const rows = [...table.querySelectorAll('tbody tr')]
  if (mutate) {
    // Only Siparişler breaks a long tracking number (İadeler keeps every number on one line: its own rule).
    const trackings = kind === 'orders' ? rows.map(row => row.querySelector('.rr-cargocell small.rr-num:not(.rr-shipdate)')).filter(Boolean) : []
    // OrderReferenceRow.tsx: the tracking number is `rr-cargo-long` from 17 characters on.
    if (trackings[0]) { trackings[0].textContent = '7330000000000006'; trackings[0].classList.remove('rr-cargo-long'); trackings[0].dataset.probe = 'short' }
    if (trackings[1]) { trackings[1].textContent = 'TRK-ABCDEFGHIJKLMNOPQRSTUVWXYZ-0123456789'; trackings[1].classList.add('rr-cargo-long'); trackings[1].dataset.probe = 'long' }
    const buyer = rows[0]?.querySelector('.rr-cust b')
    if (buyer) buyer.textContent = 'Muhammed Alparslanoğlu'
    const lines = rows[0]?.querySelectorAll('.rr-pline small:not(.rr-card-only)') ?? []
    if (lines[0]) { lines[0].textContent = 'Barkod: MZ035DYD-B24MZ035DYD-B26MZ035DYD-B24MZ035DYD-B26'; lines[0].dataset.probe = 'code' }
  }
  const container = wrap.clientWidth
  const seven = getComputedStyle(table.querySelector('col.rr-c-price') ?? table).display !== 'none' && Boolean(table.querySelector('col.rr-c-price'))
  const phone = getComputedStyle(table.querySelector('thead th') ?? table).display === 'none' || table.querySelector('thead th')?.getBoundingClientRect().width === 0
  if (fit && wrap.scrollWidth > wrap.clientWidth + 1) found.push(`tablo kutusundan geniş: ${wrap.scrollWidth} px içerik, ${wrap.clientWidth} px kutu (yana kayıyor)`)
  if (document.documentElement.scrollWidth > innerWidth + 1) found.push('sayfa yatay kayıyor')
  const contentRight = cell => cell.getBoundingClientRect().right - px(getComputedStyle(cell).paddingRight)
  // A one-line text may run into the cell's padding, but never closer than 4 px to the cell's edge.
  const cellEdge = cell => cell.getBoundingClientRect().right - 4
  if (!phone) {
    for (const cell of table.querySelectorAll('thead th, tbody tr:first-child td')) {
      if (getComputedStyle(cell).display === 'none') continue
      const style = getComputedStyle(cell)
      if (minPadding && (px(style.paddingLeft) < minPadding || px(style.paddingRight) < minPadding)) found.push(`hücre iç boşluğu ${style.paddingLeft}/${style.paddingRight} < ${minPadding} px (${cell.dataset.l ?? cell.textContent.trim().slice(0, 14)})`)
    }
    for (const row of rows) for (const cell of row.children) {
      if (getComputedStyle(cell).display !== 'table-cell') continue
      if (cell.scrollWidth > cell.clientWidth + 1) found.push(`hücre içeriği hücreyi aşıyor: ${cell.dataset.l ?? '?'} (${cell.scrollWidth} > ${cell.clientWidth} px)`)
    }
  }
  for (const row of rows) {
    // The one-line texts of the order cell and a short tracking number stay on one line and inside the cell.
    for (const line of row.querySelectorAll(kind === 'orders' ? '.rr-ordercell small:not(.rr-buyer-inline), .rr-cargocell small.rr-num:not(.rr-shipdate):not(.rr-cargo-long)' : '.rr-ordercell small')) {
      if (phone) continue
      const cell = line.closest('td')
      const style = getComputedStyle(line)
      if (style.whiteSpace !== 'nowrap') { found.push(`tek satır olması gereken metin sarılabiliyor (${line.textContent.trim().slice(0, 24)}: white-space ${style.whiteSpace})`); continue }
      if (line.getBoundingClientRect().right > cellEdge(cell)) found.push(`tek satır metin hücrenin dışına çıkıyor: "${line.textContent.trim().slice(0, 24)}" (kenara ${(cell.getBoundingClientRect().right - line.getBoundingClientRect().right).toFixed(1)} px kaldı)`)
    }
  }
  // A long tracking number breaks inside its cell; the buyer's words never break inside a word.
  const long = table.querySelector('[data-probe="long"]')
  if (long && !phone) {
    const cell = long.closest('td')
    if (getComputedStyle(long).whiteSpace === 'nowrap') found.push('uzun takip numarası tek satıra zorlanıyor (hücreyi aşar)')
    if (long.getBoundingClientRect().right > cellEdge(cell)) found.push('uzun takip numarası hücrenin dışına çıkıyor')
  }
  const short = table.querySelector('[data-probe="short"]')
  if (short && !phone && short.getClientRects().length !== 1) found.push('16 karakterlik takip numarası tek satırda değil')
  for (const name of phone ? [] : table.querySelectorAll('.rr-cust b')) {
    const style = getComputedStyle(name)
    if (style.overflowWrap !== 'normal' || style.wordBreak !== 'normal') found.push(`alıcı adı kelime içinden bölünebiliyor (overflow-wrap ${style.overflowWrap}, word-break ${style.wordBreak})`)
    break
  }
  // Bilgiler: "Label: value" lines break inside the line (never nowrap, never an ellipsis) and never leave the cell.
  for (const line of table.querySelectorAll('.rr-pline small:not(.rr-card-only)')) {
    const style = getComputedStyle(line)
    if (style.whiteSpace === 'nowrap' || style.textOverflow === 'ellipsis' || style.overflowWrap !== 'anywhere') { found.push(`Bilgiler satırı taşmaya açık (white-space ${style.whiteSpace}, overflow-wrap ${style.overflowWrap}, text-overflow ${style.textOverflow})`); break }
  }
  const code = table.querySelector('[data-probe="code"]')
  if (code) {
    const holder = phone ? code.closest('tr') : code.closest('td')
    const edge = phone ? holder.getBoundingClientRect().right : contentRight(holder)
    if (code.getBoundingClientRect().right > edge + 1) found.push(`uzun kod satırı hücreden ${(code.getBoundingClientRect().right - edge).toFixed(1)} px taşıyor`)
  }
  const widths = {}
  for (const col of table.querySelectorAll('colgroup col')) widths[col.className.replace('rr-c-', '')] = col.getBoundingClientRect().width
  const visible = Object.values(widths).reduce((sum, value) => sum + value, 0)
  if (!phone && fit && Math.abs(visible - container) > 1.5) found.push(`sütunlar tablo kutusunu doldurmuyor: toplam ${visible.toFixed(1)} px, kutu ${container} px`)
  const compactProbe = table.querySelector('.rr-pline .rr-card-only')
  const compact = compactProbe ? getComputedStyle(compactProbe).display : null
  const quantity = table.querySelector('.rr-pline .rr-desk-qty')
  if (kind === 'orders' && !phone && compactProbe && quantity) {
    if (seven && (compact !== 'none' || getComputedStyle(quantity).display !== 'none')) found.push('yedi sütunlu tabloda birim fiyat satırı ürün satırında da çiziliyor')
    if (!seven && (compact === 'none' || getComputedStyle(quantity).display === 'none')) found.push('altı sütunlu tabloda birim fiyat ve adet notu ürün satırına taşınmamış')
  }
  return { found, data: { container, seven, widths, phone } }
}

// ---------------------------------------------------------------------------------------------------------------------------
// Contracts.

const ordersStates = [1262, 1336, 1440, 1536, 1680, 1800, 1830, 1860, 1920].map(width => ({ name: String(width), path: '/orders', width, ready: 'main .rr-orders table.rr-tbl tbody tr' }))
const returnsStates = [
  { name: '1920', path: '/returns', width: 1920, ready: 'main .rr-returns table.rr-tbl tbody tr', fit: true },
  { name: '1920-select', path: '/returns', width: 1920, ready: 'main .rr-returns table.rr-tbl tbody tr', fit: true, selection: true },
  { name: '1262', path: '/returns', width: 1262, ready: 'main .rr-returns table.rr-tbl tbody tr', fit: false },
  { name: '402', path: '/returns', width: 402, touch: true, ready: 'main .rr-returns table.rr-tbl tbody tr', fit: false },
]

const contracts = [
  {
    id: 'orders-table',
    replaces: 'src/styles/components/orders-table-width.test.ts (6 tests), the orders half of rr-components-css.test.ts "return product facts"',
    note: 'Siparişler: yedi sütun 1052 px tablo kutusundan itibaren, altında altı sütun; 8 px hücre boşluğu; tek satır metinler; Bilgiler tavanı; 1560 px üstünde Eylemler payı',
    states: ordersStates.map(state => ({ ...state, fit: true, minPadding: 8, mutate: true })),
    async measure(page, state) {
      const { found, data } = await page.evaluate(tableProbe, { kind: 'orders', fit: state.fit, minPadding: state.minPadding, mutate: state.mutate })
      if (data && !data.phone) {
        // 7 columns exactly while the table box holds the seven-column minimum (940 px of content + 14 paddings of 8 px).
        if (data.seven !== data.container >= 1052) found.push(`sütun sayısı kutuya uymuyor: kutu ${data.container} px, ${data.seven ? 'yedi' : 'altı'} sütun (eşik 1052 px)`)
        if (data.seven && data.container >= 1560) {
          const prod = data.widths.prod
          if (prod < 420 || prod > 540) found.push(`Bilgiler sütunu ${prod.toFixed(0)} px (geniş tabloda 420-540 px olmalı)`)
        }
      }
      return { found, data }
    },
    judge(rows) {
      const found = []
      const sevenRows = rows.filter(row => row.data && row.data.seven)
      const share = (row, column) => row.data.widths[column] / (row.data.container - row.data.widths.prod)
      const below = sevenRows.filter(row => row.data.container < 1560 && row.data.container >= 1400)
      const above = sevenRows.filter(row => row.data.container >= 1560)
      if (below.length && above.length) {
        const low = below.at(-1)
        const high = above.at(-1)
        // 18 Dec: the order column is content-bound (its share shrinks as the table widens), so only price, cargo and invoice keep a constant share; the extra goes to Bilgiler (up to 540 px).
        // From a table box of 1560 px the Actions column takes a little from the Customer column; the other columns keep their share.
        if (!(share(high, 'act') > share(low, 'act') + 0.005)) found.push(`1560 px üstünde Eylemler sütunu pay kazanmıyor (${share(low, 'act').toFixed(3)} -> ${share(high, 'act').toFixed(3)})`)
        if (!(share(high, 'buyer') < share(low, 'buyer') - 0.005)) found.push(`1560 px üstünde Alıcı sütunu pay vermiyor (${share(low, 'buyer').toFixed(3)} -> ${share(high, 'buyer').toFixed(3)})`)
        for (const column of ['price', 'cargo', 'inv']) {
          if (Math.abs(share(high, column) - share(low, column)) > 0.012) found.push(`1560 px geçişinde ${column} sütununun payı değişiyor (${share(low, column).toFixed(3)} -> ${share(high, column).toFixed(3)})`)
        }
      }
      return found
    },
    seeded: [
      { name: 'sipariş sütunu dar: en uzun tek satır hücreden taşar', css: ':root:root:root:root:root main .rr.rr.rr-orders .rr-tbl.rr-tbl col.rr-c-order { width: 120px !important; }', on: ['1262', '1920'], expect: /tek satır metin hücrenin dışına|hücre içeriği hücreyi aşıyor/ },
      { name: 'yedi sütun 980 px kutuda zorlanır: tablo kutuyu aşar', css: 'main .rr-orders .rr-tbl :is(col.rr-c-price, td.rr-price-col, th:nth-child(4)) { display: table-cell !important; } main .rr-orders .rr-tbl col.rr-c-price { display: table-column !important; }', on: ['1262'], expect: /yana kayıyor|sütun sayısı kutuya uymuyor/ },
      { name: 'takip numarası kırılabilir: 16 karakter iki satıra düşer', css: 'main .rr-orders .rr-cargocell small.rr-num { white-space: normal !important; overflow-wrap: anywhere !important; display: block !important; max-width: 60px !important; }', on: ['1262'], expect: /tek satır olması gereken metin sarılabiliyor|16 karakterlik takip numarası tek satırda değil/ },
      { name: 'alıcı sütunu çok dar: ad hücreyi aşar', css: ':root:root:root:root:root main .rr.rr.rr-orders .rr-tbl.rr-tbl col.rr-c-buyer { width: 40px !important; }', on: ['1262'], expect: /hücre içeriği hücreyi aşıyor: Alıcı|yana kayıyor|dolduruyor/ },
      { name: 'Bilgiler tavanı kalkar: sütun 900 px olur', css: ':root:root:root:root:root main .rr.rr.rr-orders .rr-tbl.rr-tbl { --rr-cap: 900px !important; }', on: ['1920'], expect: /Bilgiler sütunu/ },
      { name: 'hücre iç boşluğu 4 px', css: ':root:root:root:root:root main .rr.rr:is(.rr-orders) .rr-tbl.rr-tbl :is(th, td) { padding-inline: 4px !important; }', on: ['1262'], expect: /hücre iç boşluğu/ },
      { name: 'Eylemler payı geri alınır: 1560 px üstünde pay değişmez', css: '@container ordtbl (min-width: 1560px) { main .rr.rr.rr-orders .rr-tbl.rr-tbl.rr-tbl.rr-tbl.rr-tbl.rr-tbl.rr-tbl.rr-tbl { --rr-f-buyer: .169 !important; --rr-f-act: .1 !important; } }', on: ['1830', '1920'], expect: /Eylemler sütunu pay kazanmıyor|Alıcı sütunu pay vermiyor/ },
      { name: 'Bilgiler satırı nowrap: kod satırı hücreden taşar', css: ':root:root:root:root:root main .rr.rr.rr-orders .rr-tbl.rr-tbl .rr-pline small:not(.rr-card-only) { white-space: nowrap !important; overflow-wrap: normal !important; }', on: ['1262'], expect: /Bilgiler satırı taşmaya açık|kod satırı hücreden/ },
      { name: 'yedi sütun eşiği yukarı kayar: 1054 px kutuda altı sütun', css: 'main .rr-orders .rr-tbl col.rr-c-price { display: none !important; }', on: ['1336'], expect: /sütun sayısı kutuya uymuyor/ },
      { name: 'adet notu geniş tabloda da çiziliyor', css: 'main .rr-orders .rr-tbl .rr-pline .rr-desk-qty { display: inline !important; }', on: ['1920'], expect: /yedi sütunlu tabloda birim fiyat/ },
      { name: 'fatura sütunu dar: faturalanacak tutar hücreyi aşar', css: ':root:root:root:root:root main .rr.rr.rr-orders .rr-tbl.rr-tbl col.rr-c-inv { width: 60px !important; }', on: ['1262'], expect: /hücre içeriği hücreyi aşıyor: Fatura|yana kayıyor|dolduruyor/ },
      { name: 'işlemler sütunu dar: düğmeler hücreyi aşar', css: ':root:root:root:root:root main .rr.rr.rr-orders .rr-tbl.rr-tbl col.rr-c-act { width: 40px !important; }', on: ['1262'], expect: /hücre içeriği hücreyi aşıyor: İşlemler|yana kayıyor|dolduruyor/ },
    ],
  },
  {
    id: 'returns-table',
    replaces: 'src/styles/components/returns-table-width.test.ts (all), the returns half of rr-components-css.test.ts "return product facts"',
    note: 'İadeler: 1920 px pencerede (menü sabit, 1638 px tablo) yana kaymaz, seçimli ya da seçimsiz; sipariş sütunu en uzun satırı taşır; Bilgiler kod satırı hücreyi aşmaz',
    states: returnsStates,
    async measure(page, state) {
      return page.evaluate(tableProbe, { kind: 'returns', fit: state.fit, minPadding: 12, mutate: true, selection: state.selection })
    },
    seeded: [
      { name: 'tablo en az 1700 px: 1920 px pencerede yana kayar', css: ':root:root:root:root:root main .rr.rr.rr-returns .rr-tbl.rr-tbl { min-width: 1700px !important; }', on: ['1920'], expect: /yana kayıyor|tablo kutusundan geniş/ },
      { name: 'sipariş sütunu 150 px: tarih satırı sütunu aşar (seçimli)', css: ':root:root:root:root:root main .rr.rr.rr-returns .rr-tbl.rr-tbl col.rr-c-order { width: 150px !important; }', on: ['1920-select'], expect: /tek satır metin hücrenin dışına|hücre içeriği hücreyi aşıyor/ },
      { name: 'Bilgiler satırı nowrap: uzun kod yan sütuna taşar (1920)', css: ':root:root:root:root:root main .rr.rr.rr-returns .rr-tbl.rr-tbl .rr-pline small:not(.rr-card-only) { white-space: nowrap !important; overflow-wrap: normal !important; }', on: ['1920'], expect: /Bilgiler satırı taşmaya açık|kod satırı hücreden/ },
      { name: 'Bilgiler satırı nowrap: uzun kod 402 px kartı aşar (canlıda 1 Kas 2026)', css: 'main .rr.rr .rr-tbl.rr-tbl .rr-pline small:not(.rr-card-only) { white-space: nowrap !important; overflow-wrap: normal !important; }', on: ['402'], expect: /Bilgiler satırı taşmaya açık|kod satırı hücreden|sayfa yatay kayıyor/ },
    ],
  },
  {
    id: 'dashboard-api-table',
    replaces: 'src/features/dashboard/dashboard-sade-css.test.ts (3 tests)',
    note: 'Genel Bakış > Entegrasyon Durumu tablosu: panelinde yukarı aşağı kaymaz; 1025-1279 px arasında sıkı hücre boşluğuyla yana da kaymadan sığar (sıkı boşluk tablonun kendi 11px 12px kuralından sonra gelmeli: kazanan ölçülür)',
    states: [1025, 1100, 1180, 1279, 1280, 1920].map(width => ({ name: String(width), path: '/dashboard', width, ready: '.rr-mxt tbody tr' })),
    async measure(page, state) {
      return page.evaluate(({ width }) => {
        const found = []
        const wrap = document.querySelector('.rr-mxwrap')
        const cell = document.querySelector('.rr-mxt tbody td')
        if (!wrap || !cell) return { found: ['Entegrasyon Durumu tablosu bulunamadı'], data: null }
        const style = getComputedStyle(wrap)
        if (style.overflowY !== 'hidden' || wrap.scrollHeight > wrap.clientHeight + 1) found.push(`panel kendi içinde yukarı aşağı kayıyor (overflow-y ${style.overflowY}, ${wrap.scrollHeight} > ${wrap.clientHeight})`)
        if (wrap.scrollWidth > wrap.clientWidth + 1) found.push(`tablo panelinden geniş: ${wrap.scrollWidth} px içerik, ${wrap.clientWidth} px panel (yana kayıyor)`)
        const right = Number.parseFloat(getComputedStyle(cell).paddingRight)
        const band = width >= 1025 && width <= 1279
        if (band && right > 4.5) found.push(`1025-1279 px arasında hücre sağ boşluğu ${right} px (sıkı 4 px kuralı kazanmıyor)`)
        if (!band && right < 11.5) found.push(`geniş ekranda hücre sağ boşluğu ${right} px (tablonun kendi 12 px kuralı)`)
        const value = document.querySelector('.rr-mxt .rr-mx')
        if (!value) found.push('tabloda mağaza satırı yok (yükleniyor ya da boş hali ölçülüyor)')
        if (band && value && getComputedStyle(value).whiteSpace !== 'normal') found.push('1025-1279 px arasında değerler ikinci satıra geçemiyor')
        return { found, data: { width } }
      }, state)
    },
    seeded: [
      { name: 'sıkı boşluk tablonun kendi kuralından önce kalır (kazanan değişir)', css: '.app-shell main .rr-mxt td { padding: 11px 12px !important; }', on: ['1100'], expect: /sıkı 4 px kuralı kazanmıyor/ },
      { name: 'değerler tek satıra zorlanır ve hücreler genişler: tablo panelden taşar', css: '.app-shell main .rr-mxt td { padding-left: 30px !important; padding-right: 30px !important; } .app-shell main .rr-mxt .rr-mx { white-space: nowrap !important; }', on: ['1025'], expect: /yana kayıyor|değerler ikinci satıra/ },
      { name: 'panel yukarı aşağı kayar', css: '.rr-mxwrap { overflow-y: auto !important; max-height: 120px !important; }', on: ['1920'], expect: /yukarı aşağı kayıyor/ },
    ],
  },
  {
    id: 'focus-and-hit-areas',
    replaces: 'src/styles/focus-and-hit-areas.test.ts: "keyboard focus ring" (3 tests) and the PHONE half of "hit areas" (the tablet/desktop half pinned rules no browser applies: see the report, UX-005 remainder)',
    note: 'Klavye odağı: her iki temada 2 px tam güç halka (--rv-focus-ring), yüzeye göre en az 3:1; bilgi işaretleri ve Genel Bakış kartları halka çizer; küçük işaretlerin telefonda 36 px görünmez isabet alanı vardır',
    states: [
      ...['light', 'dark'].map(theme => ({ name: `ring-${theme}`, path: '/dashboard', width: 1262, theme, ready: '.rr-opcard', kind: 'ring' })),
      ...['light', 'dark'].map(theme => ({ name: `marks-${theme}`, path: '/settings', width: 1262, theme, ready: '.title-hint', kind: 'marks' })),
      { name: 'hit-info-mark', path: '/settings', width: 402, touch: true, ready: '.title-hint', kind: 'hit', selector: 'main .title-hint' },
      { name: 'hit-checkbox', path: '/orders', width: 402, touch: true, ready: 'main .rr-orders table.rr-tbl tbody tr', kind: 'hit', selector: 'main .rr-orders .rr-cb' },
    ],
    async measure(page, state) {
      const found = []
      if (state.kind === 'hit') {
        const result = await page.evaluate(selector => {
          const el = document.querySelector(selector)
          if (!el) return null
          const before = getComputedStyle(el, '::before')
          return { content: before.content, width: Number.parseFloat(before.width), height: Number.parseFloat(before.height), position: before.position, box: el.getBoundingClientRect().width }
        }, state.selector)
        if (!result) found.push(`işaret bulunamadı: ${state.selector}`)
        else {
          if (result.content === 'none' || result.content === 'normal') found.push('telefonda isabet alanı çizilmiyor (::before yok)')
          else if (result.width < 35.5 || result.height < 35.5) found.push(`telefonda isabet alanı ${result.width}x${result.height} px (36 px olmalı)`)
          if (result.content !== 'none' && result.position !== 'absolute') found.push('isabet alanı ::before mutlak konumlu değil (kutuyu büyütür)')
        }
        return { found, data: null }
      }
      // Keyboard modality first (Tab), then focus the control: :focus-visible matches, as for a person using the keyboard.
      await page.keyboard.press('Tab')
      const targets = state.kind === 'ring' ? ['button:not([disabled])', 'a[href]', 'main .rr-opcard'] : ['main button.title-hint, main .title-hint']
      for (const target of targets) {
        await page.evaluate(selector => document.querySelector(selector)?.focus(), target)
        await settle(page)
        const ring = await page.evaluate(selector => {
          const el = document.activeElement
          if (!el || !el.matches(selector)) return null
          const resolve = token => { const probe = document.createElement('span'); probe.style.color = `var(${token})`; document.body.append(probe); const value = getComputedStyle(probe).color; probe.remove(); return value }
          const channels = value => { const match = /^rgba?\(([\d.]+)[ ,]+([\d.]+)[ ,]+([\d.]+)/.exec(value) ?? /^color\(srgb ([\d.]+) ([\d.]+) ([\d.]+)/.exec(value); if (!match) return null; const scale = value.startsWith('color(') ? 255 : 1; return match.slice(1, 4).map(part => Number(part) * scale) }
          const luminance = rgb => { const [r, g, b] = rgb.map(part => { const s = part / 255; return s <= 0.03928 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4 }); return 0.2126 * r + 0.7152 * g + 0.0722 * b }
          const contrast = (a, b) => { const x = channels(a), y = channels(b); if (!x || !y) return null; const [hi, lo] = [luminance(x), luminance(y)].sort((p, q) => q - p); return (hi + 0.05) / (lo + 0.05) }
          const style = getComputedStyle(el)
          const ringColor = resolve('--rv-focus-ring')
          return { visible: el.matches(':focus-visible'), width: style.outlineWidth, style: style.outlineStyle, offset: style.outlineOffset, color: style.outlineColor, ringColor, onSurface: contrast(ringColor, resolve('--rv-color-surface')), onPage: contrast(ringColor, resolve('--rv-color-bg')), label: `${el.tagName.toLowerCase()}.${String(el.className).split(' ')[0]}` }
        }, target)
        if (!ring) { found.push(`odak ${target} üzerine gelmedi`); continue }
        if (!ring.visible) found.push(`${ring.label}: klavye odağı :focus-visible sayılmıyor`)
        if (ring.style !== 'solid' || ring.width !== '2px') found.push(`${ring.label}: odak halkası ${ring.width} ${ring.style} (2 px düz çizgi olmalı)`)
        if (ring.color !== ring.ringColor) found.push(`${ring.label}: odak halkası rengi ${ring.color}, belirteç ${ring.ringColor}`)
        if (ring.onSurface !== null && ring.onSurface < 3) found.push(`${ring.label}: halka yüzeye göre ${ring.onSurface.toFixed(2)}:1 (en az 3:1)`)
        if (ring.onPage !== null && ring.onPage < 3) found.push(`${ring.label}: halka sayfa zeminine göre ${ring.onPage.toFixed(2)}:1 (en az 3:1)`)
      }
      return { found, data: null }
    },
    seeded: [
      { name: 'eski halka: 3 px, birincil rengin %48 karışımı', css: ':where(a, button, input, select, textarea, summary):focus-visible { outline: 3px solid color-mix(in srgb, var(--rv-color-primary) 48%, transparent) !important; }', on: ['ring-light', 'ring-dark'], expect: /odak halkası 3px|odak halkası rengi/ },
      { name: 'bilgi işaretinde halka yok (outline: 0)', css: 'button.title-hint:focus-visible, .title-hint:focus-visible { outline: 0 !important; }', on: ['marks-light'], expect: /odak halkası 0px|odak halkası rengi|odak halkası/ },
      { name: 'Genel Bakış kartında halka yok', css: '.rr-opcard:focus-visible { outline: none !important; }', on: ['ring-light'], expect: /rr-opcard: odak halkası/ },
      { name: 'halka yüzeyden ayırt edilmiyor (3:1 altı)', css: ':root { --rv-focus-ring: var(--rv-color-surface) !important; }', on: ['ring-dark'], expect: /yüzeye göre/ },
      { name: 'telefonda isabet alanı 20 px', css: 'main .title-hint::before { width: 20px !important; height: 20px !important; }', on: ['hit-info-mark'], expect: /isabet alanı 20x20/ },
      { name: 'telefonda onay kutusu isabet alanı kalkar', css: 'main .rr-cb::before { content: none !important; }', on: ['hit-checkbox'], expect: /isabet alanı çizilmiyor/ },
    ],
  },
  {
    id: 'strips-phone',
    replaces: 'src/styles/segments-strips.test.ts (both tests)',
    note: 'Telefonda yana kayan şeritler dikey taşmayı kapatır, sayfaya kaydırma zinciri kurmaz ve parmağı sayfadan almaz (touch-action yok); yana kaymayan ızgara kurala girmez',
    states: [402, 768].map(width => ({ name: String(width), path: '/dashboard', width, touch: true, ready: '.rr-seg' })),
    async measure(page) {
      return page.evaluate(() => {
        const found = []
        const strip = document.querySelector('.rr-seg')
        const grid = document.querySelector('.rr-kgrid')
        if (!strip || !grid) return { found: ['şerit ya da ızgara bulunamadı'], data: null }
        const s = getComputedStyle(strip)
        if (s.overflowY !== 'hidden') found.push(`şerit dikey taşmayı kapatmıyor (overflow-y ${s.overflowY})`)
        if (s.overscrollBehaviorX !== 'contain') found.push(`şerit sayfaya kaydırma zinciri kuruyor (overscroll-behavior-x ${s.overscrollBehaviorX})`)
        if (s.touchAction !== 'auto') found.push(`şerit parmağı sayfadan alıyor (touch-action ${s.touchAction})`)
        const g = getComputedStyle(grid)
        if (g.overflowY !== 'visible' || g.overscrollBehaviorX !== 'auto') found.push(`yana kaymayan ızgara şerit kuralına girmiş (overflow-y ${g.overflowY}, overscroll-behavior-x ${g.overscrollBehaviorX})`)
        return { found, data: null }
      })
    },
    seeded: [
      { name: 'şeride touch-action: pan-x verilir', css: 'html body .rr-seg { touch-action: pan-x !important; }', on: ['402'], expect: /touch-action pan-x/ },
      { name: 'şerit kuralı kalkar: dikey taşma ve zincir geri gelir', css: 'html body .rr-seg { overflow-y: visible !important; overscroll-behavior-x: auto !important; }', on: ['402'], expect: /dikey taşmayı kapatmıyor|zinciri kuruyor/ },
      { name: 'ızgara şerit kuralına alınır', css: 'html body .rr-kgrid { overflow-y: hidden !important; overscroll-behavior-x: contain !important; }', on: ['402'], expect: /ızgara şerit kuralına girmiş/ },
    ],
  },
  {
    id: 'cargo-icon-size',
    replaces: 'src/styles/cargo-provider-icon.test.ts (both tests; the order/return card rules of orders-responsive.css name the old .order-reference-row, which no screen renders any more)',
    note: 'Kargo işareti (img.cargo-provider-icon) hiçbir bağlamda doğal boyutuyla çizilmez (Faturalar listesi ve fatura ayrıntı penceresi): geniş, uzun ve dev bir resim 120x34 px kutusuna sığar',
    states: [
      ...[1920, 1262, 800, 402].map(width => ({ name: String(width), path: '/invoices', width, touch: width < 761, ready: '.invoice-reference-row' })),
      ...[1262, 402].map(width => ({ name: `detail-${width}`, path: '/invoices', width, touch: width < 761, ready: '.invoice-reference-row', open: true })),
    ],
    async measure(page, state) {
      if (state.open) {
        await page.getByRole('button', { name: /Detayları Aç/ }).first().click()
        await page.locator('.invoice-detail-modal .invoice-detail-summary').first().waitFor({ timeout: 10000 })
        await settle(page)
      }
      const wide = `data:image/svg+xml,${encodeURIComponent('<svg xmlns="http://www.w3.org/2000/svg" width="3000" height="200"><rect width="3000" height="200" fill="red"/></svg>')}`
      const tall = `data:image/svg+xml,${encodeURIComponent('<svg xmlns="http://www.w3.org/2000/svg" width="200" height="3000"><rect width="200" height="3000" fill="red"/></svg>')}`
      const huge = `data:image/svg+xml,${encodeURIComponent('<svg xmlns="http://www.w3.org/2000/svg" width="3000" height="3000"><rect width="3000" height="3000" fill="red"/></svg>')}`
      return page.evaluate(async ({ sources, open }) => {
        const found = []
        const parents = [...new Set([...document.querySelectorAll(open ? '.invoice-detail-modal .cargo-provider-icon' : 'main .cargo-provider-icon')].map(el => el.parentElement))]
        if (!parents.length) return { found: [open ? 'fatura ayrıntı penceresinde kargo işareti bulunamadı' : 'kargo işareti bulunamadı'], data: null }
        for (const parent of parents.slice(0, 3)) {
          for (const [name, source] of Object.entries(sources)) {
            const image = new Image()
            image.className = 'cargo-provider-icon'
            image.alt = ''
            image.src = source
            parent.append(image)
            await image.decode().catch(() => undefined)
            const box = image.getBoundingClientRect()
            if (box.width > 120.5 || box.height > 34.5) found.push(`${name} resim ${box.width.toFixed(0)}x${box.height.toFixed(0)} px çiziliyor (${parent.className.split(' ')[0] || parent.tagName.toLowerCase()} içinde; en çok 120x34)`)
            image.remove()
          }
        }
        return { found, data: null }
      }, { sources: { geniş: wide, uzun: tall, dev: huge }, open: Boolean(state.open) })
    },
    seeded: [
      { name: 'yükseklik sınırı kalkar (max-height: none)', css: 'main img.cargo-provider-icon { max-height: none !important; max-width: none !important; width: auto !important; height: auto !important; }', on: ['1262', '402'], expect: /resim \d+x\d+ px çiziliyor/ },
      { name: 'yalnız yükseklik serbest (height: auto, max-height yok)', css: 'main img.cargo-provider-icon { max-height: none !important; height: auto !important; }', on: ['1920'], expect: /resim \d+x\d+ px çiziliyor/ },
      { name: 'fatura ayrıntı penceresinde sınır kalkar', css: '.invoice-detail-modal img.cargo-provider-icon { max-height: none !important; max-width: none !important; width: auto !important; height: auto !important; }', on: ['detail-1262', 'detail-402'], expect: /resim \d+x\d+ px çiziliyor/ },
    ],
  },
  {
    id: 'orders-cards',
    replaces: 'src/features/marketplace/orders-sade-css.test.ts: "order cards on phones and tablets (W-F12)" and the CSS half of "order cards on phones open their detail from a button" (its TSX half stays)',
    note: 'Telefon ve tablet kartlarında geciken sevkiyat satırı görünür; "Detayları Aç" düğmesi yalnız telefonda çizilir',
    states: [402, 800, 1024, 1262].map(width => ({ name: String(width), path: '/orders', width, touch: width < 761, ready: 'main .rr-orders table.rr-tbl tbody tr' })),
    async measure(page, state) {
      return page.evaluate(({ width }) => {
        const found = []
        const late = [...document.querySelectorAll('.rr-ordercell > div > small.rr-due.is-late')]
        if (!late.length) found.push('geciken sevkiyat satırı bulunamadı (fixture)')
        if (width <= 1024) for (const line of late) { const box = line.getBoundingClientRect(); if (getComputedStyle(line).display === 'none' || box.height < 8 || box.width < 8) { found.push('kartta geciken sevkiyat satırı gizli'); break } }
        const buttons = [...document.querySelectorAll('.rr-btn.rr-detail-open')]
        if (!buttons.length) found.push('Detayları Aç düğmesi bulunamadı')
        for (const button of buttons) {
          const shown = getComputedStyle(button).display !== 'none' && button.getBoundingClientRect().width > 0
          if (width <= 760 && !shown) { found.push('telefonda Detayları Aç düğmesi çizilmiyor'); break }
          if (width > 760 && shown) { found.push(`${width} px genişlikte Detayları Aç düğmesi çiziliyor (yalnız telefonda olmalı)`); break }
        }
        return { found, data: null }
      }, state)
    },
    seeded: [
      { name: 'kart satırları toptan gizlenir: geciken satır da kaybolur', css: 'main .rr-ordercell > div > small { display: none !important; }', on: ['402', '800'], expect: /geciken sevkiyat satırı gizli/ },
      { name: 'Detayları Aç düğmesi masaüstünde de çizilir', css: 'main .rr-btn.rr-detail-open { display: inline-flex !important; }', on: ['1262'], expect: /yalnız telefonda olmalı/ },
      { name: 'Detayları Aç düğmesi telefonda gizlenir', css: 'main .rr-btn.rr-detail-open { display: none !important; }', on: ['402'], expect: /telefonda Detayları Aç düğmesi çizilmiyor/ },
    ],
  },
  {
    id: 'notification-read-style',
    replaces: 'src/app/notification-read-style.test.ts (all 4 tests)',
    note: 'Okunmuş bildirim kayıtları geri çekilir: başlık hafif ve sönük, metin ve künye daha yumuşak (renk belirteçleriyle); okunmuş hata soluk kenar tutar ve bağlantısı kırmızı olmaz; uyarının kendi renginde kenarı vardır; satır opacity ile soldurulmaz',
    states: [{ name: '1262', path: '/dashboard', width: 1262, ready: '.rr-opgrid' }, { name: '402', path: '/dashboard', width: 402, touch: true, ready: '.rr-opgrid' }],
    async measure(page) {
      await page.getByRole('button', { name: 'Bildirim geçmişini aç' }).click()
      await page.locator('.rv-notification-history-item').first().waitFor({ timeout: 10000 })
      await settle(page)
      // The fixture's error and warning records are unread: they are marked read the way the app marks them (the class), to measure
      // their read look; the unread look of the warning is taken first. The colour transition runs to its end before measuring.
      const warningUnread = await page.evaluate(() => {
        const items = [...document.querySelectorAll('.rv-notification-history-item')]
        const warning = items.find(item => item.classList.contains('is-warning'))
        const unread = warning ? getComputedStyle(warning).boxShadow : ''
        for (const item of items) if (item.classList.contains('is-error') || item.classList.contains('is-warning')) item.classList.add('is-read')
        return unread
      })
      await settle(page)
      return page.evaluate(warningUnread => {
        const found = []
        const resolve = value => { const probe = document.createElement('span'); probe.style.color = value; document.body.append(probe); const color = getComputedStyle(probe).color; probe.remove(); return color }
        const items = [...document.querySelectorAll('.rv-notification-history-item')]
        const error = items.find(item => item.classList.contains('is-error'))
        const warning = items.find(item => item.classList.contains('is-warning'))
        const read = items.filter(item => item.classList.contains('is-read'))
        if (!read.length || !error || !warning) return { found: ['okunmuş/hata/uyarı bildirim kaydı bulunamadı (fixture)'], data: null }
        const muted = resolve('var(--rv-color-muted)')
        const subtle = resolve('var(--rv-color-subtle)')
        const link = resolve('var(--rv-color-primary-text)')
        for (const item of read) {
          const title = item.querySelector('.rv-notification-title')
          const text = item.querySelector('.rv-notification-text')
          const meta = item.querySelector('.rv-notification-meta')
          if (title && (getComputedStyle(title).fontWeight !== '500' || getComputedStyle(title).color !== muted)) found.push(`okunmuş başlık ${getComputedStyle(title).fontWeight} ${getComputedStyle(title).color} (500 ve sönük renk olmalı)`)
          if (text && getComputedStyle(text).color !== subtle) found.push('okunmuş bildirim metni yumuşak renkte değil')
          if (meta && getComputedStyle(meta).color !== subtle) found.push('okunmuş bildirim künyesi yumuşak renkte değil')
          if (getComputedStyle(item).opacity !== '1') found.push(`okunmuş satır opacity ${getComputedStyle(item).opacity} ile soldurulmuş (yalnız logo kutusu solar)`)
        }
        const faint = tone => resolve(`color-mix(in srgb, var(--rv-color-${tone}) 35%, transparent)`)
        if (!getComputedStyle(error).boxShadow.includes(faint('danger'))) found.push('okunmuş hata soluk kenarını (%35 tehlike) tutmuyor')
        const go = error.querySelector('.rv-notification-go')
        if (go && getComputedStyle(go).color !== link) found.push('okunmuş hatanın eylem bağlantısı birincil metin renginde değil (kırmızı olmamalı)')
        if (!getComputedStyle(warning).boxShadow.includes(faint('warning'))) found.push('okunmuş uyarı soluk kenarını (%35 uyarı) tutmuyor')
        if (!warningUnread.includes(resolve('var(--rv-color-warning)')) || !warningUnread.includes('3px')) found.push('okunmamış uyarının kendi renginde 3 px kenarı yok')
        return { found, data: null }
      }, warningUnread)
    },
    seeded: [
      { name: 'okunmuş satır opacity ile soldurulur', css: '.rv-notification-history-item.is-read { opacity: .5 !important; }', on: ['1262'], expect: /opacity/ },
      { name: 'okunmuş başlık kalın ve parlak', css: '.rv-notification-history-item.is-read .rv-notification-title { font-weight: 700 !important; color: red !important; }', on: ['1262'], expect: /okunmuş başlık/ },
      { name: 'okunmuş hatanın bağlantısı kırmızı', css: '.rv-notification-history-item.is-read .rv-notification-go { color: red !important; }', on: ['402'], expect: /eylem bağlantısı/ },
      { name: 'uyarının kenarı kalkar', css: '.rv-notification-history-item.is-warning { box-shadow: none !important; }', on: ['1262'], expect: /uyarı soluk kenarını|3 px kenarı yok/ },
    ],
  },
  {
    id: 'quick-edit-window',
    replaces: 'src/features/catalog/products/quick-edit-apply-row.test.ts (both tests) and quick-edit-scroll.test.ts (all 5 tests)',
    note: 'Hızlı Stok / Hızlı Fiyat penceresi (renk kartları): 761 px üstünde Uygula satırı Uygula alanların hemen ardından, kapsam notu sonda ve KIRPILMAZ (sığmazsa yalnız not ikinci satıra iner); stok seçici en az 150 px verir; seçim varken yüzen işlem çubuğu alt çubuğun 8 px üstünde, bilgisayarda tek satır; pencere yalnız gövdesiyle kayar (kart listesi kayan kutu değil, yapışan öğe yok); her renk bir kart, kartlar eşit genişlikte, satır dokunma yüksekliği telefonda 44 px üstü, kutu telefonda 40 px ve 16 px yazı, PC de 36 px; yatay taşma yok',
    states: [
      ...[['1280', 1280, 'Stoğu hızlı düzenle'], ['1280-price', 1280, 'Fiyatı hızlı düzenle'], ['800', 800, 'Stoğu hızlı düzenle'], ['761', 761, 'Stoğu hızlı düzenle']].map(([name, width, title]) => ({ name, path: '/products', width, ready: '.rr-qbtn', title })),
      ...[['402', 402], ['414', 414]].map(([name, width]) => ({ name, path: '/products', width, touch: true, ready: '.rr-qbtn', title: 'Stoğu hızlı düzenle' })),
    ],
    async measure(page, state) {
      await page.waitForTimeout(800)
      await page.locator(`.rr-qbtn[title="${state.title}"]`).first().click()
      await page.locator('.rr-modal.rr-qe-modal .rr-pc-grid').first().waitFor({ timeout: 10000 })
      // The value row is drawn into the window footer while two or more variants are selected (18 Dec 2026): "Tümü" selects them all.
      await page.locator('.rr-modal.rr-qe-modal .rr-pc-chip-all').first().click()
      await page.locator('.rr-modal.rr-qe-modal .rr-qe-bar').waitFor({ timeout: 10000 })
      await page.waitForTimeout(450)
      await settle(page)
      return page.evaluate(({ width }) => {
        const found = []
        const modal = document.querySelector('.rr-modal.rr-qe-modal')
        const list = modal.querySelector('.rr-pc-grid')
        const style = element => getComputedStyle(element)
        if (/^(auto|scroll)$/.test(style(list).overflowY) || style(list).maxHeight !== 'none' || list.scrollHeight > list.clientHeight + 1) found.push(`kart listesi kendi kayan kutusu olmuş (overflow-y ${style(list).overflowY}, max-height ${style(list).maxHeight})`)
        for (const element of modal.querySelectorAll('*')) if (style(element).position === 'sticky' && !element.classList.contains('rr-qe-bar')) { found.push(`pencerede yapışan öğe var (${String(element.className).split(' ')[0]}): yalnız alt çubuk ve yüzen işlem çubuğu sabit olmalı`); break }
        const barEl = modal.querySelector('.rr-qe-bar'); const foot = modal.querySelector('.rr-m-foot')
        if (!barEl) found.push('seçim varken işlem satırı yok')
        else if (foot && !foot.contains(barEl)) found.push('işlem satırı pencere altbilgisinin içinde değil')
        const cards = [...modal.querySelectorAll('.rr-pc-card')]
        const widths = [...new Set(cards.map(card => Math.round(card.getBoundingClientRect().width * 10) / 10))]
        if (!cards.length || widths.length > 1) found.push(`kartlar eşit genişlikte değil (${widths.join(', ')})`)
        const row = modal.querySelector('.rr-qe-applyrow')
        const apply = modal.querySelector('.rr-qe-apply')
        const scope = modal.querySelector('.rr-qe-scope')
        if (width >= 761) {
          if (!row || !apply || !scope) return { found: [...found, 'Uygula satırı bulunamadı'], data: null }
          const fields = [...row.children].filter(child => child !== apply && child !== scope)
          const lastField = Math.max(0, ...fields.map(child => child.getBoundingClientRect().right))
          if (apply.getBoundingClientRect().left < lastField - 1 && apply.getBoundingClientRect().top === fields[0].getBoundingClientRect().top) found.push('Uygula alanların hemen ardından değil')
          if (scope.scrollWidth > scope.clientWidth + 1 || style(scope).overflow === 'hidden') found.push('kapsam notu kırpılıyor (tam görünmeli)')
          const stock = modal.querySelector('.rr-qe-f200')
          if (stock && stock.getBoundingClientRect().width < 149.5) found.push(`stok seçici ${stock.getBoundingClientRect().width.toFixed(0)} px (en az 150 px)`)
          const tops = [...row.children].filter(child => child.getBoundingClientRect().height).map(child => Math.round(child.getBoundingClientRect().bottom / 20))
          if (width >= 1280 && new Set(tops).size > 1) found.push('işlem çubuğu tek satır değil (bilgisayarda alanlar, Uygula ve Seçimi Temizle tek satırda)')
          const box = modal.querySelector('.rr-pc-row input.rr-mx-in')
          if (box && box.getBoundingClientRect().height !== 36) found.push(`PC kutusu ${box.getBoundingClientRect().height} px (36 olmalı)`)
        } else {
          const rowEl = modal.querySelector('.rr-pc-row')
          const input = rowEl?.querySelector('.rr-mx-in')
          if (!rowEl || !input) return { found: [...found, 'telefon satırı bulunamadı'], data: null }
          const box = style(input)
          if (box.height !== '40px' || box.fontSize !== '16px' || box.textAlign !== 'right') found.push(`telefon kutusu uygun değil (yükseklik ${box.height}, yazı ${box.fontSize}, hizalama ${box.textAlign})`)
          if (rowEl.getBoundingClientRect().height < 44) found.push(`telefon satırı ${rowEl.getBoundingClientRect().height} px (dokunma alanı en az 44)`)
          const chips = modal.querySelector('.rr-pc-chips')
          if (!chips || style(chips).overflowX !== 'auto' || style(chips).flexWrap !== 'nowrap') found.push('hap şeridi tek satır yana kayan değil')
          if (modal.scrollWidth > modal.clientWidth || document.documentElement.scrollWidth > innerWidth) found.push('yatay taşma var')
        }
        return { found, data: null }
      }, state)
    },
    seeded: [
      { name: 'kapsam notu kırpılır', css: '.rr-qe-scope { overflow: hidden !important; max-width: 40px !important; text-overflow: ellipsis !important; }', on: ['1280'], expect: /kapsam notu kırpılıyor/ },
      { name: 'stok seçici 150 px vermez', css: '.rr-qe-f200 { min-width: 0 !important; width: 60px !important; flex: 0 1 60px !important; }', on: ['761'], expect: /stok seçici/ },
      { name: 'kart listesi kayan kutu olur (tekerlek listenin sonunda yutulur)', css: '.rr-pc-grid { overflow-y: auto !important; max-height: 120px !important; overscroll-behavior: contain !important; }', on: ['1280', '402'], expect: /kart listesi kendi kayan kutusu/ },
      { name: 'kart başlığı yapışır', css: '.rr-pc-head { position: sticky !important; top: 0 !important; }', on: ['1280'], expect: /yapışan öğe/ },
      { name: 'telefonda kutu 36 px, değer 14 px', css: '.rr-mx-in { height: 36px !important; font-size: 14px !important; }', on: ['402'], expect: /telefon kutusu uygun değil/ },
      { name: 'telefonda satır 40 px', css: '.rr-pc-row { min-height: 0 !important; height: 40px !important; }', on: ['402'], expect: /dokunma alanı/ },
      { name: 'telefonda hap şeridi alta sarılır', css: '.rr-pc-chips { flex-wrap: wrap !important; overflow-x: visible !important; }', on: ['402'], expect: /hap şeridi/ },
    ],
  },
  {
    id: 'hit-areas-desktop',
    known: 'UX-005 kalanı: phone-spacing.css yalnız telefona bağlı (vite.config.ts), @media (min-width: 761px) isabet alanı kuralları hiçbir tarayıcıda uygulanmıyor',
    replaces: 'the tablet/desktop half of the former src/styles/focus-and-hit-areas.test.ts, which pinned the rules\' text and passed while no browser applied them',
    note: 'Tablet ve bilgisayarda küçük işaretlerin (bilgi işareti, onay kutusu, kopyala düğmesi) fareyle 24 px görünmez isabet alanı olmalı (tasarım amacı). Bugünkü gerçek durum: yok. Bilinen bulgu; düzeltilince "known" işareti kalkar ve sözleşme bloklayıcı olur.',
    states: [
      { name: 'info-mark-1262', path: '/settings', width: 1262, ready: '.title-hint', selector: 'main .title-hint' },
      { name: 'checkbox-1262', path: '/orders', width: 1262, ready: 'main .rr-orders table.rr-tbl tbody tr', selector: 'main .rr-orders .rr-cb' },
      { name: 'info-mark-800', path: '/settings', width: 800, ready: '.title-hint', selector: 'main .title-hint' },
    ],
    async measure(page, state) {
      const result = await page.evaluate(selector => {
        const el = document.querySelector(selector)
        if (!el) return null
        const before = getComputedStyle(el, '::before')
        return { content: before.content, width: Number.parseFloat(before.width), height: Number.parseFloat(before.height) }
      }, state.selector)
      if (!result) return { found: [`işaret bulunamadı: ${state.selector}`], data: null }
      const drawn = result.content !== 'none' && result.content !== 'normal'
      return { found: !drawn || result.width < 23.5 || result.height < 23.5 ? [`fareyle isabet alanı yok ya da 24 px altında (::before ${drawn ? `${result.width}x${result.height}` : 'çizilmiyor'})`] : [], data: null }
    },
  },
  {
    id: 'mapping-window-layer',
    replaces: 'src/features/catalog/missing-value-mapping-layer.test.ts',
    note: '"Şimdi eşle" penceresinin arka planı pencereler (--rv-z-modal) ile bildirimler (--rv-z-toast) arasındadır: bildirimi örtmez',
    states: [{ name: '1262', path: '/dashboard', width: 1262, ready: '.rr-opgrid' }],
    async measure(page) {
      const asset = readdirSync(resolve(distribution, 'assets')).find(name => name.endsWith('.css') && /\.missing-value-mapping-backdrop\{[^}]*z-index/.test(readFileSync(resolve(distribution, 'assets', name), 'utf8')))
      if (!asset) return { found: ['missing-value-mapping stil dosyası yapıda bulunamadı'], data: null }
      return page.evaluate(async href => {
        const found = []
        await new Promise(done => { const link = document.createElement('link'); link.rel = 'stylesheet'; link.href = href; link.onload = done; link.onerror = done; document.head.append(link) })
        const backdrop = document.createElement('div')
        backdrop.className = 'missing-value-mapping-backdrop'
        document.body.append(backdrop)
        const z = Number(getComputedStyle(backdrop).zIndex)
        const root = getComputedStyle(document.documentElement)
        const modal = Number(root.getPropertyValue('--rv-z-modal'))
        const toast = Number(root.getPropertyValue('--rv-z-toast'))
        backdrop.remove()
        if (!(z > modal)) found.push(`arka plan z-index ${z}, pencerelerin (${modal}) üstünde değil`)
        if (!(z < toast)) found.push(`arka plan z-index ${z}, bildirimleri (${toast}) örtüyor`)
        return { found, data: null }
      }, `/assets/${asset}`)
    },
    seeded: [
      { name: 'z-index 1200: bildirimlerin (1100) üstüne çıkar (F-4, 25 Kas 2026)', css: '.missing-value-mapping-backdrop { z-index: 1200 !important; }', on: ['1262'], expect: /bildirimleri .* örtüyor/ },
      { name: 'z-index pencere düzeyinde: pencereyi örtemez', css: '.missing-value-mapping-backdrop { z-index: 1000 !important; }', on: ['1262'], expect: /pencerelerin .* üstünde değil/ },
    ],
  },
  ...moreContracts(distribution),
  labelPrintContract,
  labelTwinsContract,
]

// ---------------------------------------------------------------------------------------------------------------------------
// Runner.

// A mistyped name would measure nothing and end green.
const unknown = [...(only ?? [])].filter(id => !contracts.some(contract => contract.id === id))
if (unknown.length) { console.error(`Bilinmeyen sözleşme: ${unknown.join(', ')} (${contracts.map(contract => contract.id).join(', ')})`); process.exit(2) }

const browser = await launchChromium()
const server = await startStaticServer(distribution)

async function open(state) {
  const theme = state.theme ?? 'light'
  const touch = Boolean(state.touch)
  const context = await browser.newContext({ viewport: { width: state.width, height: state.height ?? 900 }, locale: 'tr-TR', timezoneId: 'Europe/Istanbul', hasTouch: touch, isMobile: touch, colorScheme: theme })
  await context.route(url => !url.href.startsWith(server.origin), route => route.abort())
  const page = await context.newPage()
  await page.clock.setFixedTime(frozenNow)
  await installApiMock(page, { unhandled: new Set(), overrides: state.api })
  await page.addInitScript(value => { try { localStorage.setItem('ravencia.visualTheme', value) } catch { /* no storage */ } }, theme)
  await page.goto(server.origin + state.path)
  await page.locator('.app-shell main').first().waitFor({ timeout: 15000 })
  await page.locator(`html[data-theme="${theme}"]`).waitFor({ timeout: 5000 }).catch(() => undefined)
  await page.locator(state.ready).first().waitFor({ timeout: 15000 })
  await page.waitForLoadState('networkidle').catch(() => undefined)
  await readWaitingPanels(page)
  await settle(page)
  return { context, page }
}

/** Runs one contract (optionally with a seeded stylesheet on top of the real one); returns every finding, labelled by state. */
async function run(contract, { seed, states } = {}) {
  const rows = []
  const findings = []
  const wanted = states ?? contract.states
  // Four pages at a time: every state is its own context.
  const queue = [...wanted]
  const worker = async () => {
    for (let state = queue.shift(); state; state = queue.shift()) {
      let session
      try {
        session = await open(state)
        if (seed) { await session.page.addStyleTag({ content: seed.css }); await settle(session.page) }
        const { found, data } = await contract.measure(session.page, state)
        rows.push({ state, data })
        for (const message of found) findings.push(`${contract.id} ${state.name}: ${message}`)
      } catch (error) {
        findings.push(`${contract.id} ${state.name}: ölçülemedi: ${String(error.message).split('\n')[0]}`)
      } finally { await session?.context.close() }
    }
  }
  await Promise.all(Array.from({ length: Number(args.workers ?? 4) }, worker))
  if (contract.judge) for (const message of contract.judge(rows)) findings.push(`${contract.id}: ${message}`)
  return findings
}

const selected = contracts.filter(contract => !only || only.has(contract.id))
const failures = []
const knownFindings = []
const knownClosed = []
let seededCount = 0
let checkedStates = 0

try {
  if (args['no-self-test'] !== 'true') {
    for (const contract of selected) {
      for (const seed of contract.seeded ?? []) {
        seededCount += 1
        const states = contract.states.filter(state => seed.on.includes(state.name))
        const caught = await run(contract, { seed, states })
        if (!caught.some(message => seed.expect.test(message))) failures.push(`ÖZ-TEST ${contract.id}: "${seed.name}" yakalanmadı (bulgular: ${caught.length ? caught.slice(0, 2).join(' | ') : 'yok'})`)
      }
    }
  }
  if (args['self-test-only'] !== 'true') {
    for (const contract of selected) {
      const found = await run(contract)
      checkedStates += contract.states.length
      // A KNOWN contract measures what the design intends but the panel does not do yet: its findings are reported, never failed.
      // When it finds nothing the finding is closed and the contract should lose its `known` mark.
      if (contract.known) {
        knownFindings.push(...found.map(message => `${message}  [${contract.known}]`))
        if (!found.length) knownClosed.push(contract.id)
      } else failures.push(...found)
    }
  }
} finally { await browser.close(); await server.close() }

console.log(`css-contracts: ${selected.length} sözleşme, ${checkedStates} durum, ${seededCount} tohumlu ihlal${failures.length ? `, ${failures.length} sorun` : ', sorun yok'}${knownFindings.length ? `, ${knownFindings.length} bilinen bulgu (başarısızlık sayılmaz)` : ''}`)
for (const message of knownFindings) console.log('BİLİNEN ' + message)
for (const id of knownClosed) console.log(`BİLİNEN bulgu kapanmış: ${id} sözleşmesinden "known" işaretini kaldırın`)
for (const failure of failures) console.error('FAIL ' + failure)
process.exitCode = failures.length ? 1 : 0
