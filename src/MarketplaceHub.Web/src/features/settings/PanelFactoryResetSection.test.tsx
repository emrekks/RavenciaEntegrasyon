import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { panelResetConfirmed, panelResetStepLabel, panelResetStepStates, togglePanelResetCategories, type PanelFactoryResetView } from './panel-factory-reset'

const state = vi.hoisted(() => ({ calls: [] as Array<{ path: string; method: string; body?: string; key?: string | null }>, view: null as unknown, forbidden: false }))

vi.mock('../../shared/api', async importOriginal => {
  const actual = await importOriginal<typeof import('../../shared/api')>()
  const respond = async (path: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET'
    state.calls.push({ path, method, body: typeof init?.body === 'string' ? init.body : undefined, key: new Headers(init?.headers).get('Idempotency-Key') })
    if (state.forbidden) throw new actual.ApiRequestError('Bu işlem için yeterli yetkiniz yok.', 403, 'PERMISSION_DENIED')
    if (path === '/settings/factory-reset' && method === 'POST') {
      const running = {
        ...(state.view as PanelFactoryResetView),
        job: { jobId: 'j1', status: 'LEASED', full: true, categories: ['ORDERS', 'LOGS'], steps: baseView.steps, step: 2, progressLabel: 'Siparişler siliniyor', progressPercent: 20, error: null, createdAt: '2026-11-12T10:00:00Z', completedAt: null }
      }
      state.view = running
      return running
    }
    if (path === '/settings/factory-reset') return state.view
    throw new Error(`Unhandled ${method} ${path}`)
  }
  return { ...actual, hubApi: vi.fn(respond), hubPoll: vi.fn(respond) }
})

import { PanelFactoryResetSection } from './PanelFactoryResetSection'
import { settleWhileBusy } from '../../test/render'

let busyClient: QueryClient | null = null

const baseView: PanelFactoryResetView = {
  groups: [
    { key: 'ORDERS', label: 'Siparişler, Paketler ve İadeler', description: 'x', section: 'Satış ve Faturalar', requires: ['INVOICES'], count: 1200 },
    { key: 'LOGS', label: 'Loglar', description: 'y', section: 'Sistem Kayıtları', requires: [], count: 34000 }
  ],
  total: 35200,
  steps: ['Süren işlerin bitmesi bekleniyor', 'Faturalar ve belgeleri siliniyor', 'Siparişler, paketler, iadeler ve sorular siliniyor', 'Tamamlandı'],
  // The server's list (PanelFactoryResetInventory.KeptForPanel).
  kept: ['Hesap, kullanıcılar ve bu oturum', 'Entegrasyon bağlantıları ve giriş bilgileri', 'Sistem ayarları', 'Ürün etiketlerinin adları (ürünlerdeki atamaları silinir)', 'Denetim kaydı (kim, ne zaman, ne yaptı)'],
  confirmationWord: 'PANELİ SIFIRLA',
  partialConfirmationWord: 'VERİLERİ SİL',
  job: null
}

let container: HTMLDivElement
let root: Root

async function render(ownerOnlyLocked = false) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  busyClient = client
  await act(async () => { root.render(<QueryClientProvider client={client}><div className="ss-page"><PanelFactoryResetSection ownerOnlyLocked={ownerOnlyLocked} /></div></QueryClientProvider>) })
  await settleWhileBusy(busyClient, 1, 0)
}

function type(input: HTMLInputElement, value: string) {
  act(() => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, value)
    input.dispatchEvent(new Event('input', { bubbles: true }))
  })
}

const goButton = () => Array.from(container.querySelectorAll<HTMLButtonElement>('button')).find(button => button.textContent === 'Paneli Sıfırla')

beforeEach(() => {
  state.calls = []
  state.view = baseView
  state.forbidden = false
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
})

afterEach(() => {
  act(() => root.unmount())
  container.remove()
})

describe('panel factory reset confirmation', () => {
  it('compares in Turkish capitals, ignoring case and spaces but not the dot of the İ', () => {
    expect(panelResetConfirmed('PANELİ SIFIRLA')).toBe(true)
    expect(panelResetConfirmed('  PANELİ   SIFIRLA ')).toBe(true)
    expect(panelResetConfirmed('paneli sıfırla')).toBe(true)
    expect(panelResetConfirmed('Paneli Sıfırla')).toBe(true)
    expect(panelResetConfirmed('PANELI SIFIRLA')).toBe(false)
    expect(panelResetConfirmed('paneli sifirla')).toBe(false)
    expect(panelResetConfirmed('')).toBe(false)
  })

  it('brings the categories a choice requires and takes off those that require one taken off', () => {
    const groups = [{ key: 'INVOICES', requires: [] }, { key: 'ORDERS', requires: ['INVOICES'] }, { key: 'STOCK', requires: [] }, { key: 'PRODUCTS', requires: ['STOCK'] }]
    expect(togglePanelResetCategories(groups, [], ['ORDERS'], true)).toEqual(['INVOICES', 'ORDERS'])
    expect(togglePanelResetCategories(groups, ['INVOICES', 'ORDERS', 'STOCK'], ['INVOICES'], false)).toEqual(['STOCK'])
    expect(togglePanelResetCategories(groups, [], groups.map(group => group.key), true)).toEqual(['INVOICES', 'ORDERS', 'STOCK', 'PRODUCTS'])
  })

  it('marks the steps before the running one done and the rest waiting', () => {
    const job = { jobId: 'j', status: 'LEASED', full: true, categories: [], steps: baseView.steps, step: 2, progressLabel: null, progressPercent: 20, error: null, createdAt: '', completedAt: null }
    expect(panelResetStepStates(baseView.steps, job)).toEqual(['done', 'done', 'running', 'pending'])
    expect(panelResetStepStates(baseView.steps, { ...job, status: 'DEAD' })).toEqual(['done', 'done', 'failed', 'pending'])
    expect(panelResetStepStates(baseView.steps, { ...job, status: 'SUCCEEDED' })).toEqual(['done', 'done', 'done', 'done'])
  })

  it('shows what goes and what stays, keeps the red button locked until the word is typed, then starts the job and follows it', async () => {
    await render()
    expect(container.textContent).toContain('Paneli Tamamen Sıfırla')
    expect(container.textContent).toContain('35.200 Kayıt')
    expect(container.textContent).toContain('Entegrasyon bağlantıları ve giriş bilgileri')
    expect(container.querySelectorAll('.ss-fr-list li')).toHaveLength(2)
    expect(container.textContent).toContain('hiç veri gelmesin istiyorsanız önce bağlantıları kapatın')
    const input = container.querySelector<HTMLInputElement>('#panel-factory-reset-confirm')!
    expect(goButton()!.disabled).toBe(true)
    type(input, 'PANELI SIFIRLA')
    expect(goButton()!.disabled).toBe(true)
    expect(container.querySelector('.ss-fr-ok')).toBeNull()
    type(input, ' paneli sıfırla')
    // The word alone is not enough: the password is asked again.
    expect(goButton()!.disabled).toBe(true)
    type(container.querySelector<HTMLInputElement>('#panel-factory-reset-password')!, 'Owner-Password#1')
    expect(goButton()!.disabled).toBe(false)
    // The expected words stay above the field all along; a match shows the green tick.
    expect(container.querySelector('label[for="panel-factory-reset-confirm"]')!.textContent).toBe('Onaylamak için PANELİ SIFIRLA yazın ve parolanızı girin')
    expect(container.querySelector('.ss-fr-ok')).not.toBeNull()
    await act(async () => { goButton()!.click() })
    await settleWhileBusy(busyClient, 1, 0)
    const post = state.calls.find(call => call.method === 'POST')!
    expect(post.path).toBe('/settings/factory-reset')
    expect(JSON.parse(post.body!)).toEqual({ confirmation: 'PANELİ SIFIRLA', password: 'Owner-Password#1' })
    expect(post.key).toBeTruthy()
    // While the job runs the form is gone and the steps show where it is.
    expect(goButton()).toBeUndefined()
    const steps = Array.from(container.querySelectorAll('.ss-fr-steps li')).map(item => item.className)
    expect(steps).toEqual(['is-done', 'is-done', 'is-running', 'is-pending'])
    expect(container.textContent).toContain('%20')
  })

  it('words a step in the past tense once done and says what failed', () => {
    expect(panelResetStepLabel('Loglar siliniyor', 'running')).toBe('Loglar siliniyor')
    expect(panelResetStepLabel('Loglar siliniyor', 'pending')).toBe('Loglar siliniyor')
    expect(panelResetStepLabel('Siparişler, paketler ve iadeler siliniyor', 'done')).toBe('Siparişler, paketler ve iadeler silindi')
    expect(panelResetStepLabel('Süren işlerin bitmesi bekleniyor', 'done')).toBe('Süren işler bitti')
    expect(panelResetStepLabel('Kullanılmayan dosyalar temizleniyor', 'done')).toBe('Kullanılmayan dosyalar temizlendi')
    expect(panelResetStepLabel('Tamamlandı', 'done')).toBe('Tamamlandı')
    expect(panelResetStepLabel('Loglar siliniyor', 'failed')).toBe('Loglar silinemedi')
  })

  it('does not show an old finished run again when the page is opened', async () => {
    const job = { jobId: 'j', status: 'SUCCEEDED', full: true, categories: [], steps: baseView.steps, step: 3, progressLabel: null, progressPercent: 100, error: null, createdAt: '2026-11-13T21:49:00Z', completedAt: '2026-11-13T21:50:00Z' }
    state.view = { ...baseView, job }
    await render()
    expect(container.querySelector('.ss-fr-progress')).toBeNull()
    expect(container.querySelector('.ss-fr-steps-toggle')).toBeNull()
  })

  it('keeps the list open while running', async () => {
    const job = { jobId: 'j', status: 'LEASED', full: true, categories: [], steps: baseView.steps, step: 1, progressLabel: null, progressPercent: 20, error: null, createdAt: '', completedAt: null }
    state.view = { ...baseView, job }
    await render()
    expect(container.querySelector('.ss-fr-progress strong')!.textContent).toBe('Tam Sıfırlama İlerlemesi')
    expect(container.querySelector('.ss-fr-steps-toggle')).toBeNull()
    expect(Array.from(container.querySelectorAll('.ss-fr-steps li')).map(item => item.textContent)).toEqual(['Süren işler bitti', 'Faturalar ve belgeleri siliniyor', 'Siparişler, paketler, iadeler ve sorular siliniyor', 'Tamamlandı'])
  })

  it('marks a failed run as interrupted and names the step that failed', async () => {
    const job = { jobId: 'j', status: 'DEAD', full: true, categories: [], steps: baseView.steps, step: 1, progressLabel: null, progressPercent: 20, error: 'Zaman aşımı', createdAt: '', completedAt: null }
    state.view = { ...baseView, job }
    await render()
    expect(container.querySelector('.ss-fr-progress')!.className).toContain('is-failed')
    expect(container.querySelector('.ss-fr-progress strong')!.textContent).toBe('Tam Sıfırlama Yarıda Kaldı')
    expect(container.querySelectorAll('.ss-fr-steps li')[1].textContent).toBe('Faturalar ve belgeleri silinemedi')
  })

  it('lists only the categories with records and tucks the empty ones behind a toggle', async () => {
    state.view = { ...baseView, groups: [...baseView.groups, { key: 'STOCK', label: 'Stok', description: 'z', section: 'x', requires: [], count: 0 }] }
    await render()
    expect(Array.from(container.querySelectorAll('.ss-fr-list li')).map(item => item.textContent)).toEqual(['Siparişler, Paketler ve İadeler1.200', 'Loglar34.000'])
    const more = Array.from(container.querySelectorAll<HTMLButtonElement>('button')).find(button => button.textContent === 'Boş Olanlar (1)')!
    await act(async () => { more.click() })
    expect(container.querySelector('.ss-fr-list.is-empty')!.textContent).toBe('Stok0')
  })

  it('says nothing is left to delete when every count is zero', async () => {
    state.view = { ...baseView, total: 0, groups: baseView.groups.map(group => ({ ...group, count: 0 })) }
    await render()
    expect(container.textContent).toContain('Silinecek kayıt yok')
  })

  it('stays hidden from a role that may not reset', async () => {
    state.forbidden = true
    await render()
    expect(container.textContent).not.toContain('Paneli Tamamen Sıfırla')
  })
})

// SEC-002: the full reset holds Loglar, so an administrator sees what it would remove but cannot start it.
describe('PanelFactoryResetSection for an administrator', () => {
  it('shows the list and why it is locked, without the confirmation or the button', async () => {
    await render(true)
    expect(container.textContent).toContain('yalnız hesap sahibi başlatabilir')
    expect(container.textContent).toContain('denetim kaydı kalır')
    expect(goButton()).toBeUndefined()
    expect(container.querySelector('#panel-factory-reset-confirm')).toBeNull()
  })
})