import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { AppearanceSettings } from '../appearance-settings'

const server = vi.hoisted(() => ({ settings: null as unknown, version: 3, down: false, puts: 0 }))
vi.mock('../../../shared/api', async importOriginal => {
  const actual = await importOriginal<typeof import('../../../shared/api')>()
  const hubApi = vi.fn(async (path: string, init?: RequestInit) => {
    if (path !== '/settings/appearance') throw new Error(`Test API fixture does not handle ${path}`)
    if (server.down) throw new actual.ApiRequestError('Sunucuya ulaşılamadı.', 503)
    if (init?.method === 'PUT') {
      server.puts++
      server.settings = JSON.parse(String(init.body))
      server.version++
    }
    return { settings: structuredClone(server.settings), version: server.version }
  })
  return { ...actual, hubApi }
})

import { byText, cleanup, click, render, settleWhileBusy, type } from '../../../test/render'
import { defaultAppearanceSettings, defaultLightPalette, grafitAppearanceColorTheme } from '../appearance-settings'
import { setVisualThemePreference } from '../visual-theme'
import type { AppearanceSection } from '../settings-ui'
import { AppearanceSettingsSection } from './AppearanceSection'

let client: QueryClient
const settle = () => settleWhileBusy(client, 3, 5)
async function open(section: AppearanceSection = 'themes') {
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  client.setQueryData(['me'], { id: 'u1', role: 'OWNER', tenantId: 't1' })
  render(<QueryClientProvider client={client}><MemoryRouter><AppearanceSettingsSection section={section} onStatus={() => undefined} /></MemoryRouter></QueryClientProvider>)
  await settle()
}
const saved = () => server.settings as AppearanceSettings
const highlighted = () => document.querySelector('.ss-th.is-on b')?.textContent
const theme = (name: string) => byText(document, '.ss-th-pick', name)
async function saveTheme(name: string) {
  type(document.querySelector<HTMLInputElement>('.ss-th-new input')!, name)
  click(byText(document, 'button', 'Renk Temasını Kaydet'))
  await settle()
}
async function deleteTheme(name: string) {
  click(document.querySelector<HTMLElement>(`[aria-label="${name} temasını sil"]`)!)
  click(byText(document, 'button', 'Temayı Sil'))
  await settle()
}
const custom = (id: string, name: string, bg: string) => ({ id, name, builtIn: false, palette: { ...defaultAppearanceSettings.colors.dark, bg } })

beforeEach(() => {
  localStorage.clear()
  Object.assign(server, { settings: structuredClone(defaultAppearanceSettings), version: 3, down: false, puts: 0 })
})
afterEach(() => { cleanup(); localStorage.clear() })

describe('a theme saved in the light view (L54-08)', () => {
  it('comes back as the light theme and leaves the dark colours alone', async () => {
    const light = { ...defaultLightPalette, primary: '#116611' }
    server.settings = { ...defaultAppearanceSettings, colors: { ...defaultAppearanceSettings.colors, light } }
    setVisualThemePreference('light')
    await open()
    await saveTheme('Yeşil Açık')
    expect(highlighted()).toBe('Yeşil Açık')
    act(() => setVisualThemePreference('dark'))
    expect(highlighted()).toBe('Ravencia — Sade')
    click(theme('Yeşil Açık'))
    expect(document.documentElement.dataset.theme).toBe('light')
    expect(document.documentElement.style.getPropertyValue('--rv-color-primary')).toBe('#116611')
    expect(highlighted()).toBe('Yeşil Açık')
    act(() => setVisualThemePreference('dark'))
    expect(document.documentElement.style.getPropertyValue('--rv-color-bg')).toBe(defaultAppearanceSettings.colors.dark.bg)
  })
})

describe('deleting a theme (L54-09)', () => {
  it('that is only previewed brings the saved colours back', async () => {
    server.settings = { ...defaultAppearanceSettings, colors: { ...defaultAppearanceSettings.colors, dark: { ...grafitAppearanceColorTheme.palette } }, colorThemes: [...defaultAppearanceSettings.colorThemes, custom('c1', 'Deneme', '#001122')] }
    await open()
    click(theme('Deneme'))
    await deleteTheme('Deneme')
    expect(saved().colorThemes.map(item => item.id)).not.toContain('c1')
    expect(saved().colors.dark).toEqual(grafitAppearanceColorTheme.palette)
    expect(highlighted()).toBe('Ravencia — Grafit')
    expect(document.documentElement.style.getPropertyValue('--rv-color-surface')).toBe(grafitAppearanceColorTheme.palette.surface)
  })

  it('that is the saved one falls back to the default colours', async () => {
    const own = custom('c1', 'Deneme', '#001122')
    server.settings = { ...defaultAppearanceSettings, colors: { ...defaultAppearanceSettings.colors, dark: own.palette }, colorThemes: [...defaultAppearanceSettings.colorThemes, own] }
    await open()
    expect(highlighted()).toBe('Deneme')
    await deleteTheme('Deneme')
    expect(saved().colors.dark).toEqual(defaultAppearanceSettings.colors.dark)
    expect(highlighted()).toBe('Ravencia — Sade')
  })
})

describe('an appearance that could not be read (L54-04)', () => {
  it('offers no save, and starts from the saved one once it is read', async () => {
    server.settings = { ...defaultAppearanceSettings, colors: { ...defaultAppearanceSettings.colors, dark: { ...grafitAppearanceColorTheme.palette } } }
    server.down = true
    await open()
    expect(document.querySelector('[role="alert"]')?.textContent).toContain('kaydedilemez')
    // The server answers again, but what is on screen still stands on the defaults.
    server.down = false
    click(theme('Ravencia — Grafit'))
    expect(document.querySelector('.ss-bar')).toBeNull()
    type(document.querySelector<HTMLInputElement>('.ss-th-new input')!, 'Yeni')
    expect(byText<HTMLButtonElement>(document, 'button', 'Renk Temasını Kaydet').disabled).toBe(true)
    await act(async () => { await client.refetchQueries() })
    await settle()
    expect(document.querySelector('[role="alert"]')).toBeNull()
    expect(highlighted()).toBe('Ravencia — Grafit')
    expect(document.querySelector('.ss-bar')).not.toBeNull()
    expect(server.puts).toBe(0)
  })
})
