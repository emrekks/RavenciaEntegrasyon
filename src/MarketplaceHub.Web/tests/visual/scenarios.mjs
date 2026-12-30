import { flexibleLaneMetrics } from './fixtures/catalog.mjs'
import { runningBackup } from './fixtures/platform.mjs'

// The screens the visual check renders. Each scenario opens `path` (signed in unless `signedIn: false`), optionally
// acts on the page (`act`, e.g. opens a window), and is captured at every width in `widths`.
export const widths = [375, 768, 1280, 1920]

// Every capture sees the same clock, so relative dates ("3 gün önce") and "today" ranges do not move between runs.
export const frozenNow = new Date('2026-10-20T09:30:00+03:00')

// Ürünler › selection bar (features/catalog/products/ProductSelectionBar.tsx): pick the first two cards, then open the Toplu İşlemler
// panel (the desktop bar's one button; on a phone the dock's Toplu İşlemler sheet with every group one under another).
// 'Etiket' also opens the tag list, the Etiketler item's panel. Nothing is saved.
export const productSelectionGroups = ['Panel', 'Etiket']
export const productSelectionSlug = group => ({ Panel: 'panel', Etiket: 'tags' })[group]
export async function pickProducts(page) {
  const boxes = page.locator('main table.rr-ptbl tbody input[type="checkbox"]')
  await boxes.first().waitFor()
  await boxes.nth(0).evaluate(box => box.click())
  await boxes.nth(1).evaluate(box => box.click())
  await page.waitForTimeout(300)
}
export async function openProductSelectionGroup(page, group) {
  if ((page.viewportSize()?.width ?? 1280) <= 760) {
    await page.locator('.rv-taskbar-actions button', { hasText: 'Toplu İşlemler' }).click()
    await page.locator('.rr-layer > .pbulk-sheet > .rr-menu').waitFor()
  } else {
    await page.locator('main .rr-pbulk .pbulk-open').click()
    await page.locator('main .rr-pbulk .pbulk-mega .pbulk-cols').waitFor()
  }
  if (group === 'Etiket') {
    // DOM click: on the phone sheet the item can sit outside what a pointer reaches.
    await page.locator('[role="menuitem"][data-action="tags.edit"]').evaluate(item => item.click())
    await page.locator('.pbulk-panel .ptag-pop .ptag-opt').first().waitFor()
  }
  await page.waitForTimeout(300)
}

export const scenarios = [
  { name: 'sign-in', path: '/dashboard', signedIn: false },
  { name: 'dashboard', path: '/dashboard' },
  { name: 'orders', path: '/orders' },
  { name: 'returns', path: '/returns' },
  { name: 'products', path: '/products' },
  { name: 'product-editor', path: '/products/p1' },
  { name: 'invoices', path: '/invoices' },
  { name: 'questions', path: '/questions' },
  { name: 'integrations', path: '/integrations' },
  { name: 'settings', path: '/settings' },
  // Admin Paneli (features/platform): the list, a workspace in trouble and the window that opens one. Only the installation's administrator has it.
  { name: 'platform', path: '/admin', me: { platformAdministrator: true } },
  { name: 'platform-tenant', path: '/admin', me: { platformAdministrator: true }, act: async page => { await page.getByRole('button', { name: 'Ada Moda çalışma alanını yönet' }).click(); await page.locator('.pt-parts').waitFor() } },
  { name: 'platform-new', path: '/admin', me: { platformAdministrator: true }, act: async page => { await page.locator('.pt-head button').click(); await page.locator('#pt-new').waitFor() } },
  { name: 'platform-packages', path: '/admin/paketler', me: { platformAdministrator: true }, act: async page => { await page.getByRole('button', { name: 'Orta paketini düzenle' }).waitFor() } },
  { name: 'platform-package', path: '/admin/paketler', me: { platformAdministrator: true },
    act: async page => { await page.getByRole('button', { name: 'Orta paketini düzenle' }).click(); await page.locator('.pt-cadences').waitFor() } },
  { name: 'platform-tenant-package', path: '/admin', me: { platformAdministrator: true },
    act: async page => { await page.getByRole('button', { name: 'Ada Moda çalışma alanını yönet' }).click(); await page.getByRole('button', { name: 'Paketi Değiştir' }).click(); await page.locator('#pt-tenant-package').waitFor() } },
  { name: 'platform-server', path: '/admin/sunucu', me: { platformAdministrator: true }, api: [['GET /settings/offsite-backup', runningBackup]] },
  { name: 'platform-notices', path: '/admin/bildirimler', me: { platformAdministrator: true }, act: async page => { await page.locator('.rv-notification-open').first().click(); await page.locator('.rv-notification-more').waitFor() } },
  { name: 'platform-bell', path: '/admin', me: { platformAdministrator: true },
    act: async page => { await page.locator('.rv-topbar-notification-trigger').click(); await page.locator('.rv-notification-panel .rv-notification-open').first().waitFor() } },
  // The own panel of the administrator: the red shield and the red count on Admin Paneli.
  { name: 'platform-alarm', path: '/dashboard', me: { platformAdministrator: true } },
  { name: 'jobs', path: '/jobs' },
  // Windows and tools that only open on request.
  { name: 'label-designer', path: '/settings?tab=designer' },
  // The products list's quick edit: a price window's open colour group is a table of the panel price and every
  // marketplace's price (each with its "Özel Fiyat" box); a stock window sets its groups in two columns.
  {
    name: 'products-quick-price', path: '/products', widths: [375, 1280],
    act: async page => {
      await page.locator('.rr-qbtn[title="Fiyatı hızlı düzenle"]').first().click()
      await page.locator('.rr-modal.rr-qe-modal .rr-pc-grid .rr-pc-row').first().waitFor()
    },
  },
  {
    name: 'products-quick-stock', path: '/products', widths: [375, 1280],
    act: async page => {
      await page.locator('.rr-qbtn[title="Stoğu hızlı düzenle"]').first().click()
      await page.locator('.rr-modal.rr-qe-modal .rr-pc-grid .rr-pc-row').first().waitFor()
    },
  },
  // The quick edit window with a typed panel price far below the saved one and Kaydet pressed: the draft cell and the
  // price-jump line in the confirmation dialog, in both themes (a colour slip in one theme went live once).
  ...['dark', 'light'].map(theme => ({
    name: `products-quick-edit-confirm-${theme}`, path: '/products', widths: [375, 1280],
    act: async page => {
      if (theme === 'light') { await page.locator('.rv-topbar-theme').click(); await page.locator('html[data-theme="light"]').waitFor() }
      await page.locator('.rr-qbtn[title="Fiyatı hızlı düzenle"]').first().click()
      const cell = page.locator('.rr-modal.rr-qe-modal .rr-pc-row input.rr-mx-in').first()
      await cell.waitFor()
      await cell.focus(); await cell.fill('4,5'); await cell.blur()
      await page.locator('.rr-modal.rr-qe-modal .rv-draftbar-save').click()
      await page.locator('[role="alertdialog"] .rv-draftbar-warn').waitFor()
    },
  })),
  // The products list's selection bar (owner, 18 Dec 2026): two cards picked, the bar alone, its panel and the tag list open; 1024 and
  // 800 px are the narrower bars (the panel in two columns), 375 px the dock's Toplu İşlemler sheet. Both themes.
  ...['dark', 'light'].flatMap(theme => [null, ...productSelectionGroups].map(group => ({
    name: `products-selection-${group ? productSelectionSlug(group) : 'bar'}-${theme}`, path: '/products', widths: group ? [375, 800, 1024, 1280] : [375, 800, 1024, 1280, 1920],
    act: async page => {
      if (theme === 'light') { await page.locator('.rv-topbar-theme').click(); await page.locator('html[data-theme="light"]').waitFor() }
      await pickProducts(page)
      if (group) await openProductSelectionGroup(page, group)
    },
  }))),
  // Stok ve Fiyatı Gönder (StockResendDialog) from the selection bar: "Ne Gönderilsin?" on Stok, Fiyat and Stok ve Fiyat, the
  // marketplaces (a closed one off with its reason), the change table (Pazaryerinde Şu An → Gönderilecek). Both themes; nothing is sent.
  ...['dark', 'light'].flatMap(theme => ['stock', 'price', 'both'].map(mode => ({
    name: `products-send-${mode}-${theme}`, path: '/products', widths: [375, 1280],
    act: async page => {
      if (theme === 'light') { await page.locator('.rv-topbar-theme').click(); await page.locator('html[data-theme="light"]').waitFor() }
      await pickProducts(page)
      await openProductSelectionGroup(page, 'Pazaryeri')
      await page.getByRole('menuitem', { name: /Stok ve Fiyatı Gönder/ }).click()
      await page.locator('.srs-modal .srs-markets').waitFor()
      // From 1024 px up every marketplace tab is whole on one line: the bar never scrolls.
      const overflow = await page.locator('.srs-modal .srs-tablist').evaluate(el => el.scrollWidth - el.clientWidth)
      if ((page.viewportSize()?.width ?? 0) >= 1024 && overflow > 0) throw new Error(`The marketplace tabs overflow by ${overflow} px`)
      // The window always opens on Stok; Fiyat or Stok ve Fiyat is chosen in it.
      if (mode !== 'stock') {
        await page.getByRole('radio', { name: mode === 'price' ? 'Fiyat' : 'Stok ve Fiyat', exact: true }).click()
        await page.locator(`.srs-modal .srs-tblwrap`).waitFor()
        await page.waitForFunction(text => document.querySelector('.srs-modal .rr-m-foot .rr-note')?.textContent?.includes(text), mode === 'price' ? ', Fiyat,' : 'Stok ve Fiyat')
      }
      await page.waitForTimeout(300)
    },
  }))),
  // Satışa Aç / Kapat on one marketplace (owner, 16 Dec 2026): the PttAVM mark's menu (a sheet on the phone), its confirmation, and
  // the selection's window for opening and closing. Both themes; nothing is sent.
  ...['dark', 'light'].flatMap(theme => ['menu', 'lost', 'cut', 'confirm', 'open', 'close'].map(step => ({
    name: `products-sale-${step}-${theme}`, path: '/products', widths: [375, 768, 1300, 1440],
    act: async page => {
      if (theme === 'light') { await page.locator('.rv-topbar-theme').click(); await page.locator('html[data-theme="light"]').waitFor() }
      if (['menu', 'lost', 'cut', 'confirm'].includes(step)) {
        // lost: a product Trendyol no longer finds, whose menu also has Eşleştirmeyi Dene and Bağlantıyı Kopar; cut: Bağlantıyı Geri Al.
        const onTrendyol = { lost: 'RVN-BLZ-0918', cut: 'RVN-ATL-0921' }[step]
        const row = page.locator('main table.rr-ptbl tbody tr', { hasText: onTrendyol ?? 'RVN-TSH-0042' })
        const mark = row.locator(`.rr-pm[aria-label^="${onTrendyol ? 'Trendyol' : 'PttAVM'}"]`)
        // Scrolled to first: a scroll that ends after the click would close the menu again (useCloseOnScroll).
        await mark.scrollIntoViewIfNeeded()
        await page.waitForTimeout(200)
        await mark.click()
        await page.locator('.rr-sale-menu').waitFor()
        if (step === 'confirm') { await page.getByRole('menuitem', { name: /Satışa Aç$/ }).click(); await page.locator('.rv-confirm-dialog').waitFor() }
      } else {
        await pickProducts(page)
        await openProductSelectionGroup(page, 'Durum')
        await page.getByRole('menuitem', { name: /Satış Durumunu Güncelle/ }).click()
        await page.getByRole('radio', { name: step === 'open' ? /^Satışa Aç/ : /^Satışa Kapat/ }).click()
        await page.locator('.rr-sale-modal .rr-sale-stores').waitFor()
      }
      await page.waitForTimeout(300)
    },
  }))),
  // The product editor's price, cost and stock boxes as Turkish text boxes (B1), "1.250" typed in a variant's sale price
  // and "1.25" in its list price (marked unreadable), in both themes.
  ...['dark', 'light'].map(theme => ({
    name: `product-editor-number-boxes-${theme}`, path: '/products/p1', widths: [375, 1280],
    act: async page => {
      if (theme === 'light') { await page.locator('.rv-topbar-theme').click(); await page.locator('html[data-theme="light"]').waitFor() }
      // The card's own Satış Fiyatı (shown at every width), then the variant table where it is shown (not on a phone).
      const card = page.locator('label:has(> span:text-is("Satış Fiyatı")) input, label:has-text("Satış Fiyatı") input[inputmode="decimal"]').first()
      await card.waitFor()
      await card.fill('1.250')
      const sale = page.locator('input[aria-label$=" satış fiyatı"]').first()
      if (await sale.isVisible()) {
        await sale.fill('1.250')
        await page.locator('input[aria-label$=" liste fiyatı"]').first().fill('1.25')
        await page.locator('input[aria-label$=" liste fiyatı"][aria-invalid="true"]').first().waitFor()
        await sale.evaluate(element => element.scrollIntoView({ block: 'center' }))
      } else await card.evaluate(element => element.scrollIntoView({ block: 'center' }))
    },
  })),
  {
    name: 'product-image-zoom', path: '/products/p1', widths: [375, 1280],
    act: async page => {
      const tiles = page.locator('.media-preview-strip figure.image-preview-card.media-sortable')
      await tiles.first().waitFor()
      await tiles.nth(1).locator('button.image-zoom-btn').click()
      await page.locator('.rr-modal.rr-img .rr-img-preview img').waitFor()
    },
  },
  {
    name: 'product-media-clear', path: '/products/p1', widths: [1280],
    act: async page => {
      await page.locator('.product-media-clear-all-button').click()
      // Tümünü Temizle asks first: the window's own button confirms.
      await page.locator('.rr-modal').getByRole('button', { name: 'Tümünü Temizle' }).click()
      await page.locator('.product-media-clear-all-button').waitFor({ state: 'detached' })
    },
  },
  {
    name: 'product-platform-update', path: '/products/p1', widths: [375, 1280],
    skip: 'the Platform Güncelleme button sits in the Ürün kaydetme sticky bar, which p1 never shows (display: none at 1280, absent at 375; typing a name does not open it): the fixture needs an edited product state',
    act: async page => {
      await page.locator('button[role="tab"][data-step="4"]').click()
      await page.locator('.platform-update-settings').click()
      await page.locator('.platform-update-modal .publish-selection-footer').waitFor()
    },
  },
  // The same window in the light theme, scrolled to the end: the cards end above the footer bar, never under it.
  {
    name: 'product-platform-update-light', path: '/products/p1', widths: [375, 1280],
    skip: 'the Platform Güncelleme button sits in the Ürün kaydetme sticky bar, which p1 never shows (display: none at 1280, absent at 375; typing a name does not open it): the fixture needs an edited product state',
    act: async page => {
      await page.locator('.rv-topbar-theme').click()
      await page.locator('html[data-theme="light"]').waitFor()
      await page.locator('button[role="tab"][data-step="4"]').click()
      await page.locator('.platform-update-settings').click()
      await page.locator('.platform-update-modal > footer.publish-selection-footer').waitFor()
      await page.locator('.platform-update-modal .product-publish-popup-body').evaluate(body => { body.scrollTop = body.scrollHeight })
    },
  },
  {
    name: 'orders-shopify-invoice-status', path: '/orders', widths: [375, 1280],
    act: async page => {
      await page.locator('tr', { hasText: '#1048' }).locator('.rr-inv-trigger').click()
      // A real click would scroll the menu item into view, and the menu closes when the page scrolls.
      await page.getByRole('menuitem', { name: 'Fatura Durumunu Değiştir' }).dispatchEvent('click')
      await page.getByRole('dialog').getByLabel('Yeni Fatura Durumu').waitFor()
    },
  },
  {
    name: 'invoices-shopify-invoice-status', path: '/invoices', widths: [375, 1280],
    act: async page => {
      await page.locator('article.invoice-reference-row').filter({ hasText: '#RV-1048' }).getByRole('button', { name: 'Detayları Aç' }).click()
      await page.locator('.invoice-detail-modal').getByRole('button', { name: 'Fatura Durumunu Değiştir' }).click()
      await page.getByRole('dialog').getByLabel('Yeni Fatura Durumu').waitFor()
    },
  },
  // Promosyon Kârlılık Analizi: the commission tariff with its filter card (dark and light), Toplu Seçim open, and Plus.
  { name: 'promotions', path: '/promotions', widths: [375, 1280] },
  {
    name: 'promotions-light', path: '/promotions', widths: [375, 1280],
    act: async page => {
      await page.locator('.commission-filters').waitFor({ state: 'attached' })
      await page.locator('.rv-topbar-theme').click()
      await page.locator('html[data-theme="light"]').waitFor()
    },
  },
  {
    name: 'promotions-bulk', path: '/promotions', widths: [375, 1280],
    act: async page => {
      await page.locator('.commission-bulk-trigger').click()
      // The choice is a picker now (not a native select): open it and take its second option.
      await page.locator('.commission-bulk-popover .pm-trigger').first().click()
      await page.getByRole('option').nth(1).click()
      await page.locator('.commission-bulk-popover').waitFor()
    },
  },
  { name: 'promotions-plus', path: '/promotions?tab=plus', widths: [375, 1280] },
  // A cancellation's products in the Ayrıntı box (NotificationStockReturns): in the bell, both themes (the notification center lists the log, not the live notices: its fixtures hold no cancellation row).
  ...['dark', 'light'].flatMap(theme => [
    {
      name: `stock-returns-bell-${theme}`, path: '/dashboard',
      act: async page => {
        if (theme === 'light') { await page.locator('.rv-topbar-theme').click(); await page.locator('html[data-theme="light"]').waitFor() }
        await page.getByRole('button', { name: 'Bildirim geçmişini aç' }).click()
        await page.locator('.rv-notification-history-item', { hasText: 'Sipariş İptal Edildi' }).locator('.rv-notification-open').click()
        await page.locator('.rv-stock-returns').first().waitFor()
      },
    },
  ]),
  // A refusal report in the bell (13 Dec 2026): every row's toggle sits clear of the row's text, hint and opened list, in the bell's row and the phone sheet.
  {
    name: 'bell-refusal-report', path: '/dashboard', widths: [375, 1280],
    act: async page => {
      const report = { notes: [], blocks: [{ name: 'Hepsiburada', status: 'not-sent', rows: [
        { text: '7 rengin tamamı güncellenemedi', items: ['Yeşil', 'Siyah', 'Bordo', 'Lacivert', 'Gri', 'Bej', 'Ekru'], itemsLabel: 'Renkleri' },
        { text: '42 varyant: MEDIA: 3. görsel için verilen linkte geçerli bir görsel yer almalıdır', hint: 'Gönderilen görsel sırasındaki 3. görselin linki; kartın görsellerini aynı sırayla kontrol edin', items: Array.from({ length: 42 }, (_, i) => `SLR007VCD${String(i).padStart(2, '0')}`), itemsLabel: 'Varyantları' }] }] }
      const seed = [{ recorded: true, id: 'r1', message: 'Hepsiburada ürün güncellemesi reddedildi.', kind: 'error', createdAt: '2026-10-20T06:26:00.000Z', read: false, title: 'Ürün Güncellenemedi', platformCode: 'HEPSIBURADA', report }]
      await page.evaluate(([k, v]) => { localStorage.setItem(k, v); window.dispatchEvent(new StorageEvent('storage', { key: k })) }, ['ravencia.notification-history@t1:u1', JSON.stringify(seed)])
      await page.getByRole('button', { name: 'Bildirim geçmişini aç' }).click()
      const item = page.locator('.rv-notification-history-item', { hasText: 'Ürün Güncellenemedi' })
      await item.locator('.rv-notification-open').click()
      for (const open of [false, true]) {
        if (open) for (const toggle of await page.locator('.rv-toast-row-more').all()) await toggle.click()
        const clash = await page.evaluate(() => [...document.querySelectorAll('.rv-toast-row')].flatMap(row => {
          const toggle = row.querySelector('.rv-toast-row-more')?.getBoundingClientRect()
          if (!toggle) return []
          return [...row.querySelectorAll('.rv-toast-row-text, .rv-toast-row-hint, .rv-toast-row-detail:not([hidden])')].flatMap(part => {
            const box = part.getBoundingClientRect()
            return box.left < toggle.right - 0.5 && toggle.left < box.right - 0.5 && box.top < toggle.bottom - 0.5 && toggle.top < box.bottom - 0.5 ? [part.className] : []
          })
        }))
        if (clash.length) throw new Error(`toggle overlaps ${clash.join(', ')} (${open ? 'open' : 'closed'})`)
      }
    },
  },
  // The two-factor reminder strip above the page (MfaReminder, IND-002): an owner without an authenticator, optional and required, both themes.
  ...[['reminder', { twoFactorEnabled: false, mfaRequired: false }], ['required', { twoFactorEnabled: false, mfaRequired: true }]].flatMap(([kind, me]) => ['dark', 'light'].map(theme => ({
    name: `mfa-${kind}-${theme}`, path: '/orders', me,
    act: async page => {
      if (theme === 'light') { await page.locator('.rv-topbar-theme').click(); await page.locator('html[data-theme="light"]').waitFor() }
      await page.locator('.rv-mfa-reminder').first().waitFor()
    },
  }))),
  // Queue phase 2: Admin Paneli › Sunucu › Kuyruk ve Kota with the dispatcher's work-type lanes (the default) and the earlier flexible lanes, both themes.
  ...['flexible', 'dispatcher'].flatMap(model => ['dark', 'light'].map(theme => ({
    name: `queue-${model}-${theme}`, path: '/admin/sunucu?bolum=kuyruk', me: { platformAdministrator: true }, widths: [375, 1280],
    api: model === 'flexible' ? [['GET /platform/queue/lanes', flexibleLaneMetrics]] : [],
    act: async page => {
      if (theme === 'light') { await page.locator('.rv-topbar-theme').click(); await page.locator('html[data-theme="light"]').waitFor() }
      await page.locator('.qq-table').first().waitFor()
    },
  }))),
]
