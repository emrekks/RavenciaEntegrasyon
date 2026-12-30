import { act, type ReactNode } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, Route, Routes, useLocation } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { queryKeys } from '../shared/api/query-keys'
import { ConnectionReadProbeButton } from './marketplace/integrations/connection-read-probe'
import { FullStockReconcilePanel } from './marketplace/integrations/FullStockReconcilePanel'
import { SyncPolicyEditorModal, type SyncPolicy } from './marketplace/integrations/SyncPolicyEditorModal'
import { SystemSettingsPage } from './settings/SystemSettingsPage'

// What only the installation's own workspace has (Me.hostWorkspace): every other workspace sees neither its screens nor the pace controls.
const state = vi.hoisted(() => ({ calls: [] as Array<{ path: string; body?: string }> }))
vi.mock('../shared/api', async importOriginal => {
  const actual = await importOriginal<typeof import('../shared/api')>()
  const answer = async (path: string, init?: RequestInit) => {
    state.calls.push({ path, body: typeof init?.body === 'string' ? init.body : undefined })
    if (path.startsWith('/connections/full-stock-reconcile?')) return [{
      connectionId: 'c1', platformCode: 'TRENDYOL', displayName: 'Trendyol Mağazam', automaticWritesOpen: true, run: null, lastCompletedAt: null, lastNightly: null, gate: null, openDiffProblem: 0,
      schedule: { frequency: 'EVERY_2_HOURS', hour: 1, minute: 10, dayOfWeek: 1, lastStartedAt: null, version: 1, lastSkippedAt: null, lastSkipReason: null, mode: 'DIFF', cycleMode: 'DIFF', closedFrequency: null, closedCycleMode: null }
    }]
    if (path === '/settings/alert-email') return { senderAddress: 'alarm@example.com', recipients: ['owner@example.com'], appPasswordSaved: true, updatedAt: '2026-12-28T08:00:00Z', version: 2 }
    if (path === '/settings/package') return { packageName: 'Küçük', stores: { used: 2, limit: 2 }, products: { used: 1240, limit: 5000 }, users: { used: 1, limit: 2 }, storageBytes: { used: 1.5 * 1024 ** 3, limit: 5 * 1024 ** 3 } }
    if (path === '/auth/security-status') return { totpState: 'DISABLED', recoveryCodesRemaining: 0, mfaRequired: false }
    if (path === '/auth/sessions') return []
    return {}
  }
  return { ...actual, hubApi: answer, hubPoll: answer, api: async (path: string) => path === '/contact' ? { text: '0500 000 00 00' } : {} }
})

const policy = {
  resourceType: 'ORDERS', enabled: true, intervalSeconds: 90, overlapSeconds: 300, jitterSeconds: 0, version: 4, requiresExternalWrites: false, lastAttemptAt: null, lastSuccessAt: null,
  cadence: { minimumIntervalSeconds: 60, maximumIntervalSeconds: 3600, defaultIntervalSeconds: 120, effectiveIntervalSeconds: 90, basis: 'Resmî sınır.', idleKind: 'NO_NEW_RETURN', idleBackoffEnabled: true, idleIntervalSeconds: 600, defaultIdleIntervalSeconds: 600, heldReason: null }
} as unknown as SyncPolicy

describe('the installation’s own workspace', () => {
  let container: HTMLDivElement
  let root: Root | null = null
  beforeEach(() => { state.calls = []; container = document.createElement('div'); document.body.append(container) })
  afterEach(async () => { await act(async () => root?.unmount()); root = null; container.remove() })

  async function render(node: ReactNode, hostWorkspace: boolean | undefined, path = '/', platformAdministrator = false) {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    client.setQueryData(queryKeys.me(), { role: 'OWNER', hostWorkspace, platformAdministrator })
    root = createRoot(container)
    await act(async () => { root!.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={[path]}>{node}</MemoryRouter></QueryClientProvider>) })
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 20)) })
  }
  const tabs = () => [...document.querySelectorAll('[role=tab]')].map(tab => tab.textContent ?? '')

  it('shows the pace of a flow without offering to change it, and saves only the switch', async () => {
    const onSave = vi.fn()
    const modal = <SyncPolicyEditorModal policy={policy} platformCode="TRENDYOL" label="Yeni Siparişler" intervals={[[60, '1 Dakika'], [120, '2 Dakika']]} overlaps={[[300, '5 Dakika']]}
      healthHelp="" purpose="" externalWriteBlocked={false} saving={false} running={false} onClose={() => undefined} onSave={onSave} onRunNow={() => undefined} />
    await render(modal, false)
    expect(document.querySelector('#sync-policy-interval')).toBeNull()
    expect(document.querySelector('#sync-policy-overlap')).toBeNull()
    expect(document.querySelector('#sync-policy-idle')).toBeNull()
    expect(document.body.textContent).toContain('Sıklığı yazılımın yöneticisi belirler.')
    expect(document.body.textContent).toContain('arayla çalışıyor')
    expect(document.body.textContent).not.toContain('Seçilebilen aralık')
    await act(async () => { document.querySelector<HTMLInputElement>('input[role=switch]')!.click() })
    await act(async () => { document.querySelector('form')!.requestSubmit() })
    expect(onSave).toHaveBeenCalledWith({ intervalSeconds: 90, overlapSeconds: 300, enabled: false })
  })

  it('keeps every control in the installation’s own workspace, and while the session does not say', async () => {
    for (const host of [true, undefined]) {
      await render(<SyncPolicyEditorModal policy={policy} platformCode="TRENDYOL" label="Yeni Siparişler" intervals={[[60, '1 Dakika']]} overlaps={[[300, '5 Dakika']]} healthHelp="" purpose=""
        externalWriteBlocked={false} saving={false} running={false} onClose={() => undefined} onSave={() => undefined} onRunNow={() => undefined} />, host)
      expect(document.querySelector('#sync-policy-interval')).not.toBeNull()
      expect(document.querySelector('#sync-policy-idle')).not.toBeNull()
      expect(document.body.textContent).not.toContain('yazılımın yöneticisi')
      await act(async () => root?.unmount()); root = null
    }
  })

  it('lets the stock and price control be switched and moved, never paced or changed in its way', async () => {
    await render(<FullStockReconcilePanel connectionId="c1" onClose={() => undefined} />, false)
    const fields = [...document.querySelectorAll('.sync-policy-modal-fields label > span')].map(label => label.textContent)
    expect(fields).toEqual(['Saat', 'Dakika'])
    expect(document.body.textContent).toContain('Sıklığı ve yöntemi yazılımın yöneticisi belirler.')
    await act(async () => { document.querySelector<HTMLInputElement>('input[role=switch]')!.click() })
    await act(async () => { document.querySelector('form')!.requestSubmit() })
    const sent = state.calls.find(call => call.path.endsWith('/schedule'))
    expect(JSON.parse(sent!.body!)).toEqual({ frequency: 'OFF', hour: 1, minute: 10, dayOfWeek: 1 })
  })

  it('hides the server’s copy and the paid drawing from the settings, a direct link included', async () => {
    await render(<SystemSettingsPage />, false, '/settings?tab=offsite')
    expect(tabs().some(tab => tab.includes('Yapay Zekâ') || tab.includes('Google Drive Yedeği'))).toBe(false)
    expect(state.calls.some(call => call.path.startsWith('/settings/offsite-backup') || call.path.startsWith('/settings/ai'))).toBe(false)
    expect(document.querySelector('[role=tab][aria-selected=true]')?.textContent).toContain('Güvenlik')
  })

  it('shows a workspace its package and what it uses, and whom to ask for more', async () => {
    await render(<SystemSettingsPage />, false, '/settings?tab=package')
    expect(document.querySelector('[role=tab][aria-selected=true]')?.textContent).toBe('Paketim')
    expect(document.querySelector('.ss-stack > p')!.textContent).toBe('Paket: Küçük')
    const cards = [...document.querySelectorAll('.pt-cards > div')]
    expect(cards.map(card => [card.querySelector('dt')!.textContent, card.querySelector('dd')!.textContent])).toEqual([['MağazaDolu', '2 / 2'], ['Ürün', '1.240 / 5.000'], ['Kullanıcı', '1 / 2'], ['Dosya Alanı', '1,5 / 5 GB']])
    expect(cards.map(card => card.className)).toEqual(['is-bad', '', '', ''])
    expect(cards[1].textContent).toContain('Her renk kartı bir ürün sayılır')
    expect(document.querySelector('.ss-callout')!.textContent).toBe('Paketinizi büyütmek için yazılımın yöneticisiyle görüşün. İletişim: 0500 000 00 00')
  })

  it('has no package in the installation’s own workspace, a direct link included', async () => {
    await render(<SystemSettingsPage />, true, '/settings?tab=package')
    expect(tabs().some(tab => tab.includes('Paketim'))).toBe(false)
    expect(state.calls.some(call => call.path === '/settings/package')).toBe(false)
    expect(document.querySelector('[role=tab][aria-selected=true]')?.textContent).toContain('Güvenlik')
  })

  it('speaks of the workspace’s own mails, not of the server’s alarms', async () => {
    await render(<SystemSettingsPage />, false, '/settings?tab=alerts')
    expect(document.querySelector('.ss-head h2')?.textContent).toContain('Alarm Bildirimleri')
    expect(document.body.textContent).toContain('Çalışma alanınızın güvenlik uyarıları')
    expect(document.body.textContent).not.toContain('deploy')
  })

  // The server's backup and alarms stand on Admin Paneli › Sunucu (owner, 30 Dec 2026).
  const Address = () => { const { pathname, search } = useLocation(); return <p id="address">{pathname + search}</p> }
  const settings = <Routes><Route path="/settings" element={<><SystemSettingsPage /><Address /></>} /><Route path="*" element={<Address />} /></Routes>
  const address = () => document.querySelector('#address')?.textContent
  it.each([
    ['the installation’s own workspace', true, 'offsite', '/admin/sunucu?bolum=yedek'],
    ['the installation’s own workspace', true, 'alerts', '/admin/sunucu?bolum=alarm'],
    ['another firm’s session', false, 'offsite', '/admin/sunucu?bolum=yedek'],
    ['another firm’s session', false, 'alerts', '/settings?tab=alerts']
  ])('leads the administrator in %s (%s) from the old tab %s to %s', async (_, host, tab, to) => {
    await render(settings, host, `/settings?tab=${tab}`, true)
    expect(address()).toBe(to)
  })

  it.each(['offsite', 'alerts'])('opens the first section for anybody else at the old tab %s, and has no such tab', async tab => {
    await render(settings, true, `/settings?tab=${tab}`)
    expect(address()).toBe(`/settings?tab=${tab}`)
    expect(document.querySelector('.ss-head h2')?.textContent).toContain('Authenticator')
    expect(tabs().some(label => /Alarm|Drive/u.test(label))).toBe(false)
    expect(state.calls.some(call => /offsite-backup|alert-email/u.test(call.path))).toBe(false)
  })

  it('offers the Hepsiburada trial to the installation’s own workspace alone', async () => {
    await render(<ConnectionReadProbeButton platformCode="HEPSIBURADA" connectionId="c1" />, false)
    expect(container.textContent).toBe('')
    await act(async () => root?.unmount())
    await render(<ConnectionReadProbeButton platformCode="HEPSIBURADA" connectionId="c1" />, true)
    expect(container.querySelector('button')).not.toBeNull()
  })
})
