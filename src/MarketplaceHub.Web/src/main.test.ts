import { afterEach, describe, expect, it, vi } from 'vitest'

const calls = vi.hoisted(() => ({
  serverBuild: vi.fn(() => Promise.resolve(null)),
  links: vi.fn((_navigate: (path: string) => void) => () => undefined),
  push: vi.fn((_navigate: (path: string) => void) => () => undefined),
  withPush: vi.fn((start: (push: unknown) => () => void) => start({ installPushNavigation: calls.push }))
}))
vi.mock('./app/App', () => ({ App: () => null }))
vi.mock('./shared/new-build', async original => ({ ...await original<typeof import('./shared/new-build')>(), readServerEntry: calls.serverBuild }))
vi.mock('./shared/native-windows', async original => ({ ...await original<typeof import('./shared/native-windows')>(), installNativeLinkHandling: calls.links }))
vi.mock('./shared/native-push-device', async original => ({ ...await original<typeof import('./shared/native-push-device')>(), withPush: calls.withPush }))

afterEach(() => { document.body.innerHTML = ''; window.history.replaceState(null, '', '/') })

describe('what main.tsx installs', () => {
  it('the iOS app\'s links and notification taps go through the panel\'s router, and a failed download reaches whoever asked for it', async () => {
    document.body.innerHTML = '<div id="root"></div>'
    await import('./main')

    calls.links.mock.calls[0][0]('/invoices')
    await vi.waitFor(() => expect(window.location.pathname).toBe('/invoices'))
    calls.push.mock.calls[0][0]('/orders')
    await vi.waitFor(() => expect(window.location.pathname).toBe('/orders'))

    const failed = new Event('vite:preloadError', { cancelable: true })
    window.dispatchEvent(failed)
    // The page asks which build the server runs before it reloads (lazy-page.ts).
    expect(calls.serverBuild).toHaveBeenCalledTimes(1)
    // Prevented, Vite would answer the import with no module at all and the retry would never run.
    expect(failed.defaultPrevented).toBe(false)
  })
})
