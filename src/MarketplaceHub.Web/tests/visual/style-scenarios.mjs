// The screens and states of the computed-style snapshot (style-snapshot.mjs). A scenario is { name, path, act?, hover?, me? }
// like scenarios.mjs (the same mocked API, the same frozen clock); `hover` is a selector the pointer rests on, so a :hover
// style is part of the snapshot. A screen gets its resting state at every width plus named states: hover, keyboard focus,
// the other theme, an open picker, a window. Add the screens of the next CSS change here BEFORE changing the CSS.
import { bothPricesStates, openBothPrices } from './quick-edit-both.mjs'
import { wideMatrixApi } from './quick-edit-wide.mjs'
import { openProductSelectionGroup, pickProducts, productSelectionGroups, productSelectionSlug, scenarios as captureScenarios } from './scenarios.mjs'
import { monitoring } from './fixtures/monitoring.mjs'

export const styleWidths = [1440, 1024, 390]

const light = async page => {
  await page.locator('.rv-topbar-theme').click()
  await page.locator('html[data-theme="light"]').waitFor()
}
// Keyboard focus: Tab from the page's first control `count` times (a :focus-visible style needs a keyboard).
const tabTo = count => async page => {
  await page.locator('.ss-page').first().waitFor()
  await page.locator('body').click({ position: { x: 1, y: 1 } })
  for (let index = 0; index < count; index += 1) await page.keyboard.press('Tab')
}

// Ayarlar (settings-sade.css, the .ss-* classes): the group tabs and one pane per section.
const settingsTabs = ['', 'sessions', 'alerts', 'users', 'database', 'offsite', 'ai', 'sender', 'dims', 'designer', 'read', 'palette', 'themes', 'notify']
// The installation's alarm e-mail and backup are the same .ss-* sections on the Sunucu page of the Admin Paneli.
const serverTabs = { alerts: 'alarm', offsite: 'yedek' }
const settingsPath = tab => (serverTabs[tab] ? `/admin/sunucu?bolum=${serverTabs[tab]}` : tab ? `/settings?tab=${tab}` : '/settings')
const settingsName = tab => `settings-${tab || 'auth'}`

const settings = [
  ...settingsTabs.map(tab => ({ name: settingsName(tab), path: settingsPath(tab) })),
  ...['', 'users', 'database', 'alerts', 'designer', 'themes'].map(tab => ({ name: `${settingsName(tab)}-light`, path: settingsPath(tab), act: light })),
  // Hover: a section button, a group tab, a list row.
  { name: 'settings-sessions-hover-button', path: settingsPath('sessions'), hover: '.ss-pane .ss-btn' },
  { name: 'settings-alerts-hover-primary', path: settingsPath('alerts'), hover: '.ss-btn.is-primary' },
  { name: 'settings-auth-hover-group-tab', path: settingsPath(''), hover: '.ss-gtabs > button:not(.is-on)' },
  { name: 'settings-sessions-hover-section-tab', path: settingsPath('sessions'), hover: '.ss-seg > button:not(.is-on)' },
  { name: 'settings-designer-hover-library', path: settingsPath('designer'), hover: '.ss-lib-it' },
  { name: 'settings-themes-hover-pick', path: settingsPath('themes'), hover: '.ss-th-pick' },
  // Keyboard focus on the first controls.
  { name: 'settings-alerts-focus-1', path: settingsPath('alerts'), act: tabTo(1) },
  { name: 'settings-alerts-focus-8', path: settingsPath('alerts'), act: tabTo(8) },
  { name: 'settings-users-focus-5', path: settingsPath('users'), act: tabTo(5) },
  { name: 'settings-palette-focus-6', path: settingsPath('palette'), act: tabTo(6) },
  // Open states: a section's picker, a field's help, a window.
  {
    name: 'settings-ai-picker', path: settingsPath('ai'),
    act: async page => { await page.locator('.ss-pane .pm-trigger').first().click(); await page.getByRole('listbox').first().waitFor() },
  },
  {
    name: 'settings-alerts-field-help', path: settingsPath('alerts'),
    act: async page => { await page.getByRole('button', { name: 'Uygulama Şifresi: açıklama' }).click(); await page.locator('.field-help[aria-expanded="true"]').waitFor() },
  },
  {
    name: 'settings-users-add-window', path: settingsPath('users'),
    act: async page => { await page.getByRole('button', { name: 'Kullanıcı Ekle' }).click(); await page.getByRole('dialog').waitFor() },
  },
  {
    name: 'settings-users-manage-window', path: settingsPath('users'),
    act: async page => { await page.getByRole('button', { name: 'Yönet' }).first().click(); await page.getByRole('dialog').waitFor() },
  },
  {
    name: 'settings-sessions-end-window', path: settingsPath('sessions'),
    act: async page => { await page.getByRole('button', { name: 'Oturumu Sonlandır' }).first().click(); await page.getByRole('dialog').waitFor() },
  },
  // The label designer's inspector (Genel / Yazı / Barkod) appears once a block on the paper is selected.
  ...[['block', 0], ['block-text', 1], ['block-barcode', 2]].map(([name, tab]) => ({
    name: `settings-designer-${name}`, path: settingsPath('designer'),
    act: async page => {
      await page.locator('.ss-dz-canvas .shipping-designer-block').first().click()
      await page.locator('.ss-itabs').waitFor()
      if (tab) await page.locator('.ss-itabs button').nth(tab).click()
    },
  })),
  {
    name: 'settings-read-picker', path: settingsPath('read'),
    act: async page => { await page.locator('.ss-pick-btn').first().click(); await page.locator('.ss-pick-menu').waitFor() },
  },
  {
    name: 'settings-database-selected', path: settingsPath('database'),
    act: async page => { await page.getByRole('button', { name: 'Tümünü Seç' }).first().click(); await page.locator('.ss-cb:checked').first().waitFor() },
  },
]

// The other screens of the panel, as the guard of a change whose selectors might reach beyond their screen: the same scenarios
// as capture.mjs (at the widths above), named guard-<name>.
const guarded = ['sign-in', 'dashboard', 'orders', 'returns', 'products', 'invoices', 'questions', 'integrations', 'jobs', 'promotions']
const guard = captureScenarios.filter(scenario => guarded.includes(scenario.name)).map(({ widths, ...scenario }) => ({ ...scenario, name: `guard-${scenario.name}` }))

// İşlem Takibi (src/features/operations) and the small shared pieces that show up on it: every main tab, the windows its
// links open, hover and focus, the other theme, and the empty, failing and long-list answers.
const jobsPath = tab => (tab ? `/jobs?sekme=${tab}` : '/jobs')
// Kuyruk ve Kota, whose view and window share the operations sheets, is a tab of Admin Paneli › Sunucu.
const queuePage = { path: '/admin/sunucu?bolum=kuyruk', me: { platformAdministrator: true } }
const fixture = matcher => monitoring.find(([name]) => name === matcher)[1]
const emptyList = { items: [], nextCursor: null, hasMore: false, totalCount: 0, supportedFilters: null }
const failing = pattern => page => page.route(pattern, route => route.fulfill({ status: 500, contentType: 'application/json', body: JSON.stringify({ title: 'Sunucu hatası' }) }))
const openNth = (selector, index, waitFor) => async page => {
  await page.locator(selector).nth(index).click()
  await page.locator(waitFor).first().waitFor()
}
// Tab moves the page; the top bar hides and shows with the scroll direction, so the page is put back at its top before it is read.
const settleScroll = async page => { await page.evaluate(() => window.scrollTo(0, 0)); await page.waitForTimeout(400) }
const healthOpeners = '.rr-mx-open, a.rr-link, .rr-mx-foot-link, .psm-stop'
const monitorWithOffers = { ...fixture('GET /price-stock-monitor'), connections: fixture('GET /price-stock-monitor').connections.map(row => (row.platformCode === 'HEPSIBURADA' ? { ...row, invalidOffers: 3 } : row)) }
const invalidOffer = (index, reasonCode, reasonSummary) => ({ offerId: `o-${index}`, variantId: `v-${index}`, productId: `p-${index}`, sku: `SKU-${index}`, barcode: `869000000${index}`, productTitle: index === 2 ? 'Kışlık Yonca Çiçek Desenli Uzun Kollu Örme Elbise Çok Uzun Bir Ürün Adı' : `Ürün ${index}`, variantLabel: 'Bej / 38', reasonCode, reasonSummary, panelListPrice: 1299, panelSalePrice: 999, offerListPrice: 899, offerSalePrice: null, currency: 'TRY', lastSeenAt: '2026-10-20T06:10:00Z' })
const invalidOffersApi = [
  ['GET /price-stock-monitor', monitorWithOffers],
  ['^/price-stock-monitor/[^/]+/invalid-offers$', { items: [invalidOffer(1, 'CHANNEL_OFFER_INVALID', 'Fiyat girilmemiş'), invalidOffer(2, 'HEPSIBURADA_LISTING_LINK_REQUIRED', 'Bağlantı gerekli'), invalidOffer(3, 'CHANNEL_OFFER_INVALID', 'Liste fiyatı düşük')], page: 1, pageSize: 50, totalCount: 3, filteredCount: 3, reasons: [{ reasonCode: 'CHANNEL_OFFER_INVALID', count: 2 }, { reasonCode: 'HEPSIBURADA_LISTING_LINK_REQUIRED', count: 1 }], reasonCodes: ['CHANNEL_OFFER_INVALID', 'HEPSIBURADA_LISTING_LINK_REQUIRED'] }],
]
const attempt = (index, kind, errorCode, errorSummary) => ({ jobId: `job-0${index}`, jobType: kind, attemptedAt: `2026-10-20T0${index}:10:00Z`, class: index % 2 ? 'marketplace' : 'rateLimited', errorCode, errorSummary })
const attemptsApi = [['^/api-health-signals/[^/]+/attempts$', {
  totals: { attempts: 248, failed: 12, remoteSide: 5, ourSide: 2, rateLimited: 5, workflowWait: 0 },
  items: [attempt(1, 'PRICE_INVENTORY_SYNC', 'RATE_LIMITED', 'Hız sınırına takıldı'), attempt(2, 'ORDER_SYNC', null, null), attempt(3, 'PRICE_INVENTORY_SYNC', 'HTTP_503', 'Pazaryeri geçici olarak hizmet vermiyor, bu çok uzun bir hata özetidir ve satıra sığmayabilir')],
  page: 1, pageSize: 50, totalCount: 3, classes: ['marketplace', 'ours', 'rateLimited', 'workflowOther'],
}]]
const longActivity = { ...fixture('GET /product-activity'), items: Array.from({ length: 4 }, (_, round) => fixture('GET /product-activity').items.map(item => ({ ...item, id: `${item.id}-${round}` }))).flat() }
longActivity.totalCount = longActivity.items.length

const operations = [
  ...['', 'sorunlar', 'loglar', 'api-saglik', 'pazaryeri-karsilastirma', 'bildirimler'].map(tab => ({ name: `ops-${tab || 'jobs'}`, path: jobsPath(tab) })),
  { name: 'ops-queue', ...queuePage },
  { name: 'ops-loglar-sends', path: '/jobs?sekme=loglar&kayit=gonderimler' },
  { name: 'ops-sorunlar-seen', path: jobsPath('sorunlar'), act: async page => { await page.getByRole('tab', { name: /^Görülenler/ }).click(); await page.waitForTimeout(300) } },
  { name: 'ops-sorunlar-history', path: jobsPath('sorunlar'), act: async page => { await page.getByRole('tab', { name: /^Geçmiş/ }).click(); await page.waitForTimeout(300) } },
  ...['jobs', 'sorunlar', 'loglar', 'api-saglik', 'pazaryeri-karsilastirma', 'bildirimler'].map(tab => ({ name: `ops-${tab}-light`, path: jobsPath(tab === 'jobs' ? '' : tab), act: light })),
  { name: 'ops-queue-light', ...queuePage, act: light },
  // Windows the Jobs links open.
  { name: 'ops-health-problems-window', path: jobsPath('api-saglik'), act: openNth(healthOpeners, 1, '.md-modal') },
  { name: 'ops-health-error-rate-window', path: jobsPath('api-saglik'), api: attemptsApi, act: openNth(healthOpeners, 12, '.md-modal') },
  { name: 'ops-health-rate-limit-window', path: jobsPath('api-saglik'), api: attemptsApi, act: openNth(healthOpeners, 13, '.md-modal') },
  { name: 'ops-health-lag-window', path: jobsPath('api-saglik'), act: openNth(healthOpeners, 10, '.rr-modal') },
  { name: 'ops-queue-failures-window', ...queuePage, act: openNth('.qq-fail-link', 0, '.qf-modal') },
  { name: 'ops-queue-failures-orders-window', ...queuePage, act: openNth('.qq-fail-link', 1, '.qf-modal') },
  { name: 'ops-comparison-result', path: jobsPath('pazaryeri-karsilastirma'), act: async page => { await page.locator('.mpc-card-open').first().click(); await page.waitForTimeout(600) } },
  { name: 'ops-notifications-detail', path: jobsPath('bildirimler'), act: async page => { await page.locator('.ncl-btn', { hasText: 'Ayrıntı' }).first().click(); await page.locator('.ncl-detail').first().waitFor() } },
  { name: 'ops-comparison-result-open-all', path: jobsPath('pazaryeri-karsilastirma'), act: async page => { await page.locator('.mpc-card-open').first().click(); await page.locator('.mpc-open-all').click(); await page.waitForTimeout(600) } },
  { name: 'ops-comparison-history-window', path: jobsPath('pazaryeri-karsilastirma'), act: async page => { await page.locator('.mpc-card-history').click(); await page.locator('.mpc-history li').first().waitFor() } },
  { name: 'ops-comparison-start-window', path: jobsPath('pazaryeri-karsilastirma'), act: async page => { await page.getByRole('button', { name: /Karşılaştırma Başlat/ }).first().click(); await page.locator('.mpc-start').waitFor() } },
  { name: 'ops-health-offers-window', path: jobsPath('api-saglik'), api: invalidOffersApi, act: async page => {
    await page.locator('.rr-mx-open').nth(1).click(); await page.locator('.md-modal').waitFor()
    await page.getByRole('button', { name: /Gönderilemeyen Teklifler/ }).click(); await page.locator('.md-tbl .md-pick').first().waitFor()
  } },
  { name: 'ops-notifications-filter-on', path: jobsPath('bildirimler'), act: async page => { await page.locator('.ncl-toolbar .jobs-reference-status-summary > span[role="button"]').first().click(); await page.waitForTimeout(300) } },
  // Hover and focus.
  { name: 'ops-loglar-hover-kind', path: jobsPath('loglar'), hover: '.pal-kind' },
  { name: 'ops-loglar-hover-row', path: jobsPath('loglar'), hover: '.psl-row' },
  { name: 'ops-loglar-hover-product', path: jobsPath('loglar'), hover: '.pal-product-link' },
  { name: 'ops-notifications-hover-button', path: jobsPath('bildirimler'), hover: '.ncl-btn' },
  { name: 'ops-notifications-hover-status', path: jobsPath('bildirimler'), hover: '.ncl-toolbar .jobs-reference-status-summary > span[role="button"]' },
  { name: 'ops-queue-hover-fail', ...queuePage, hover: '.qq-fail-link' },
  { name: 'ops-comparison-hover-open', path: jobsPath('pazaryeri-karsilastirma'), hover: '.mpc-card-open' },
  { name: 'ops-health-problems-hover-tab', path: jobsPath('api-saglik'), act: openNth(healthOpeners, 1, '.md-modal'), hover: '.md-tabs button:not(.md-on)' },
  { name: 'ops-health-hover-open', path: jobsPath('api-saglik'), hover: '.rr-mx-open' },
  { name: 'ops-notifications-focus', path: jobsPath('bildirimler'), act: async page => { await page.locator('body').click({ position: { x: 1, y: 1 } }); for (let index = 0; index < 22; index += 1) await page.keyboard.press('Tab'); await settleScroll(page) } },
  { name: 'ops-loglar-focus', path: jobsPath('loglar'), act: async page => { await page.locator('body').click({ position: { x: 1, y: 1 } }); for (let index = 0; index < 20; index += 1) await page.keyboard.press('Tab'); await settleScroll(page) } },
  // Empty, failing and long answers.
  { name: 'ops-notifications-empty', path: jobsPath('bildirimler'), api: [['GET /notifications', emptyList], ['GET /notifications/summary', { total: 0, unread: 0, errors: 0 }]] },
  { name: 'ops-notifications-error', path: jobsPath('bildirimler'), before: failing('**/api/v1/notifications?**') },
  { name: 'ops-loglar-empty', path: jobsPath('loglar'), api: [['GET /product-activity', emptyList], ['GET /product-activity/counts', []]] },
  { name: 'ops-loglar-error', path: jobsPath('loglar'), before: failing('**/api/v1/product-activity?**') },
  { name: 'ops-loglar-long', path: jobsPath('loglar'), api: [['GET /product-activity', longActivity]] },
  { name: 'ops-sorunlar-empty', path: jobsPath('sorunlar'), api: [['GET /operational-issues', { items: [], page: 1, pageSize: 50, totalCount: 0, counts: { open: 0, seen: 0, history: 0, connections: [] } }]] },
  { name: 'ops-health-empty', path: jobsPath('api-saglik'), api: [['GET /api-health-signals', []]] },
  { name: 'ops-comparison-empty', path: jobsPath('pazaryeri-karsilastirma'), api: [['GET /marketplace-comparisons', []]] },
  { name: 'ops-comparison-error', path: jobsPath('pazaryeri-karsilastirma'), before: failing('**/api/v1/marketplace-comparisons?**') },
]

// Small shared pieces: the notification toast (Ayarlar › Bildirimler fires one of each tone), the bell's history, the session window.
const toasts = ['Başarılı', 'Bekliyor', 'Başarısız'].map(name => ({
  name: `toast-${name === 'Başarılı' ? 'success' : name === 'Bekliyor' ? 'pending' : 'error'}`, path: settingsPath('notify'),
  act: async page => { await page.getByRole('button', { name, exact: true }).click(); await page.locator('.app-toast').first().waitFor() },
}))
const sessionExpired = [
  { name: 'session-expired', path: jobsPath(''), act: expireSession },
  { name: 'session-expired-light', path: jobsPath(''), act: async page => { await light(page); await expireSession(page) } },
]
async function expireSession(page) {
  await page.route('**/api/**', route => route.fulfill({ status: 401, contentType: 'application/json', body: JSON.stringify({ title: 'Oturum yok' }) }))
  await page.locator('.jobs-reference-refresh').first().click()
  await page.locator('.rv-session-expired').waitFor()
}

// A state that a width does not have (a table that is cards on a phone has no sort header) is taken as it stands: the step is
// tried for 12 s and its name is printed when it does not open, and both snapshots of a comparison see the same page.
// A panel that takes the focus when it opens, and a tab strip whose edge fade follows its scroll, differ between two runs of one build:
// the page is put at rest (nothing focused, every strip at its start) before it is read. Focus scenarios keep their focus.
const calm = async page => {
  await page.evaluate(() => { document.activeElement?.blur?.(); for (const element of document.querySelectorAll('*')) if (element.scrollLeft) element.scrollLeft = 0 })
  await page.waitForTimeout(400)
}
const soft = scenario => ({
  ...scenario,
  ...(scenario.hover ? { hoverOptional: true } : {}),
  act: async page => {
    page.setDefaultTimeout(12000)
    try { await scenario.act?.(page) } catch (error) { console.log(`state not opened, taken as it stands: ${scenario.name}@${page.viewportSize()?.width} (${String(error.message).split('\n')[0]})`) } finally { page.setDefaultTimeout(30000) }
    if (scenario.hover && !await page.locator(scenario.hover).first().isVisible()) console.log(`nothing to hover, taken as it stands: ${scenario.name}@${page.viewportSize()?.width} (${scenario.hover})`)
    if (!/focus/.test(scenario.name)) await calm(page)
    // Tooltips mount into <body> in the order their effects ran (it differs between two runs): the portaled spans are put in a fixed order.
    await page.evaluate(() => { const tips = [...document.body.children].filter(element => element.tagName === 'SPAN' && /-tip\b/.test(element.className)); const key = element => `${element.className}|${element.textContent}`; for (const element of tips.sort((a, b) => (key(a) < key(b) ? -1 : 1))) document.body.append(element) })
  },
})

// Raporlar (features/reports/reports.css): every view in both themes, the period and tip states.
const reportViews = ['', 'profit', 'payouts', 'orders', 'products', 'stock', 'ops', 'customers', 'geo']
const reportsPath = view => (view ? `/reports?view=${view}` : '/reports')
const reports = [
  ...reportViews.flatMap(view => [
    { name: `rep-${view || 'overview'}`, path: reportsPath(view) },
    { name: `rep-${view || 'overview'}-light`, path: reportsPath(view), act: light },
  ]),
  { name: 'rep-overview-hover-tip', path: reportsPath(''), hover: '.reports-tip-trigger' },
  { name: 'rep-overview-tip-focus', path: reportsPath(''), act: async page => { await page.locator('.reports-tip-trigger').first().focus() } },
  { name: 'rep-overview-more', path: reportsPath(''), act: async page => { await page.locator('.reports-more').first().click(); await page.waitForTimeout(500) } },
  { name: 'rep-overview-week', path: reportsPath(''), act: async page => { await page.getByRole('button', { name: 'Bu Hafta' }).click(); await page.waitForTimeout(500) } },
  { name: 'rep-profit-hover-delta', path: reportsPath('profit'), hover: '.reports-kpi-delta-toggle' },
  { name: 'rep-profit-delta-open', path: reportsPath('profit'), act: async page => { await page.locator('.reports-kpi-delta-toggle').first().click(); await page.waitForTimeout(300) } },
  { name: 'rep-geo-world', path: reportsPath('geo'), act: async page => { await page.getByRole('button', { name: /Dünya/ }).click(); await page.waitForTimeout(600) } },
  { name: 'rep-geo-regions', path: reportsPath('geo'), act: async page => { await page.getByRole('button', { name: 'Bölgeler' }).click(); await page.waitForTimeout(400) } },
]

// Komisyon (features/marketplace/commission-tariffs.css, /promotions).
const commission = [
  { name: 'com-default', path: '/promotions' },
  { name: 'com-light', path: '/promotions', act: light },
  { name: 'com-plus', path: '/promotions?tab=plus' },
  { name: 'com-plus-light', path: '/promotions?tab=plus', act: light },
  { name: 'com-bulk', path: '/promotions', act: async page => { await page.locator('.commission-bulk-trigger').click(); await page.locator('.commission-bulk-popover').waitFor() } },
  { name: 'com-hover-sort', path: '/promotions', hover: '.commission-sort' },
  { name: 'com-hover-period', path: '/promotions', hover: '.commission-period-main' },
  { name: 'com-hover-badge', path: '/promotions', hover: '.unit-profit-badge' },
  { name: 'com-model-toggle', path: '/promotions', act: async page => { await page.locator('.commission-model-toggle').first().click(); await page.waitForTimeout(300) } },
  { name: 'com-badge-open', path: '/promotions', act: async page => { await page.locator('.unit-profit-badge').first().click(); await page.waitForTimeout(400); await page.evaluate(() => window.scrollTo(0, 0)); await page.waitForTimeout(400) } },
  { name: 'com-filters-focus', path: '/promotions', act: async page => { await page.locator('body').click({ position: { x: 1, y: 1 } }); for (let index = 0; index < 14; index += 1) await page.keyboard.press('Tab'); await page.evaluate(() => window.scrollTo(0, 0)); await page.waitForTimeout(400) } },
  { name: 'com-flash-tab', path: '/promotions', act: async page => { await page.getByRole('tab', { name: /Flash/ }).click(); await page.waitForTimeout(500) } },
  { name: 'com-advantage-tab', path: '/promotions', act: async page => { await page.getByRole('tab', { name: /Avantajlı/ }).click(); await page.waitForTimeout(500) } },
]

// Genel Bakış (features/dashboard/dashboard-sade.css): the Başlıkta Rakam cards, periods, store rows, tips.
const dashboard = [
  { name: 'dash-default', path: '/dashboard' },
  { name: 'dash-light', path: '/dashboard', act: light },
  { name: 'dash-card-2', path: '/dashboard', act: async page => { await page.getByRole('tab').nth(1).click(); await page.waitForTimeout(400) } },
  { name: 'dash-card-3', path: '/dashboard', act: async page => { await page.getByRole('tab').nth(2).click(); await page.waitForTimeout(400) } },
  { name: 'dash-card-2-light', path: '/dashboard', act: async page => { await light(page); await page.getByRole('tab').nth(1).click(); await page.waitForTimeout(400) } },
  { name: 'dash-week', path: '/dashboard', act: async page => { await page.getByRole('button', { name: 'Bu Hafta' }).click(); await page.waitForTimeout(500) } },
  { name: 'dash-month', path: '/dashboard', act: async page => { await page.getByRole('button', { name: 'Bu Ay' }).click(); await page.waitForTimeout(500) } },
  { name: 'dash-custom', path: '/dashboard', act: async page => { await page.getByRole('button', { name: 'Özel' }).click(); await page.waitForTimeout(500) } },
  { name: 'dash-row-open', path: '/dashboard', act: async page => { await page.locator('.rr-crow').first().click(); await page.waitForTimeout(400) } },
  { name: 'dash-tip-open', path: '/dashboard', act: async page => { await page.locator('.rr-op-q').first().click(); await page.waitForTimeout(400) } },
  { name: 'dash-hover-card', path: '/dashboard', hover: '[role="tab"]:not([aria-selected="true"])' },
  { name: 'dash-hover-row', path: '/dashboard', hover: '.rr-crow' },
  { name: 'dash-hover-period', path: '/dashboard', hover: '.rr-seg > button:not(.rr-on)' },
  { name: 'dash-focus', path: '/dashboard', act: async page => { await page.locator('body').click({ position: { x: 1, y: 1 } }); for (let index = 0; index < 12; index += 1) await page.keyboard.press('Tab'); await page.evaluate(() => window.scrollTo(0, 0)); await page.waitForTimeout(400) } },
]

// Ürünler (catalog/products-sade.css, products-responsive.css, products/quick-edit-matrix.css), Siparişler (marketplace/orders-sade.css,
// orders/order-metrics.css) and Entegrasyonlar (integration-settings-sade.css, integrations-sade.css).
const emptyPage = { items: [], totalCount: 0, hasMore: false, nextCursor: null, supportedFilters: ['labelPrinted'] }
const tabbed = (count, name) => async page => { await page.locator('body').click({ position: { x: 1, y: 1 } }); for (let index = 0; index < count; index += 1) await page.keyboard.press('Tab'); await page.evaluate(() => window.scrollTo(0, 0)); await page.waitForTimeout(400) }
const box = index => async page => { await page.locator('input[type="checkbox"]').nth(index).check({ force: true }); await page.waitForTimeout(300) }
const fromCapture = name => captureScenarios.find(scenario => scenario.name === name)
const productCaptures = ['products-quick-price', 'products-quick-stock', 'products-quick-edit-confirm-dark', 'products-quick-edit-confirm-light'].map(name => ({ ...fromCapture(name), name: `prod-${name.replace('products-', '')}`, widths: undefined }))
const products = [
  { name: 'prod-list', path: '/products' },
  { name: 'prod-list-light', path: '/products', act: light },
  { name: 'prod-empty', path: '/products', api: [['GET /products', emptyPage]] },
  ...['Satışa Açık', 'Taslak', 'Satışa Kapalı'].map((tab, index) => ({ name: `prod-tab-${index}`, path: '/products', act: async page => { await page.getByRole('tab', { name: new RegExp(`^${tab}`) }).click(); await page.waitForTimeout(500) } })),
  { name: 'prod-select-one', path: '/products', act: box(1) },
  { name: 'prod-select-two-light', path: '/products', act: async page => { await light(page); await box(1)(page); await box(2)(page) } },
  { name: 'prod-select-all', path: '/products', act: box(0) },
  { name: 'prod-filter-open', path: '/products', act: async page => { await page.locator('.rr-ftoggle').click(); await page.waitForTimeout(400) } },
  { name: 'prod-filter-dropdown', path: '/products', act: async page => { await page.locator('.rr-filters .rr-trigger').first().click(); await page.getByRole('option').first().waitFor(); await page.waitForTimeout(300) } },
  { name: 'prod-column-filter', path: '/products', act: async page => { await page.locator('.rr-fbtn').first().click(); await page.waitForTimeout(400) } },
  { name: 'prod-sort', path: '/products', act: async page => { await page.locator('.rr-sortbtn').first().click(); await page.waitForTimeout(500) } },
  { name: 'prod-row-menu', path: '/products', act: async page => { await page.locator('.rr-trigger', { hasText: 'İşlemler' }).first().click(); await page.waitForTimeout(400) } },
  // The selection bar (ProductSelectionBar.tsx): the bar with two cards picked, its panel and the tag list (the Toplu İşlemler sheet on a phone), light too.
  { name: 'prod-bar', path: '/products', act: pickProducts },
  ...productSelectionGroups.map(group => ({ name: `prod-bar-${productSelectionSlug(group)}`, path: '/products', act: async page => { await pickProducts(page); await openProductSelectionGroup(page, group) } })),
  { name: 'prod-bar-panel-light', path: '/products', act: async page => { await light(page); await pickProducts(page); await openProductSelectionGroup(page, 'Panel') } },
  // The list head's Toplu İşlemler over a filter (ProductFilterBulk): the same panel, hanging under the list head.
  { name: 'prod-head-bulk', path: '/products?status=ACTIVE', act: async page => { await page.locator('.rr-panel > .rr-panel-h .pbulk-open').click(); await page.locator('.pbulk-head .pbulk-mega').waitFor(); await page.waitForTimeout(300) } },
  { name: 'prod-variant-tip', path: '/products', act: async page => { await page.locator('.rr-varcell').first().click(); await page.waitForTimeout(500) } },
  { name: 'prod-hover-thumb', path: '/products', hover: '.rr-thumb' },
  { name: 'prod-hover-qbtn', path: '/products', hover: '.rr-qbtn' },
  { name: 'prod-hover-sort', path: '/products', hover: '.rr-sortbtn' },
  { name: 'prod-hover-colfilter', path: '/products', hover: '.rr-fbtn' },
  { name: 'prod-hover-copy', path: '/products', hover: '.rr-code-copy' },
  { name: 'prod-hover-metric', path: '/products', hover: '.rr-metric-btn' },
  { name: 'prod-focus', path: '/products', act: tabbed(16) },
  { name: 'prod-focus-late', path: '/products', act: tabbed(30) },
  ...productCaptures,
  { name: 'prod-quick-stock-typed', path: '/products', act: async page => { await page.locator('.rr-qbtn[title="Stoğu hızlı düzenle"]').first().click(); const cell = page.locator('.rr-modal.rr-qe-modal .rr-pc-row input.rr-mx-in').first(); await cell.waitFor(); await cell.fill('7'); await cell.blur(); await page.waitForTimeout(300) } },
  { name: 'prod-quick-stock-invalid', path: '/products', act: async page => { await page.locator('.rr-qbtn[title="Stoğu hızlı düzenle"]').first().click(); const cell = page.locator('.rr-modal.rr-qe-modal .rr-pc-row input.rr-mx-in').first(); await cell.waitFor(); await cell.fill('-9'); await cell.blur(); await page.waitForTimeout(300) } },
  { name: 'prod-quick-price-invalid', path: '/products', act: async page => { await page.locator('.rr-qbtn[title="Fiyatı hızlı düzenle"]').first().click(); const cell = page.locator('.rr-modal.rr-qe-modal .rr-pc-row input.rr-mx-in').first(); await cell.waitFor(); await cell.fill('0'); await cell.blur(); await page.waitForTimeout(300) } },
  { name: 'prod-quick-hover-cell', path: '/products', act: async page => { await page.locator('.rr-qbtn[title="Fiyatı hızlı düzenle"]').first().click(); await page.locator('.rr-modal.rr-qe-modal .rr-pc-row input.rr-mx-in').first().waitFor() }, hover: '.rr-modal.rr-qe-modal .rr-pc-row' },
  // Toplu Düzenleme: two ticked cells, one typed (unsaved) price and the pointer over an unticked cell, in both themes (the ticked, hover and changed looks of a cell).
  ...['dark', 'light'].map(theme => ({ name: `prod-quick-selected-${theme}`, path: '/products', act: async page => {
    if (theme === 'light') await light(page)
    await page.locator('.rr-qbtn[title="Fiyatı hızlı düzenle"]').first().click()
    const pairs = page.locator('.rr-modal.rr-qe-modal .rr-pc-row'); await pairs.first().waitFor()
    await pairs.nth(1).locator('input[type=checkbox]').check(); await pairs.nth(2).locator('input[type=checkbox]').check()
    const cell = pairs.nth(0).locator('input.rr-mx-in'); await cell.click(); await page.keyboard.press('Control+a'); await page.keyboard.type('2100,90'); await cell.blur()
    await pairs.nth(4).hover(); await page.waitForTimeout(300)
  } })),
  // Toplu Düzenleme with a model the columns do not fit: eight sizes, two variants of some sizes, a missing size. One line per colour, the list scrolls sideways (quick-edit-wide.mjs).
  ...['dark', 'light'].map(theme => ({ name: `prod-quick-wide-${theme}`, path: '/products', api: wideMatrixApi, act: async page => {
    if (theme === 'light') await light(page)
    await page.locator('.rr-qbtn[title="Fiyatı hızlı düzenle"]').first().click()
    const pairs = page.locator('.rr-modal.rr-qe-modal .rr-pc-row'); await pairs.first().waitFor()
    await pairs.nth(1).locator('input[type=checkbox]').check()
    const last = pairs.last().locator('input.rr-mx-in'); await last.focus(); await page.waitForTimeout(300)
  } })),
  // Toplu Düzenleme on "Satış ve Liste Fiyatı" (two boxes a cell): ticked cells, one changed sale price, one changed list price, İşlem with a percent
  // and its warning line; the usual model and the wide one (two variants of some sizes), in both themes (quick-edit-both.mjs).
  ...['dark', 'light'].flatMap(theme => [['prod-quick-both', undefined], ['prod-quick-both-wide', wideMatrixApi]].map(([name, api]) => ({ name: `${name}-${theme}`, path: '/products', api, act: async page => {
    if (theme === 'light') await light(page)
    await openBothPrices(page); await bothPricesStates(page); await page.waitForTimeout(300)
  } }))),
  { name: 'prod-quick-focus-cell', path: '/products', act: async page => { await page.locator('.rr-qbtn[title="Stoğu hızlı düzenle"]').first().click(); await page.locator('.rr-modal.rr-qe-modal .rr-pc-row input.rr-mx-in').first().focus() } },
  { name: 'prod-quick-stock-light', path: '/products', act: async page => { await light(page); await page.locator('.rr-qbtn[title="Stoğu hızlı düzenle"]').first().click(); await page.locator('.rr-modal.rr-qe-modal .rr-pc-row').first().waitFor() } },
]

const orders = [
  { name: 'ord-list', path: '/orders' },
  { name: 'ord-list-light', path: '/orders', act: light },
  { name: 'ord-empty', path: '/orders', api: [['GET /orders', emptyPage]] },
  ...['Kargoda', 'İptal', 'Teslim Edildi', 'Yeni'].map((tab, index) => ({ name: `ord-tab-${index}`, path: '/orders', act: async page => { await page.getByRole('tab', { name: new RegExp(`^${tab}`) }).click(); await page.waitForTimeout(500) } })),
  { name: 'ord-more-tabs', path: '/orders', act: async page => { await page.locator('.rv-view-tabs-more').click(); await page.waitForTimeout(400) } },
  { name: 'ord-select-one', path: '/orders', act: box(1) },
  { name: 'ord-select-two-light', path: '/orders', act: async page => { await light(page); await box(1)(page); await box(2)(page) } },
  { name: 'ord-select-all', path: '/orders', act: box(0) },
  { name: 'ord-filter-open', path: '/orders', act: async page => { await page.locator('.rr-ftoggle').click(); await page.waitForTimeout(400) } },
  { name: 'ord-filter-dropdown', path: '/orders', act: async page => { await page.locator('.rr-filters .rr-trigger').first().click(); await page.getByRole('option').first().waitFor(); await page.waitForTimeout(300) } },
  { name: 'ord-column-filter', path: '/orders', act: async page => { await page.locator('.rr-fbtn').first().click(); await page.waitForTimeout(400) } },
  { name: 'ord-invoice-menu', path: '/orders', act: async page => { await page.locator('.rr-inv-trig').first().click(); await page.waitForTimeout(400) } },
  { name: 'ord-row-menu', path: '/orders', act: async page => { await page.locator('.rr-trigger', { hasText: 'İşlemler' }).first().click(); await page.waitForTimeout(400) } },
  { name: 'ord-detail-window', path: '/orders', act: async page => { await page.locator('.rr-detail-open').first().click(); await page.getByRole('dialog').first().waitFor(); await page.waitForTimeout(400) } },
  { name: 'ord-metric-open', path: '/orders', act: async page => { await page.locator('.rr-metric-open').first().click(); await page.waitForTimeout(500) } },
  { name: 'ord-reminder-gear', path: '/orders', act: async page => { await page.locator('.rr-reminder-gear').click(); await page.waitForTimeout(500) } },
  { name: 'ord-page-size', path: '/orders', act: async page => { await page.locator('.rr-psize-btn').click(); await page.waitForTimeout(400) } },
  { name: 'ord-hover-tab', path: '/orders', hover: '[role="tab"]:not([aria-selected="true"])' },
  { name: 'ord-hover-metric', path: '/orders', hover: '.rr-metric-open' },
  { name: 'ord-hover-chip', path: '/orders', hover: '.rr-metric-chip' },
  { name: 'ord-hover-row-btn', path: '/orders', hover: '.rr-detail-open' },
  { name: 'ord-hover-thumb', path: '/orders', hover: '.rr-thumb' },
  { name: 'ord-hover-colfilter', path: '/orders', hover: '.rr-fbtn' },
  { name: 'ord-focus', path: '/orders', act: tabbed(18) },
  { name: 'ord-focus-late', path: '/orders', act: tabbed(34) },
  { name: 'ord-unreadable', path: '/orders/unreadable' },
  { name: 'ord-returns', path: '/returns' },
  { name: 'ord-returns-light', path: '/returns', act: light },
  { name: 'ord-invoices', path: '/invoices' },
]

const integrations = [
  { name: 'int-list', path: '/integrations' },
  { name: 'int-list-light', path: '/integrations', act: light },
  { name: 'int-connected', path: '/integrations', act: async page => { await page.getByRole('tab', { name: /^Bağlı/ }).click(); await page.waitForTimeout(400) } },
  { name: 'int-filter', path: '/integrations', act: async page => { await page.locator('.integration-filter-button').click(); await page.waitForTimeout(400) } },
  { name: 'int-add', path: '/integrations', act: async page => { await page.locator('.integration-add-button').click(); await page.waitForTimeout(500) } },
  { name: 'int-card-menu', path: '/integrations', act: async page => { await page.locator('.reference-menu-trigger').first().click(); await page.waitForTimeout(400) } },
  { name: 'int-hover-manage', path: '/integrations', hover: '.reference-action' },
  { name: 'int-hover-menu-trigger', path: '/integrations', hover: '.reference-menu-trigger' },
  { name: 'int-focus', path: '/integrations', act: tabbed(10) },
  { name: 'int-detail', path: '/integrations/c-ty' },
  { name: 'int-detail-light', path: '/integrations/c-ty', act: light },
  ...['akis', 'yaz', 'fatura', 'magaza'].flatMap(tab => [
    { name: `int-detail-${tab}`, path: `/integrations/c-ty?sekme=${tab}` },
    { name: `int-detail-${tab}-light`, path: `/integrations/c-ty?sekme=${tab}`, act: light },
  ]),
  { name: 'int-n11-tool', path: '/integrations/c-n11?sekme=arac' },
  { name: 'int-reconcile', path: '/integrations?baglanti=c-ty&sekme=akis&ac=tam-uzlastirma' },
  { name: 'int-detail-summary', path: '/integrations/c-ty', act: async page => { await page.locator('.cs-summary-toggle').click(); await page.waitForTimeout(400) } },
  { name: 'int-detail-hover-button', path: '/integrations/c-ty', hover: '.cs-summary-toggle' },
  { name: 'int-detail-store-picker', path: '/integrations/c-ty', act: async page => { await page.locator('.rr-trigger.pm-trigger').first().click(); await page.getByRole('option').first().waitFor(); await page.waitForTimeout(300) } },
  { name: 'int-settings-window', path: '/integrations/c-ty', act: async page => { await page.getByRole('button', { name: 'Ayarlar', exact: true }).click(); await page.locator('.integration-settings-modal').waitFor(); await page.waitForTimeout(400) } },
]

// Ürün editörü (catalog/product-editor/product-editor-design-system.css, products-responsive.css): the edit page and the new-product page,
// the step tabs, pickers, the rich text box, the media tiles, the variant matrix, the platform cards and the validation errors.
const click = (selector, wait = 400) => async page => { await page.locator(selector).first().click(); await page.waitForTimeout(wait) }
const step = index => async page => { await page.locator(`button[role="tab"][data-step="${index}"]`).click(); await page.waitForTimeout(500) }
const editorCaptures = ['product-editor-number-boxes-dark', 'product-editor-number-boxes-light', 'product-image-zoom', 'product-media-clear'].map(name => ({ ...fromCapture(name), name: 'edit-' + name, widths: undefined }))
const editor = [
  { name: 'edit-existing', path: '/products/p1' },
  { name: 'edit-existing-light', path: '/products/p1', act: light },
  { name: 'edit-new', path: '/products/new' },
  { name: 'edit-new-light', path: '/products/new', act: light },
  ...[2, 3, 4].flatMap(index => [
    { name: `edit-existing-step-${index}`, path: '/products/p1', act: step(index) },
    { name: `edit-new-step-${index}`, path: '/products/new', act: step(index) },
  ]),
  { name: 'edit-new-validation', path: '/products/new', act: async page => { await page.getByRole('button', { name: /Ürünü Oluştur/ }).first().click(); await page.waitForTimeout(800) } },
  { name: 'edit-new-validation-light', path: '/products/new', act: async page => { await light(page); await page.getByRole('button', { name: /Ürünü Oluştur/ }).first().click(); await page.waitForTimeout(800) } },
  { name: 'edit-new-brand-picker', path: '/products/new', act: async page => { await page.locator('.pm-trigger', { hasText: 'Marka Seçin' }).click(); await page.getByRole('option').first().waitFor(); await page.waitForTimeout(300) } },
  { name: 'edit-new-category-picker', path: '/products/new', act: click('.pm-trigger:has-text("Kategori Seçin")', 600) },
  { name: 'edit-existing-vat-picker', path: '/products/p1', act: async page => { await page.locator('.pm-trigger', { hasText: '%10' }).click(); await page.getByRole('option').first().waitFor(); await page.waitForTimeout(300) } },
  { name: 'edit-existing-pricing-open', path: '/products/p1', act: click('.marketplace-pricing-open', 700) },
  { name: 'edit-existing-size-chart', path: '/products/p1', act: click('.size-chart-button', 700) },
  { name: 'edit-existing-price-suggestion', path: '/products/p1', act: click('.price-suggestion-link', 700) },
  { name: 'edit-existing-html-tab', path: '/products/p1', act: click('button:text-is("HTML")', 500) },
  { name: 'edit-existing-media-add', path: '/products/p1', act: click('.media-add-tile', 700) },
  { name: 'edit-new-bulk-stock', path: '/products/new', act: async page => { await step(3)(page); await page.locator('.variant-bulk-edit-trigger').first().evaluate(element => element.click()); await page.waitForTimeout(700) } },
  { name: 'edit-new-issue-chips', path: '/products/new', act: async page => { await step(4)(page); await click('.publish-issue-trigger', 600)(page) } },
  { name: 'edit-new-platform-card', path: '/products/new', act: async page => { await step(4)(page); await page.locator('.publish-platform-card-head').first().evaluate(element => element.click()); await page.waitForTimeout(600) } },
  { name: 'edit-existing-hover-image', path: '/products/p1', hover: '.image-zoom-btn' },
  { name: 'edit-existing-hover-media-tile', path: '/products/p1', hover: '.media-add-tile' },
  { name: 'edit-existing-hover-tool', path: '/products/p1', hover: '.rich-text-tool' },
  { name: 'edit-new-hover-submit', path: '/products/new', hover: '.product-submit-actions > :first-child' },
  { name: 'edit-new-hover-draft', path: '/products/new', hover: '.product-submit-draft' },
  { name: 'edit-existing-focus', path: '/products/p1', act: tabbed(14) },
  { name: 'edit-existing-focus-late', path: '/products/p1', act: tabbed(40) },
  { name: 'edit-new-focus', path: '/products/new', act: tabbed(14) },
  ...editorCaptures,
]

// The phone's full-screen menu (app/BottomDock.tsx, app/bottom-nav.css), opened from the Menü slot; at the wider widths there is no dock and the page stays as it is.
const openMenu = async page => { await page.locator('nav.rv-dock button.rv-dock-slot').click({ timeout: 4000 }); await page.locator('.rv-fullmenu').waitFor({ timeout: 4000 }); await page.waitForTimeout(300) }
const menu = [
  { name: 'menu-open', path: '/dashboard', act: openMenu },
  { name: 'menu-open-light', path: '/dashboard', act: async page => { await light(page); await openMenu(page) } },
  { name: 'menu-open-scrolled', path: '/dashboard', act: async page => { await openMenu(page); await page.locator('.rv-fullmenu-body').evaluate(element => { element.scrollTop = element.scrollHeight }); await page.waitForTimeout(200) } },
]

// Eşleştirme (marketplace/mapping-workspace.css, MappingPages.css) and Faturalar (invoicing/invoices-responsive.css).
const clickAt = (selector, index = 0, wait = 500) => async page => { await page.locator(selector).nth(index).evaluate(element => element.click()); await page.waitForTimeout(wait) }
const mapTab = name => async page => { await page.locator('button', { hasText: new RegExp('^' + name + '$') }).first().evaluate(element => element.click()); await page.waitForTimeout(500) }
const mapping = [
  { name: 'map-cat', path: '/mappings/categories' },
  { name: 'map-cat-light', path: '/mappings/categories', act: light },
  { name: 'map-brand', path: '/mappings/categories?view=brands' },
  { name: 'map-brand-light', path: '/mappings/categories?view=brands', act: light },
  ...['Hepsiburada', 'N11', 'Pazarama', 'PttAVM', 'Shopify'].map(name => ({ name: `map-cat-tab-${name.toLowerCase()}`, path: '/mappings/categories', act: mapTab(name) })),
  ...['Pazarama'].map(name => ({ name: `map-brand-tab-${name.toLowerCase()}`, path: '/mappings/categories?view=brands', act: mapTab(name) })),
  { name: 'map-cat-library-toggle', path: '/mappings/categories', act: clickAt('.library-collapse-toggle') },
  { name: 'map-cat-search-toggle', path: '/mappings/categories', act: clickAt('.category-library-search-toggle') },
  { name: 'map-cat-sort', path: '/mappings/categories', act: clickAt('.pm-trigger') },
  { name: 'map-cat-picker', path: '/mappings/categories', act: clickAt('.panel-category-picker-trigger') },
  { name: 'map-cat-platform-picker', path: '/mappings/categories', act: clickAt('.panel-category-picker-trigger', 1, 700) },
  { name: 'map-cat-add', path: '/mappings/categories', act: async page => { await page.getByRole('button', { name: 'Kategori Ekle' }).first().click(); await page.waitForTimeout(600) } },
  { name: 'map-cat-export', path: '/mappings/categories', act: async page => { await page.getByRole('button', { name: 'Dışa Aktar' }).first().click(); await page.waitForTimeout(600) } },
  { name: 'map-cat-save-empty', path: '/mappings/categories', act: async page => { await page.getByRole('button', { name: 'Eşleştirmeyi Kaydet' }).first().click({ force: true }); await page.waitForTimeout(600) } },
  { name: 'map-cat-scrolled', path: '/mappings/categories', act: async page => { await page.evaluate(() => window.scrollTo(0, document.body.scrollHeight)); await page.waitForTimeout(500) } },
  { name: 'map-brand-add', path: '/mappings/categories?view=brands', act: async page => { await page.getByRole('button', { name: 'Marka Ekle' }).first().click(); await page.waitForTimeout(600) } },
  { name: 'map-brand-search', path: '/mappings/categories?view=brands', act: clickAt('.searchable-select-trigger') },
  { name: 'map-brand-picker', path: '/mappings/categories?view=brands', act: clickAt('.panel-category-picker-trigger') },
  { name: 'map-brand-edit', path: '/mappings/categories?view=brands', act: clickAt('.mapping-icon-button') },
  { name: 'map-brand-delete', path: '/mappings/categories?view=brands', act: clickAt('.mapping-icon-button', 1) },
  { name: 'map-brand-scrolled', path: '/mappings/categories?view=brands', act: async page => { await page.evaluate(() => window.scrollTo(0, document.body.scrollHeight)); await page.waitForTimeout(500) } },
  { name: 'map-hover-save', path: '/mappings/categories', hover: '.library-collapse-toggle' },
  { name: 'map-brand-hover-icon', path: '/mappings/categories?view=brands', hover: '.mapping-icon-button' },
  { name: 'map-focus', path: '/mappings/categories', act: tabbed(12) },
  { name: 'map-focus-late', path: '/mappings/categories', act: tabbed(40) },
  { name: 'map-brand-focus', path: '/mappings/categories?view=brands', act: tabbed(14) },
]
const invoiceRow = (selector, wait = 500) => async page => { await page.locator(selector).first().click(); await page.waitForTimeout(wait) }
const invoices = [
  { name: 'inv-list', path: '/invoices' },
  { name: 'inv-list-light', path: '/invoices', act: light },
  { name: 'inv-empty', path: '/invoices', api: [['GET /orders', emptyPage]] },
  ...['Tümü', 'Faturalandırılmışlar', 'Süresi Yaklaşanlar', 'İncelenecekler', 'İptaller', 'İadeler'].map((tab, index) => ({ name: `inv-tab-${index}`, path: '/invoices', act: async page => { await page.getByRole('tab', { name: new RegExp('^' + tab) }).click(); await page.waitForTimeout(600) } })),
  { name: 'inv-filter-open', path: '/invoices', act: clickAt('.rr-ftoggle', 0, 400) },
  { name: 'inv-platform-dropdown', path: '/invoices', act: async page => { await page.locator('.pf-trigger').first().click(); await page.waitForTimeout(400) } },
  { name: 'inv-date-picker', path: '/invoices', act: invoiceRow('.date-range-picker-trigger', 500) },
  { name: 'inv-sort-dropdown', path: '/invoices', act: async page => { await page.locator('.rr-trigger', { hasText: 'En Yeni' }).first().click(); await page.waitForTimeout(400) } },
  { name: 'inv-page-size', path: '/invoices', act: invoiceRow('.rr-psize-btn', 400) },
  { name: 'inv-row-menu', path: '/invoices', act: invoiceRow('.invoice-reference-actions-trigger', 500) },
  { name: 'inv-row-menu-light', path: '/invoices', act: async page => { await light(page); await page.locator('.invoice-reference-actions-trigger').first().click(); await page.waitForTimeout(500) } },
  { name: 'inv-detail-window', path: '/invoices', act: invoiceRow('.invoice-reference-details-trigger', 700) },
  { name: 'inv-detail-window-light', path: '/invoices', act: async page => { await light(page); await page.locator('.invoice-reference-details-trigger').first().click(); await page.waitForTimeout(700) } },
  { name: 'inv-select-one', path: '/invoices', act: box(1) },
  { name: 'inv-copy-hover', path: '/invoices', hover: '.order-number-copy' },
  { name: 'inv-hover-details', path: '/invoices', hover: '.invoice-reference-details-trigger' },
  { name: 'inv-hover-actions', path: '/invoices', hover: '.invoice-reference-actions-trigger' },
  { name: 'inv-focus', path: '/invoices', act: tabbed(16) },
  { ...fromCapture('invoices-shopify-invoice-status'), name: 'inv-shopify-status', widths: undefined },
]

// Eşleştirme windows and rows that the first scenarios did not open (attribute value editor, category attribute window, delete confirmation).
const mappingStates = [
  { name: 'map-attr-record', path: '/mappings/categories', act: clickAt('.panel-attribute-record-main', 0, 800) },
  { name: 'map-attr-record-light', path: '/mappings/categories', act: async page => { await light(page); await page.locator('.panel-attribute-record-main').first().evaluate(element => element.click()); await page.waitForTimeout(800) } },
  { name: 'map-attr-record-list', path: '/mappings/categories', act: clickAt('.panel-attribute-record-main', 2, 800) },
  { name: 'map-feature-edit', path: '/mappings/categories', act: clickAt('.mapping-feature-button', 0, 800) },
  { name: 'map-feature-edit-light', path: '/mappings/categories', act: async page => { await light(page); await page.locator('.mapping-feature-button').first().evaluate(element => element.click()); await page.waitForTimeout(800) } },
  { name: 'map-delete-confirm', path: '/mappings/categories', act: clickAt('.mapping-delete-button, .mapping-icon-button[aria-label="Eşleştirmeyi sil"]', 0, 700) },
  { name: 'map-sort-saved', path: '/mappings/categories', act: clickAt('.mapping-sort-button, .mapping-icon-button[aria-label^="Kayıtlı eşleştirmeleri"]', 0, 600) },
  { name: 'map-option-list-toggle', path: '/mappings/categories', act: clickAt('.library-collapse-toggle', 1, 600) },
  { name: 'map-attr-list-toggle', path: '/mappings/categories', act: clickAt('.library-collapse-toggle', 2, 600) },
  { name: 'map-saved-hover-feature', path: '/mappings/categories', hover: '.mapping-feature-button' },
  { name: 'map-brand-saved-sort', path: '/mappings/categories?view=brands', act: clickAt('.mapping-icon-button', 0, 600) },
]

export const styleScenarios = [...settings, ...operations, ...toasts, ...sessionExpired, ...[...reports, ...commission, ...dashboard, ...products, ...orders, ...integrations, ...editor, ...mapping, ...mappingStates, ...invoices, ...menu].map(soft), ...guard]
