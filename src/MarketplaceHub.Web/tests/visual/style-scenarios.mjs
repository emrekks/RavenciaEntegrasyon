// The screens and states of the computed-style snapshot (style-snapshot.mjs). A scenario is { name, path, act?, hover?, me? }
// like scenarios.mjs (the same mocked API, the same frozen clock); `hover` is a selector the pointer rests on, so a :hover
// style is part of the snapshot. A screen gets its resting state at every width plus named states: hover, keyboard focus,
// the other theme, an open picker, a window. Add the screens of the next CSS change here BEFORE changing the CSS.
import { scenarios as captureScenarios } from './scenarios.mjs'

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
const settingsPath = tab => (tab ? `/settings?tab=${tab}` : '/settings')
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

export const styleScenarios = [...settings, ...guard]
