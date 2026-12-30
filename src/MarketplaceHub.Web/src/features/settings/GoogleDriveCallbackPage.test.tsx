import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MemoryRouter, Route, Routes, useLocation } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, describe, expect, it, vi } from 'vitest'

vi.mock('../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../shared/api')>()
  return { ...original, hubApi: vi.fn(async (_path: string, init?: RequestInit) => {
    if (String(init?.body).includes('"code":"')) return { account: 'yedek@example.invalid' }
    throw new original.ApiRequestError('Google bağlantısı reddedildi.', 400, 'GOOGLE_CONSENT_DENIED')
  }) }
})

import { GoogleDriveCallbackPage } from './GoogleDriveCallbackPage'
import { firstRunPending, markFirstRun } from './offsite-backup'
import { settleWhileBusy } from '../../test/render'

let busyClient: QueryClient | null = null

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

let root: Root | null = null
afterEach(() => { act(() => root?.unmount()); root = null; sessionStorage.clear() })

function Landed() {
  const { pathname, search, state } = useLocation()
  return <p>{`${pathname}${search} ${(state as { offsiteNotice: { kind: string; message: string } }).offsiteNotice.kind}: ${(state as { offsiteNotice: { message: string } }).offsiteNotice.message}`}</p>
}

describe('Google Drive callback', () => {
  it.each([
    ['?code=c1&state=s1', '/admin/sunucu?bolum=yedek success: Google Drive bağlandı: yedek@example.invalid. “Bağlantıyı Test Et” ile deneyebilirsiniz.'],
    ['?error=access_denied&state=s1', '/admin/sunucu?bolum=yedek error: Google bağlantısı reddedildi.']
  ])('leads from %s to Admin Paneli › Sunucu › Yedek with the outcome', async (query, landed) => {
    const container = document.createElement('div')
    root = createRoot(container)
    await act(async () => {
      root!.render(<QueryClientProvider client={(busyClient = new QueryClient())}><MemoryRouter initialEntries={[`/settings/google-drive-callback${query}`]}><Routes>
        <Route path="/settings/google-drive-callback" element={<GoogleDriveCallbackPage />} /><Route path="/admin/sunucu" element={<Landed />} />
      </Routes></MemoryRouter></QueryClientProvider>)
    })
    await settleWhileBusy(busyClient, 3, 5)
    expect(container.textContent).toBe(landed)
  })

  it('drops the first-run flag when the connection fails, so a later connect sends no copy by itself', async () => {
    markFirstRun()
    const container = document.createElement('div')
    root = createRoot(container)
    await act(async () => {
      root!.render(<QueryClientProvider client={(busyClient = new QueryClient())}><MemoryRouter initialEntries={['/settings/google-drive/callback?error=access_denied&state=s1']}><GoogleDriveCallbackPage /></MemoryRouter></QueryClientProvider>)
    })
    await settleWhileBusy(busyClient, 3, 5)
    expect(firstRunPending()).toBe(false)
  })
})
