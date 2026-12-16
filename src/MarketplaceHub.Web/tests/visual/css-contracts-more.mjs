// More measured CSS contracts (QA-009, 13 Dec 2026), in the format of css-contracts.mjs: each replaces a vitest test that read a
// stylesheet as text. Faturalar' desktop table, the category workbench on a phone, the variant table's box and the phone dock are
// rendered in Chromium and measured: the box, the computed style, the scroll size. A markup that only a deep click path reaches
// (the category workbench window, the variant table of the product editor) is built in the page next to the real stylesheet.
import { readdirSync, readFileSync } from 'node:fs'
import { resolve } from 'node:path'

/** The built stylesheet that holds `marker` (a lazy chunk's file name carries a hash), or null. */
const assetWith = (distribution, marker) => readdirSync(resolve(distribution, 'assets')).find(name => name.endsWith('.css') && readFileSync(resolve(distribution, 'assets', name), 'utf8').includes(marker)) ?? null

/** Links a built stylesheet into the page and waits for it. */
const linkSheet = (page, href) => page.evaluate(sheet => new Promise(done => { const link = document.createElement('link'); link.rel = 'stylesheet'; link.href = sheet; link.onload = done; link.onerror = done; document.head.append(link) }), href)

export function moreContracts(distribution) {
  return [
    {
      id: 'invoices-desktop-table',
      replaces: 'src/features/invoicing/invoice-desktop-layout.test.ts (the 4 column / package number / select-all tests; its card-only carrier test is covered by cargo-icon-size)',
      note: 'Faturalar masaüstü tablosu (1025 px üstü): yedi sütun, başlık ve satır aynı ızgarada; sipariş sütunu 200 px\'i aşmaz; Fatura Durumu geri kalanların en genişi; 949 px tablo (1231 px pencere, menü açık) yana kaymadan sığar ve Alıcı sütunu 111 px özet düğmesini 8 px iç boşlukla taşır; paket numarası satırı 761 px üstünde görünür; başlıktaki hepsini seç kutusu 16 px, başlıkla 8 px aralıklı',
      states: [
        { name: '1920', path: '/invoices', width: 1920, ready: '.invoice-reference-row', fit: true },
        { name: '1262', path: '/invoices', width: 1262, ready: '.invoice-reference-row', fit: true },
        { name: '1231', path: '/invoices', width: 1231, ready: '.invoice-reference-row', fit: true },
        { name: '1100', path: '/invoices', width: 1100, ready: '.invoice-reference-row', fit: false },
      ],
      async measure(page, state) {
        const found = await page.evaluate(({ fit, width }) => {
          const found = []
          const head = document.querySelector('.invoice-reference-head')
          const row = document.querySelector('.invoice-reference-row')
          const table = document.querySelector('.invoice-reference-table')
          if (!head || !row || !table) return ['başlık, satır ya da tablo bulunamadı']
          const columns = element => getComputedStyle(element).gridTemplateColumns.split(' ').map(Number.parseFloat)
          const rowColumns = columns(row)
          const headColumns = columns(head)
          if (rowColumns.length !== 7) found.push(`${rowColumns.length} sütun; yedi olmalı`)
          if (rowColumns.some((value, index) => Math.abs(value - (headColumns[index] ?? -99)) > 1)) found.push(`başlık ve satır aynı ızgarada değil (${headColumns.map(Math.round).join('/')} ≠ ${rowColumns.map(Math.round).join('/')})`)
          if (rowColumns[0] > 200.5) found.push(`sipariş sütunu ${rowColumns[0].toFixed(0)} px; en çok 200 px`)
          const rest = rowColumns.slice(1)
          if (rowColumns[4] < Math.max(...rest.filter((_, index) => index !== 3)) - 0.5) found.push(`Fatura Durumu sütunu (${rowColumns[4].toFixed(0)} px) geri kalanların en genişi değil (${rest.map(Math.round).join('/')})`)
          if (width <= 1279 && rowColumns[1] < 111 + 2 * 8 - 0.5) found.push(`Alıcı sütunu ${rowColumns[1].toFixed(0)} px; 111 px düğme ve 8 px iç boşluklar için 127 px gerek`)
          if (fit && table.scrollWidth > table.clientWidth + 1) found.push(`tablo yana kayıyor: ${table.scrollWidth} px içerik, ${table.clientWidth} px kutu`)
          const packageNo = row.querySelector('.invoice-reference-order small.invoice-package-no')
          if (!packageNo) found.push('paket numarası satırı yok')
          else if (getComputedStyle(packageNo).display === 'none') found.push('paket numarası satırı 761 px üstünde gizli')
          const selectAll = head.querySelector('.invoice-reference-select-all')
          if (selectAll) {
            const box = selectAll.getBoundingClientRect()
            const style = getComputedStyle(selectAll)
            if (Math.abs(box.width - 16) > 0.5 || Math.abs(box.height - 16) > 0.5 || Math.abs(Number.parseFloat(style.marginRight) - 8) > 0.5) found.push(`hepsini seç kutusu ${box.width.toFixed(0)}x${box.height.toFixed(0)} px, sağ boşluk ${style.marginRight}; 16x16 ve 8 px olmalı`)
          } else found.push('başlıkta hepsini seç kutusu yok')
          return found
        }, { fit: state.fit, width: state.width })
        return { found, data: null }
      },
      seeded: [
        { name: 'sipariş sütunu sınırsız', css: '.reference-invoices-page :is(.invoice-reference-head, .invoice-reference-row) { grid-template-columns: minmax(190px, 1fr) repeat(6, minmax(0, 1fr)) !important; }', on: ['1920'], expect: /sipariş sütunu \d+ px; en çok 200/ },
        { name: 'satır en az 1100 px: 949 px tablo yana kayar', css: '.invoice-reference-table .invoice-reference-row { min-width: 1100px !important; }', on: ['1231'], expect: /tablo yana kayıyor/ },
        { name: 'Alıcı sütunu 100 px', css: '.reference-invoices-page :is(.invoice-reference-head, .invoice-reference-row) { grid-template-columns: 183px 100px 132px 132px 150px 104px 118px !important; }', on: ['1231'], expect: /Alıcı sütunu 100 px/ },
        { name: 'Fatura Durumu en dar', css: '.reference-invoices-page :is(.invoice-reference-head, .invoice-reference-row) { grid-template-columns: 183px 130px 132px 132px 90px 104px 118px !important; }', on: ['1231'], expect: /Fatura Durumu sütunu/ },
        { name: 'paket numarası satırı gizlenir', css: '.invoice-reference-order small.invoice-package-no { display: none !important; }', on: ['1262'], expect: /paket numarası satırı 761 px üstünde gizli/ },
        { name: 'hepsini seç kutusu 20 px', css: '.invoice-reference-head .invoice-reference-select-all { width: 20px !important; height: 20px !important; margin-right: 4px !important; }', on: ['1262'], expect: /hepsini seç kutusu \d+x20 px, sağ boşluk 4px/ },
      ],
    },
    {
      id: 'category-workbench-phone',
      replaces: 'src/features/marketplace/category-workbench-phone.test.ts',
      note: 'Kategori çalışma alanında Panel Kategorisi seçicisi bilgisayarda 168 px, telefonda (760 px ve altı) satırın tam genişliğidir (25 Kas 2026, F-1: telefonda 168 px kalıyordu). Pencere derin bir tıklama yolunun ardında olduğundan işaretleme sayfada gerçek stil dosyasının yanında kurulur',
      states: [
        { name: '402', path: '/dashboard', width: 402, touch: true, ready: '.rr-opgrid' },
        { name: '1262', path: '/dashboard', width: 1262, ready: '.rr-opgrid' },
      ],
      async measure(page, state) {
        const asset = assetWith(distribution, 'cm-lead-w')
        if (!asset) return { found: ['kategori çalışma alanı stil dosyası yapıda bulunamadı'], data: null }
        await linkSheet(page, `/assets/${asset}`)
        const found = await page.evaluate(width => {
          const found = []
          const holder = document.createElement('div')
          holder.innerHTML = '<article class="panel mapping-step cm-card" style="position:fixed;left:0;top:0;width:360px"><div class="cm-context"><label class="cm-field" for="x"><small>Panel Kategorisi</small><input id="x"></label></div></article>'
          document.body.append(holder)
          const label = holder.querySelector('label.cm-field')
          const context = holder.querySelector('.cm-context')
          const measured = label.getBoundingClientRect().width
          const room = context.clientWidth - Number.parseFloat(getComputedStyle(context).paddingLeft) - Number.parseFloat(getComputedStyle(context).paddingRight)
          holder.remove()
          if (width <= 760 && measured < room - 1) found.push(`telefonda Panel Kategorisi seçicisi ${measured.toFixed(0)} px; satırın ${room.toFixed(0)} px genişliğini almalı`)
          if (width > 760 && Math.abs(measured - 168) > 1) found.push(`bilgisayarda Panel Kategorisi seçicisi ${measured.toFixed(0)} px; 168 px olmalı`)
          return found
        }, state.width)
        return { found, data: null }
      },
      seeded: [
        { name: 'telefon kuralı masaüstü kuralından önce gelir ve ezilir', css: '@media (max-width: 760px) { .cm-card .cm-context > label.cm-field { width: var(--cm-lead-w) !important; } }', on: ['402'], expect: /telefonda Panel Kategorisi seçicisi/ },
        { name: 'masaüstü genişliği 240 px', css: '.cm-card { --cm-lead-w: 240px !important; }', on: ['1262'], expect: /bilgisayarda Panel Kategorisi seçicisi 240 px/ },
      ],
    },
    {
      id: 'variant-table-cap',
      replaces: 'src/features/catalog/product-editor/variant-table-cap.test.ts (both tests)',
      note: 'Ürün düzenleyicideki varyant tablosu: bilgisayarda (1025 px üstü) 50 satıra kadar kendi kaydırması yoktur (sayfa kayar), 50 satırın üstünde kutusu 50 satır yüksekliğinde sınırlanır ve içinde kayar; tablet ve telefonda sınır yok (sahip, 29 Kas 2026). Satırlar sayfada gerçek stil dosyasının yanında kurulur (46 px başlık, 62 px satır, 2 px kenar)',
      states: [
        { name: '1262', path: '/dashboard', width: 1262, ready: '.rr-opgrid', desktop: true },
        { name: '800', path: '/dashboard', width: 800, ready: '.rr-opgrid', desktop: false },
      ],
      async measure(page, state) {
        const found = await page.evaluate(desktop => {
          const found = []
          const cap = 2 + 46 + 50 * 62
          for (const count of [33, 50, 60]) {
            const box = document.createElement('div')
            box.className = 'variant-table-editor'
            box.style.cssText = 'position:absolute;left:0;top:0;width:900px;box-sizing:border-box;border:1px solid transparent'
            box.innerHTML = '<div style="height:46px"></div>' + '<div style="height:62px"></div>'.repeat(count)
            document.body.append(box)
            const content = 2 + 46 + count * 62
            const scrolls = box.scrollHeight > box.clientHeight + 1
            const height = box.getBoundingClientRect().height
            box.remove()
            if (!desktop && scrolls) found.push(`tablette ya da telefonda ${count} satırlık tablo kendi içinde kayıyor`)
            if (desktop && count <= 50 && scrolls) found.push(`bilgisayarda ${count} satırlık tablo kendi içinde kayıyor (en çok 50 satıra kadar kaymamalı)`)
            if (desktop && count <= 50 && Math.abs(height - content) > 1.5) found.push(`bilgisayarda ${count} satırlık tablonun kutusu ${height.toFixed(0)} px; içerik ${content} px`)
            if (desktop && count > 50 && (!scrolls || Math.abs(height - cap) > 1.5)) found.push(`bilgisayarda ${count} satırlık tablo ${scrolls ? 'kayıyor' : 'kaymıyor'}, kutusu ${height.toFixed(0)} px; 50 satır (${cap} px) olmalı`)
          }
          return found
        }, state.desktop)
        return { found, data: null }
      },
      seeded: [
        { name: 'sınır 40 satır: 50 satırlık tablo kayar', css: ':root:root:root:root body .variant-table-editor { max-height: calc(2px + 46px + 40 * 62px) !important; overflow: auto !important; }', on: ['1262'], expect: /50 satırlık tablo kendi içinde kayıyor/ },
        { name: 'sınır kalkar: 60 satırlık tablo kaymaz', css: ':root:root:root:root body .variant-table-editor { max-height: none !important; }', on: ['1262'], expect: /60 satırlık tablo kaymıyor/ },
        { name: 'sınır tablette de uygulanır', css: '.variant-table-editor { max-height: 600px !important; overflow: auto !important; }', on: ['800'], expect: /tablette ya da telefonda/ },
      ],
    },
    {
      id: 'returns-card-menu',
      replaces: 'src/styles/components/rr-components-css.test.ts "card İşlemler menu" (the bottom-sheet rules skip a dropdown anchor)',
      note: 'İadeler kartındaki İşlemler menüsü telefonda alttan açılan sayfa olmaz: tetikleyicisinin hemen altında, onunla aynı sol kenardan açılır ve arkası kararmaz (diğer menüler telefonda alt sayfadır)',
      states: [{ name: '402', path: '/returns', width: 402, touch: true, ready: 'main .rr-returns table.rr-tbl tbody tr' }],
      async measure(page) {
        await page.waitForTimeout(800)
        const trigger = page.locator('main .rr-returns .rr-actcell .rr-dropdown > button.rr-trigger').first()
        if (!(await trigger.count())) return { found: ['İşlemler tetikleyicisi bulunamadı'], data: null }
        await trigger.scrollIntoViewIfNeeded()
        await trigger.click()
        await page.waitForTimeout(600)
        const found = await page.evaluate(() => {
          const found = []
          const anchor = document.querySelector('.rr-dropdown')
          const menu = anchor?.querySelector(':scope > .rr-menu, :scope > .rr-pop')
          if (!anchor || !menu) return ['menü açılmadı']
          const trigger = anchor.querySelector(':scope > button').getBoundingClientRect()
          const box = menu.getBoundingClientRect()
          if (box.top < trigger.bottom - 1 || box.top > trigger.bottom + 24) found.push(`menü tetikleyicinin altında değil (menü üstü ${box.top.toFixed(0)}, tetikleyici altı ${trigger.bottom.toFixed(0)})`)
          if (Math.abs(box.left - trigger.left) > 2) found.push(`menünün sol kenarı ${box.left.toFixed(0)}, tetikleyicininki ${trigger.left.toFixed(0)}`)
          if (box.width > innerWidth - 8) found.push(`menü tam genişlikte (${box.width.toFixed(0)} px): alt sayfa gibi açılmış`)
          const scrim = anchor.querySelector('.rr-anchor-scrim')
          if (scrim && getComputedStyle(scrim).backgroundColor !== 'rgba(0, 0, 0, 0)') found.push(`menünün arkası kararıyor (${getComputedStyle(scrim).backgroundColor})`)
          return found
        })
        return { found, data: null }
      },
      seeded: [
        { name: 'menü alt sayfa olur', css: '.rr-dropdown > :is(.rr-menu, .rr-pop) { position: fixed !important; left: 0 !important; right: 0 !important; top: auto !important; bottom: 0 !important; width: auto !important; }', on: ['402'], expect: /menü tetikleyicinin altında değil|tam genişlikte/ },
        { name: 'arka karartılır', css: '.rr-dropdown > .rr-anchor-scrim { background: rgb(0 0 0 / 50%) !important; }', on: ['402'], expect: /menünün arkası kararıyor/ },
      ],
    },
    {
      id: 'variant-tip',
      replaces: 'src/features/catalog/products/variant-tip-css.test.ts (all 5 tests: they pinned the CSS of the first hover design; the tip is JS-driven since then, variant-tip.ts, and a click pins it)',
      note: 'Ürünler listesinde "N seçenek" tablosu: üst katmanda (popover="manual") açılır, böylece yapışkan kart, sekme çubuğu ya da yan menü onu örtemez ya da kesemez; yalnız "N seçenek" yazısının üstüne gelince açılır, hücrenin kalanında açılmaz; yazı sürüklenince seçilmez; basılı tutulunca ölçeklenmez (sabit konumlu ipucu oynamaz)',
      states: [{ name: '1262', path: '/products', width: 1262, ready: '.rr-qbtn' }],
      async measure(page) {
        await page.waitForTimeout(800)
        const holder = page.locator('.rr-vhover:not(.rr-vhover-none)').first()
        const cell = holder.locator('.rr-varcell').first()
        if (!(await cell.count())) return { found: ['"N seçenek" hücresi bulunamadı'], data: null }
        const read = () => holder.evaluate(el => { const tip = el.querySelector(':scope > .rr-vtip'); return tip ? { popover: tip.getAttribute('popover'), open: tip.matches(':popover-open'), display: getComputedStyle(tip).display } : null })
        const found = []
        await page.mouse.move(2, 2)
        await page.waitForTimeout(300)
        const edge = await holder.evaluate(el => { const box = el.closest('td').getBoundingClientRect(); return { x: box.left + 3, y: box.top + box.height / 2 } })
        await cell.hover()
        await page.waitForTimeout(400)
        const over = await read()
        if (!over || over.popover !== 'manual' || !over.open || over.display === 'none') found.push(`yazının üstündeyken ipucu açılmıyor ya da üst katmanda değil (popover ${over?.popover}, açık ${over?.open}, display ${over?.display})`)
        const selectable = await cell.evaluate(el => getComputedStyle(el).userSelect)
        if (selectable !== 'none') found.push(`"N seçenek" yazısı sürüklenince seçilir (user-select ${selectable})`)
        await page.mouse.down()
        const pressed = await holder.evaluate(el => { const style = getComputedStyle(el); return { transform: style.transform, scale: style.scale } })
        await page.mouse.up()
        if ((pressed.transform !== 'none' && !/^matrix\(1, 0, 0, 1, 0, 0\)$/.test(pressed.transform)) || !['none', '1'].includes(pressed.scale)) found.push(`basılıyken ölçekleniyor (transform ${pressed.transform}, scale ${pressed.scale}); sabit konumlu ipucu oynar`)
        await page.mouse.move(2, 2)
        await page.waitForTimeout(500)
        await page.mouse.click(2, 2)
        await page.waitForTimeout(300)
        await page.mouse.move(edge.x, edge.y)
        await page.waitForTimeout(500)
        const outside = await read()
        if (outside && (outside.open || outside.display !== 'none')) found.push(`hücrenin yazı dışındaki yerinde ipucu açılıyor (açık ${outside.open}, display ${outside.display})`)
        return { found, data: null }
      },
      seeded: [
        { name: 'yazı seçilebilir', css: '.rr-varcell { user-select: text !important; }', on: ['1262'], expect: /sürüklenince seçilir/ },
        { name: 'basılıyken ölçeklenir', css: '.rr-vhover:active { transform: scale(.9) !important; }', on: ['1262'], expect: /basılıyken ölçekleniyor/ },
        { name: 'ipucu her zaman çizilir (hücrenin kalanında da)', css: '.rr-vhover > .rr-vtip { display: grid !important; }', on: ['1262'], expect: /yazı dışındaki yerinde ipucu açılıyor/ },
      ],
    },
    {
      id: 'view-tabs-direct-load',
      replaces: 'src/shared/view-tabs-sheet.test.ts (the product editor imports view-tabs.css itself)',
      note: 'Ürün düzenleyicinin adım sekmeleri adresle doğrudan açılan sayfada (yenileme, derin bağlantı) da sekme biçimini taşır: 12 px köşe, etkin sekmenin altında 2 px çizgi. Stil dosyası tembel yüklenir; sayfa kendisi yüklemezse sekmeler dolu kutu olarak çıkar',
      states: [{ name: '1262', path: '/products/new', width: 1262, ready: '.rv-view-tabs' }],
      async measure(page) {
        const found = await page.evaluate(() => {
          const found = []
          const tabs = document.querySelector('.rv-view-tabs')
          const active = tabs?.querySelector('.is-active')
          if (!tabs || !active) return ['sekme satırı ya da etkin sekme bulunamadı']
          if (getComputedStyle(tabs).borderTopLeftRadius !== '12px') found.push(`sekme satırının köşesi ${getComputedStyle(tabs).borderTopLeftRadius}; 12px olmalı`)
          const line = getComputedStyle(active, '::after')
          if (line.content === 'none' || line.display === 'none' || Number.parseFloat(line.height) !== 2) found.push(`etkin sekmenin altında 2 px çizgi yok (içerik ${line.content}, display ${line.display}, yükseklik ${line.height})`)
          return found
        })
        return { found, data: null }
      },
      seeded: [
        { name: 'etkin sekmenin çizgisi kalkar', css: '.rv-tabs.rv-view-tabs.rv-view-tabs.rv-view-tabs.rv-view-tabs > :is(button, a).is-active::after { display: none !important; }', on: ['1262'], expect: /2 px çizgi yok/ },
        { name: 'sekme satırı köşesiz', css: '.rv-tabs.rv-view-tabs.rv-view-tabs.rv-view-tabs.rv-view-tabs { border-radius: 0 !important; }', on: ['1262'], expect: /sekme satırının köşesi 0px/ },
      ],
    },
    {
      id: 'dock-phone',
      replaces: 'the "phone bottom navigation (CSS)" test of src/app/bottom-nav.test.tsx (the dock\'s declarations pinned as text; its capsule, pill and label geometry is also measured by smoke.mjs glideStep)',
      note: 'Telefon alt çubuğu (760 px ve altı): tek yüzen kapsül (ekran eksi 20 px, en çok 348 px; 62 px yüksek; 4 px iç boşluk; yuvarlak uçlar), 22 px simgeler 2 px çizgiyle, alttan 12 px yukarıda; cam (5 px bulanıklık); katman fareyi/parmağı almaz, kapsül alır; sayfa içeriğinin altında çubuk için yer vardır; açık bir pencere varken (data-layer) çubuk gizlenir ve tıklanmaz; 761 px üstünde çubuk çizilmez ve menü düğmesi geri gelir',
      states: [
        { name: '402', path: '/dashboard', width: 402, touch: true, ready: '.rv-dock' },
        { name: '360', path: '/dashboard', width: 360, touch: true, ready: '.rv-dock' },
        { name: '1262', path: '/dashboard', width: 1262, ready: '.app-shell main' },
      ],
      async measure(page, state) {
        const found = await page.evaluate(async width => {
          const found = []
          const layer = document.querySelector('.rv-dock-layer')
          const toggle = document.querySelector('.rv-topbar .rv-mobile-menu-toggle')
          if (width > 760) {
            if (layer && getComputedStyle(layer).display !== 'none') found.push('760 px üstünde alt çubuk çiziliyor')
            return found
          }
          const dock = document.querySelector('.rv-dock')
          if (!layer || !dock) return ['alt çubuk bulunamadı']
          const layerStyle = getComputedStyle(layer)
          const style = getComputedStyle(dock)
          const box = dock.getBoundingClientRect()
          const wanted = Math.min(width - 20, 348)
          if (layerStyle.position !== 'fixed' || layerStyle.pointerEvents !== 'none') found.push(`katman ${layerStyle.position}, pointer-events ${layerStyle.pointerEvents}; fixed ve none olmalı`)
          if (style.pointerEvents !== 'auto') found.push(`kapsül pointer-events ${style.pointerEvents}; auto olmalı`)
          if (Math.abs(box.width - wanted) > 1 || Math.abs(box.height - 62) > 0.5) found.push(`kapsül ${box.width.toFixed(0)}x${box.height.toFixed(1)} px; ${wanted}x62 olmalı`)
          if (Math.abs(Number.parseFloat(style.borderTopLeftRadius) - 31) > 0.5 || style.paddingTop !== '4px') found.push(`kapsül köşe ${style.borderTopLeftRadius}, iç boşluk ${style.paddingTop}; 31 px ve 4 px olmalı`)
          // "Reduce transparency" (the operating system's setting, which Chromium follows) makes the capsule an opaque surface with no blur by design.
          const opaque = matchMedia('(prefers-reduced-transparency: reduce)').matches
          if (opaque ? style.backdropFilter !== 'none' : !/blur\(5px\)/.test(style.backdropFilter)) found.push(`cam bulanıklığı ${style.backdropFilter}; ${opaque ? 'şeffaflığı azalt açıkken none' : 'blur(5px)'} olmalı`)
          const gap = innerHeight - box.bottom
          if (Math.abs(gap - 12) > 1) found.push(`kapsül alt kenardan ${gap.toFixed(0)} px yukarıda; 12 px olmalı (güvenli alan yok)`)
          const icon = dock.querySelector('.rv-dock-slot .ui-icon')
          if (icon) {
            const iconBox = icon.getBoundingClientRect()
            if (Math.abs(iconBox.width - 22) > 0.5 || Number.parseFloat(getComputedStyle(icon).strokeWidth) !== 2) found.push(`simge ${iconBox.width.toFixed(0)} px, çizgi ${getComputedStyle(icon).strokeWidth}; 22 px ve 2 olmalı`)
          }
          for (const slot of dock.querySelectorAll('.rv-dock-slot')) if (getComputedStyle(slot).touchAction !== 'auto') { found.push('alt çubuk düğmesi parmağı sayfadan alıyor (touch-action)'); break }
          const main = document.querySelector('.app-shell > main, .app-shell main')
          const space = Number.parseFloat(getComputedStyle(main).paddingBottom)
          if (space < 86 - 1) found.push(`sayfa içeriğinin altında ${space.toFixed(0)} px yer var; çubuk için en az 86 px (12 + 74) gerek`)
          if (toggle && getComputedStyle(toggle).display !== 'none') found.push('telefonda menü düğmesi çiziliyor (alt çubuğun Menü düğmesi var)')
          // An open window or sheet marks the dock layer: it slides away, hides and takes no tap.
          layer.setAttribute('data-layer', '')
          await new Promise(done => setTimeout(done, 900))
          const hidden = getComputedStyle(layer)
          if (hidden.visibility !== 'hidden' || hidden.pointerEvents !== 'none') found.push(`açık pencere varken alt çubuk ${hidden.visibility}, pointer-events ${hidden.pointerEvents}; gizli ve tıklanmaz olmalı`)
          // The layer never fades: an ancestor with opacity below 1 would take the glass of its backdrop-filter children with it.
          if (hidden.opacity !== '1' || getComputedStyle(layer).opacity !== '1') found.push(`alt çubuk katmanı soluyor (opacity ${hidden.opacity}); cam bulanıklığını götürür`)
          layer.removeAttribute('data-layer')
          return found
        }, state.width)
        return { found, data: null }
      },
      seeded: [
        { name: 'kapsül 70 px yüksek', css: '.rv-dock { height: 70px !important; }', on: ['402'], expect: /kapsül \d+x70/ },
        { name: 'cam bulanıklığı 20 px', css: '.rv-dock { backdrop-filter: blur(20px) !important; -webkit-backdrop-filter: blur(20px) !important; }', on: ['402'], expect: /cam bulanıklığı/ },
        { name: 'katman parmağı alır', css: '.rv-dock-layer { pointer-events: auto !important; }', on: ['402'], expect: /katman fixed, pointer-events auto/ },
        { name: 'alt çubuk masaüstünde de çizilir', css: '.rv-dock-layer { display: block !important; }', on: ['1262'], expect: /760 px üstünde alt çubuk çiziliyor/ },
        { name: 'sayfanın alt boşluğu kalkar', css: '.app-shell > main { padding-bottom: 0 !important; }', on: ['402'], expect: /sayfa içeriğinin altında/ },
        { name: 'açık pencerede katman solar', css: '.rv-dock-layer[data-layer] { opacity: .5 !important; }', on: ['402'], expect: /alt çubuk katmanı soluyor/ },
        { name: 'açık pencerede çubuk gizlenmez', css: '.rv-dock-layer[data-layer] { visibility: visible !important; pointer-events: auto !important; }', on: ['402'], expect: /açık pencere varken alt çubuk/ },
      ],
    },
    {
      id: 'dashboard-touch-breakdown',
      note: 'Genel Bakış operasyon kartlarının adının yanındaki işaret (yalnız dokunmatik ekranda çizilir): dokununca kartın mağaza dökümü kartın altında açılır ve ekranın içinde kalır, kartın bağlantısı açılmaz; işarete yeniden ya da başka bir yere dokununca kapanır; dokunma alanı en az 36x36 px; açılmayan kartların dökümü gizli kalır (sahip, 16 Ara 2026: "i çalışmıyor mobilde". Dokunmatik ekranda bütün dökümleri gizleyen display: none !important kuralı açık kartınkini de gizliyordu)',
      states: [
        { name: '375', path: '/dashboard', width: 375, height: 812, touch: true, ready: '.rr-opgrid .rr-op-q' },
        { name: '820', path: '/dashboard', width: 820, height: 1180, touch: true, ready: '.rr-opgrid .rr-op-q' },
      ],
      async measure(page) {
        const found = []
        await page.waitForTimeout(600)
        const read = () => page.evaluate(() => {
          const mark = document.querySelector('.rr-opgrid .rr-op-q')
          const card = mark.closest('.rr-opcard')
          const shown = tip => { const style = getComputedStyle(tip); const box = tip.getBoundingClientRect(); return style.display !== 'none' && style.visibility === 'visible' && Number(style.opacity) > 0.99 && box.width > 0 && box.height > 0 }
          const tip = card.querySelector(':scope > .rr-tip.rr-bd')
          const box = tip.getBoundingClientRect()
          const own = card.getBoundingClientRect()
          const centre = mark.getBoundingClientRect()
          const x = centre.left + centre.width / 2, y = centre.top + centre.height / 2
          const hit = [[-17, 0], [17, 0], [0, -17], [0, 17], [-17, -17], [17, 17]].every(([dx, dy]) => document.elementFromPoint(x + dx, y + dy)?.closest('.rr-op-q') === mark)
          return { path: location.pathname, expanded: mark.getAttribute('aria-expanded'), shown: shown(tip), display: getComputedStyle(tip).display, left: box.left, right: box.right, top: box.top, bottom: box.bottom, cardBottom: own.bottom, cardTop: own.top, width: innerWidth, height: innerHeight, x, y, hit, mark: [centre.width, centre.height],
            others: [...document.querySelectorAll('.rr-opcard > .rr-tip')].filter(item => item !== tip && shown(item)).length }
        })
        const before = await read()
        if (before.shown) found.push('döküm dokunmadan açık')
        if (!before.hit) found.push(`işaretin dokunma alanı 36x36 px değil (işaret ${before.mark.map(value => value.toFixed(0)).join('x')} px; merkezden 17 px ötede işaret bulunmuyor)`)
        await page.touchscreen.tap(before.x, before.y)
        await page.waitForTimeout(400)
        const open = await read()
        if (open.path !== '/dashboard') found.push(`işarete dokununca kartın bağlantısı açılıyor (${open.path})`)
        if (!open.shown || open.expanded !== 'true') found.push(`işarete dokununca döküm açılmıyor (display ${open.display}, aria-expanded ${open.expanded})`)
        else {
          if (open.left < 0 || open.right > open.width + 0.5 || open.top < 0 || open.bottom > open.height + 0.5) found.push(`açık döküm ekranın dışına taşıyor (sol ${open.left.toFixed(0)}, sağ ${open.right.toFixed(0)}, üst ${open.top.toFixed(0)}, alt ${open.bottom.toFixed(0)}; ekran ${open.width}x${open.height})`)
          if (open.top < open.cardBottom - 0.5 && open.bottom > open.cardTop + 0.5) found.push('açık döküm kendi kartının üstünü örtüyor')
        }
        if (open.others) found.push(`başka ${open.others} kartın dökümü de görünüyor`)
        await page.touchscreen.tap(open.x, open.y)
        await page.waitForTimeout(400)
        const again = await read()
        if (again.shown || again.expanded !== 'false') found.push('işarete yeniden dokununca döküm kapanmıyor')
        await page.touchscreen.tap(again.x, again.y)
        await page.waitForTimeout(400)
        await page.touchscreen.tap(again.width / 2, 30)
        await page.waitForTimeout(400)
        const outside = await read()
        if (outside.shown || outside.expanded !== 'false') found.push('başka bir yere dokununca döküm kapanmıyor')
        if (outside.path !== '/dashboard') found.push(`dökümü kapatan dokunuş başka sayfa açıyor (${outside.path})`)
        return { found, data: null }
      },
      seeded: [
        { name: 'dokunmatik ekranda açık kartın dökümü de gizlenir (16 Ara 2026 öncesi kural)', css: '@media (hover: none) { .app-shell.stitch-shell main .rr-opcard .rr-tip { display: none !important; } }', on: ['375', '820'], expect: /döküm açılmıyor/ },
        { name: 'işaretin görünmez dokunma alanı kalkar', css: '.rr-op-q::before { display: none !important; }', on: ['375', '820'], expect: /dokunma alanı 36x36 px değil/ },
        { name: 'döküm sağdan taşar', css: '.rr-opgrid > .rr-opcard > .rr-tip.rr-bd { left: 300px !important; right: auto !important; }', on: ['375'], expect: /ekranın dışına taşıyor/ },
      ],
    },
  ]
}
