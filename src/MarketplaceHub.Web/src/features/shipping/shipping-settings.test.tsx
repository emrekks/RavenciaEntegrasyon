import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// The account's label settings on the server: a PUT is taken only over the version it names (If-Match).
const server = vi.hoisted(() => ({ settings: { senderName: 'Ravencia' } as Record<string, unknown> | null, version: 3, puts: [] as Array<string | null>, fail: false }))

vi.mock('../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../shared/api')>()
  const hubApi = vi.fn(async (path: string, init?: RequestInit) => {
    if (path !== '/settings/shipping-label') throw new Error(`Test API fixture does not handle ${path}`)
    if (server.fail && init?.method !== 'PUT') throw new Error('Sunucuya ulaşılamadı.')
    if (init?.method === 'PUT') {
      const ifMatch = new Headers(init.headers).get('If-Match')
      server.puts.push(ifMatch)
      if (ifMatch !== `"v${server.version}"`) throw new original.ApiRequestError('Ayar başka bir oturumda değişti.', 412)
      server.settings = JSON.parse(String(init.body)) as Record<string, unknown>
      server.version++
    }
    return { settings: server.settings, version: server.version }
  })
  return { ...original, hubApi }
})

import { useShippingLabelSettings } from './shipping-settings'
import { normalizeShippingLabelSettings } from './shipping-label'
import { setStorageScope } from '../../shared/storage-scope'
import { settleWhileBusy } from '../../test/render'

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

let container: HTMLDivElement
let root: Root
let client: QueryClient
let hook: ReturnType<typeof useShippingLabelSettings>

function Probe() {
  hook = useShippingLabelSettings()
  return null
}

const settle = () => settleWhileBusy(client, 5, 5)

beforeEach(async () => {
  server.settings = { ...normalizeShippingLabelSettings({}), senderName: 'Ravencia' }
  server.version = 3
  server.puts = []
  server.fail = false
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  await act(async () => { root.render(<QueryClientProvider client={client}><Probe /></QueryClientProvider>) })
  await settle()
})

afterEach(() => {
  act(() => root.unmount())
  container.remove()
})

async function changedElsewhere(senderName: string) {
  server.settings = { ...server.settings, senderName }
  server.version++
  await act(async () => { await client.invalidateQueries({ queryKey: ['shipping-label-settings'] }) })
  await settle()
}

describe('useShippingLabelSettings', () => {
  it('a clean draft follows the server', async () => {
    expect(hook.settings.senderName).toBe('Ravencia')
    await changedElsewhere('Ravencia Depo')
    expect(hook.settings.senderName).toBe('Ravencia Depo')
    expect(hook.conflict).toBe(false)
  })

  it('keeps an unsaved design when the settings change elsewhere, and saves it only on purpose', async () => {
    act(() => hook.setSettings({ ...hook.settings, senderName: 'Benim Tasarımım' }))
    await changedElsewhere('Başka Yönetici')
    // The draft stays; the newer server copy is offered, not forced.
    expect(hook.settings.senderName).toBe('Benim Tasarımım')
    expect(hook.conflict).toBe(true)
    // A plain save is still made over the version the draft started from: refused, the draft kept.
    await act(async () => { await expect(hook.save(hook.settings)).rejects.toThrow() })
    await settle()
    expect(hook.settings.senderName).toBe('Benim Tasarımım')
    expect(server.settings?.senderName).toBe('Başka Yönetici')
    // Benimkiyle Üzerine Yaz writes the draft over the newer version.
    await act(async () => { await hook.overwrite() })
    await settle()
    expect(server.settings?.senderName).toBe('Benim Tasarımım')
    expect(hook.conflict).toBe(false)
  })

  it('writes nothing over settings that could not be read, not even when they can be read again (L54-04)', async () => {
    act(() => root.unmount())
    root = createRoot(container)
    server.fail = true
    client = new QueryClient({ defaultOptions: { queries: { retryDelay: 0 } } })
    await act(async () => { root.render(<QueryClientProvider client={client}><Probe /></QueryClientProvider>) })
    await settle()
    expect(hook.isError).toBe(true)
    server.fail = false
    await act(async () => { await expect(hook.save(hook.settings)).rejects.toThrow('okunamadı') })
    expect(server.puts).toEqual([])
  })

  it('Güncel Ayarı Yükle drops the draft for the newer settings', async () => {
    act(() => hook.setSettings({ ...hook.settings, senderName: 'Benim Tasarımım' }))
    await changedElsewhere('Başka Yönetici')
    act(() => hook.acceptServer())
    await settle()
    expect(hook.settings.senderName).toBe('Başka Yönetici')
    expect(hook.conflict).toBe(false)
  })

  it('an edited draft over a newer version of the same settings is no conflict, and saves over that version', async () => {
    act(() => hook.setSettings({ ...hook.settings, senderName: 'Benim Tasarımım' }))
    server.version++
    await act(async () => { await client.invalidateQueries({ queryKey: ['shipping-label-settings'] }) })
    await settle()
    expect(hook.settings.senderName).toBe('Benim Tasarımım')
    expect(hook.conflict).toBe(false)
    await act(async () => { await hook.save(hook.settings) })
    await settle()
    expect(server.puts.at(-1)).toBe('"v4"')
    expect(server.settings?.senderName).toBe('Benim Tasarımım')
  })
})

// This browser's earlier copy holds the sender's name and address of the account that made it.
describe('the copy a browser kept before', () => {
  const copy = { ...normalizeShippingLabelSettings({}), senderName: 'A Mağazası', senderAddress: 'A Mahallesi No 1' }

  async function openAs(tenantId: string) {
    setStorageScope(tenantId, 'user-1')
    act(() => root.unmount())
    root = createRoot(container)
    client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    await act(async () => { root.render(<QueryClientProvider client={client}><Probe /></QueryClientProvider>) })
    await settle()
  }

  beforeEach(() => {
    localStorage.clear()
    localStorage.setItem('ravencia.shippingLabelSettings', JSON.stringify(copy))
    server.settings = null
    server.version = 0
  })
  afterEach(() => { setStorageScope(null, null); localStorage.clear() })

  it('moves to its own account', async () => {
    await openAs('tenant-a')
    expect(hook.settings.senderName).toBe('A Mağazası')
    expect(server.puts).toHaveLength(1)
  })

  it('is neither shown nor moved when another account signs in on the browser, also while the account cannot be read', async () => {
    setStorageScope('tenant-a', 'user-1')
    server.fail = true
    await openAs('tenant-b')
    expect(hook.settings.senderName).not.toBe('A Mağazası')
    server.fail = false
    await openAs('tenant-b')
    expect(hook.settings.senderName).not.toBe('A Mağazası')
    expect(hook.settings.senderAddress).not.toContain('A Mahallesi')
    expect(server.puts).toHaveLength(0)
  })
})
