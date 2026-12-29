import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { byText, cleanup, click, render, until } from '../../../test/render'
import { queryKeys } from '../../../shared/api/query-keys'

const apiState = vi.hoisted(() => ({
  calls: [] as Array<{ path: string; method: string }>,
  shrink: null as Record<string, unknown> | null,
  revokeFails: false
}))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const respond = async (path: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET'
    apiState.calls.push({ path, method })
    const url = new URL(path, 'http://hub.test')
    if (url.pathname === '/reference-data/brands/shrink') return apiState.shrink
    if (url.pathname === '/reference-data/shrinks') return [apiState.shrink, { ...apiState.shrink, id: 'issue-2', resourceType: 'ATTRIBUTE_VALUES', summary: 'Değer listesi düştü.' }]
    if (url.pathname === '/reference-data/shrinks/issue-1/approval' && method === 'POST') return { ...apiState.shrink, approvedAt: hours(0), approvalExpiresAt: hours(48) }
    if (url.pathname === '/reference-data/brands/shrink/approval' && method === 'DELETE') {
      if (apiState.revokeFails) throw new Error('Bu mağazanın onay bekleyen bir marka listesi küçülmesi yok.')
      apiState.shrink = { ...apiState.shrink, approvedAt: null, approvalExpiresAt: null }
      return apiState.shrink
    }
    throw new Error(`Test API fixture does not handle ${method} ${path}`)
  }
  return { ...original, hubApi: vi.fn(respond) }
})

import { BrandListShrinkNotice, ReferenceListShrinkNotices, isLiveShrinkApproval } from './brand-list-shrink'

const hours = (count: number) => new Date(Date.now() + count * 3_600_000).toISOString()
const baseShrink = { connectionId: 'conn-1', currentCount: 824078, lastSeenAt: hours(-1), summary: 'Marka listesi 824.078 kayıttan 200 kayda düştü.' }

describe('brand list shrink notice', () => {
  let client: QueryClient
  beforeEach(() => {
    apiState.calls = []
    apiState.revokeFails = false
    client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  })
  afterEach(() => cleanup())

  const view = () => render(<QueryClientProvider client={client}><BrandListShrinkNotice connectionId="conn-1" platformLabel="Trendyol" /></QueryClientProvider>)
  const buttons = (host: HTMLElement) => Array.from(host.querySelectorAll('.brand-list-shrink button')).map(button => button.textContent)

  it('a live approval shows "Onayı Geri Al"; taking it back sends DELETE, toasts and brings "Küçülmeyi Onayla" back', async () => {
    apiState.shrink = { ...baseShrink, approvedAt: hours(-1), approvalExpiresAt: hours(47) }
    const { host } = view()
    await until(() => host.querySelector('.brand-list-shrink button'), 'the banner')
    expect(buttons(host)).toEqual(['Onayı Geri Al'])
    click(byText(host, 'button', 'Onayı Geri Al'))
    await until(() => host.querySelector('.app-toast-success'), 'the success toast')
    expect(apiState.calls.filter(call => call.method === 'DELETE').map(call => call.path)).toEqual(['/reference-data/brands/shrink/approval?connectionId=conn-1'])
    expect(host.querySelector('.app-toast-success')?.textContent).toContain('geri alındı')
    // The toast can come before the list that is read again.
    await until(() => !buttons(host).includes('Onayı Geri Al'), 'the list read again')
    expect(buttons(host)).toEqual(['Küçülmeyi Onayla'])
    expect(host.textContent).not.toContain('Küçülme onaylandı')
  })

  it('lists the category, field and value lists of the store, each approved by its own issue', async () => {
    apiState.shrink = { id: 'issue-1', resourceType: 'CATEGORIES', lastSeenAt: hours(-1), summary: 'Kategori listesi 300 kayıttan 100 kayda düştü.', approvedAt: null, approvalExpiresAt: null }
    const { host } = render(<QueryClientProvider client={client}><ReferenceListShrinkNotices connectionId="conn-1" platformLabel="Trendyol" /></QueryClientProvider>)
    await until(() => host.querySelector('.brand-list-shrink button'), 'the notices')
    expect(Array.from(host.querySelectorAll('strong')).map(item => item.textContent)).toEqual(['Trendyol Kategori Listesi Küçüldü, Uygulanmadı', 'Trendyol Değer Listesi Küçüldü, Uygulanmadı'])
    click(host.querySelector<HTMLElement>('.brand-list-shrink button')!)
    await until(() => host.textContent?.includes('Küçülme onaylandı'), 'the approval')
    expect(apiState.calls.at(-1)).toEqual({ path: '/reference-data/shrinks/issue-1/approval?connectionId=conn-1', method: 'POST' })
    expect(buttons(host)).toEqual(['Onayı Geri Al', 'Küçülmeyi Onayla'])
  })

  it('a refused revoke shows an error toast and keeps the approval', async () => {
    apiState.shrink = { ...baseShrink, approvedAt: hours(-1), approvalExpiresAt: hours(47) }
    apiState.revokeFails = true
    const { host } = view()
    await until(() => host.querySelector('.brand-list-shrink button'), 'the banner')
    click(byText(host, 'button', 'Onayı Geri Al'))
    await until(() => host.querySelector('.app-toast-error'), 'the error toast')
    expect(buttons(host)).toEqual(['Onayı Geri Al'])
  })

  it('an expired approval asks for a new one; no button for a role that may not approve', async () => {
    apiState.shrink = { ...baseShrink, approvedAt: hours(-50), approvalExpiresAt: hours(-2) }
    const expired = view()
    await until(() => expired.host.querySelector('.brand-list-shrink'), 'the banner')
    expect(buttons(expired.host)).toEqual(['Küçülmeyi Onayla'])
    expect(expired.host.textContent).not.toContain('Küçülme onaylandı')
    cleanup()

    client.setQueryData(queryKeys.me(), { role: 'OPERATIONS' })
    apiState.shrink = { ...baseShrink, approvedAt: hours(-1), approvalExpiresAt: hours(47) }
    const operations = view()
    await until(() => operations.host.querySelector('.brand-list-shrink'), 'the banner')
    expect(buttons(operations.host)).toEqual([])
  })

  it('an approval is live only while given and before it expires', () => {
    const now = Date.parse('2026-12-18T12:00:00Z')
    expect(isLiveShrinkApproval({ approvedAt: '2026-12-18T08:01:00Z', approvalExpiresAt: '2026-12-20T08:01:00Z' }, now)).toBe(true)
    expect(isLiveShrinkApproval({ approvedAt: '2026-12-16T08:01:00Z', approvalExpiresAt: '2026-12-18T08:01:00Z' }, now)).toBe(false)
    expect(isLiveShrinkApproval({ approvedAt: null, approvalExpiresAt: null }, now)).toBe(false)
  })
})
