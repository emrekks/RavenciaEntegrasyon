import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

const saved = {
  enabled: true, ageRecipient: 'age1ql3z7hjy54pw3hyww5ayyfg7zqgvc7w3j2elw8zmrj2kg5sfn9aqmcac8p', folderMode: 'NAME', folderValue: 'Ravencia Yedek', keepDays: 14, keepMonths: 12,
  clientId: '123456789-abcdefghijklmnop.apps.googleusercontent.com', clientSecretSaved: true, redirectUri: 'https://panel.example.invalid/settings/google-drive-callback',
  scopes: 'openid email', connected: true, account: 'owner@gmail.com', connectedAt: '2026-11-13T09:00:00Z', authorizationInvalid: false, authorizationError: null,
  folderId: 'folder-1', lastAttemptAt: '2026-11-13T09:30:00Z', lastSuccessAt: '2026-11-13T09:31:00Z', lastSet: '20261113T085901Z', lastSize: 157286400,
  lastError: null, lastErrorAt: null, consecutiveFailures: 0, requestedAt: null, runningSince: null, nextRunAt: '2026-11-13T21:00:00Z', remoteCopies: 3, updatedAt: '2026-11-13T08:00:00Z', version: 4
}
const server = vi.hoisted(() => ({ offsite: {} as Record<string, unknown> }))
vi.mock('../../../shared/api', async importOriginal => ({
  ...(await importOriginal<typeof import('../../../shared/api')>()),
  hubPoll: vi.fn(async (path: string) => {
    if (path !== '/settings/offsite-backup') throw new Error(`Test API fixture does not handle ${path}`)
    return structuredClone(server.offsite)
  })
}))

import { OffsiteBackupSection } from './OffsiteBackupSection'
import { cleanup, render, settleWhileBusy } from '../../../test/render'

beforeEach(() => { server.offsite = { ...saved } })
afterEach(() => { cleanup(); vi.unstubAllGlobals() })

const enterApp = () => vi.stubGlobal('Capacitor', { Plugins: {}, isNativePlatform: () => true })
async function open() {
  cleanup()
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  const { host } = render(<QueryClientProvider client={client}><MemoryRouter><OffsiteBackupSection mfa={false} /></MemoryRouter></QueryClientProvider>)
  await settleWhileBusy(client, 4, 5)
  return host
}

// L10-05: the set reached Drive, its pictures did not.
describe('the pictures of the backup', () => {
  it('says why they did not reach Drive, and nothing while they do', async () => {
    const callout = (host: HTMLElement) => host.querySelector('.ss-ob-status .ss-callout')?.textContent
    expect(callout(await open())).toBeUndefined()
    Object.assign(server.offsite, { mediaLastError: 'Google Drive alanı dolu.' })
    expect(callout(await open())).toBe('Ürün görselleri Drive’a gönderilemedi: Google Drive alanı dolu. Yedeğin kendisi Drive’da.')
  })
})

// Google refuses its consent page inside an app's web view (disallowed_useragent).
describe('the Google consent in a browser and in the iOS app', () => {
  it.each([['connected', true], ['not connected yet', false]])('leaves it to a computer in the app, and offers it in a browser (%s)', async (_state, connected) => {
    const note = 'Bu adım bilgisayardaki tarayıcıdan yapılır.'
    const connectButtons = (host: HTMLElement) => Array.from(host.querySelectorAll('button')).filter(item => /Bağlan$/u.test(item.textContent?.trim() ?? '')).length
    Object.assign(server.offsite, { connected })
    const browser = await open()
    expect(connectButtons(browser)).toBe(1)
    expect(browser.textContent).not.toContain(note)
    enterApp()
    const app = await open()
    expect(connectButtons(app)).toBe(0)
    expect(app.textContent).toContain(note)
  })

  it('names the reconnect button in the invalid-authorization warning only where the button is', async () => {
    const warning = (host: HTMLElement) => host.querySelector('.ss-ob-status [role="alert"]')?.textContent
    Object.assign(server.offsite, { authorizationInvalid: true })
    expect(warning(await open())).toBe('Google yetkisi geçersiz; yedek gönderilmiyor.  “Google ile Yeniden Bağlan”a basın.')
    enterApp()
    expect(warning(await open())).toBe('Google yetkisi geçersiz; yedek gönderilmiyor.  Yeniden Bağlan: Bu adım bilgisayardaki tarayıcıdan yapılır.')
  })
})
