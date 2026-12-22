import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, describe, expect, it, vi } from 'vitest'

// No server answers here: the lock belongs to the phone and is offered all the same.
vi.mock('../../shared/api', async importOriginal => {
  const silent = vi.fn(() => new Promise(() => undefined))
  return { ...(await importOriginal<typeof import('../../shared/api')>()), hubApi: silent, hubPoll: silent }
})

import { SystemSettingsPage } from './SystemSettingsPage'
import { cleanup, flush, render } from '../../test/render'

afterEach(() => { cleanup(); vi.unstubAllGlobals() })

async function open(tab: string) {
  const client = new QueryClient()
  const { host } = render(<QueryClientProvider client={client}><MemoryRouter initialEntries={[`/settings?tab=${tab}`]}><SystemSettingsPage /></MemoryRouter></QueryClientProvider>)
  await flush(5)
  return host
}
const lockSwitch = (host: HTMLElement) => host.querySelector<HTMLInputElement>('input[aria-label="Face ID İle Kilitle"]')

describe('SystemSettingsPage › Uygulama Kilidi', () => {
  it('stands in the Authenticator section of the app, and nowhere in a browser', async () => {
    expect(lockSwitch(await open('auth'))).toBeNull()
    const lockStatus = async () => ({ available: true, enabled: true })
    vi.stubGlobal('Capacitor', { Plugins: { RavenciaShell: { lockStatus, setLock: vi.fn() } }, isNativePlatform: () => true })
    expect(lockSwitch(await open('auth'))?.checked).toBe(true)
    expect(lockSwitch(await open('sessions'))).toBeNull()
  })
})
