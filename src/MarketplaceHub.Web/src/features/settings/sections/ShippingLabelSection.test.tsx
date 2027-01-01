import { act, useState } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

const server = vi.hoisted(() => ({ templates: [] as Array<{ id: string; name: string; savedAt: string; settings: unknown }>, version: 1, puts: 0 }))
vi.mock('../../../shared/api', async importOriginal => {
  const actual = await importOriginal<typeof import('../../../shared/api')>()
  const hubApi = vi.fn(async (path: string, init?: RequestInit) => {
    if (path !== '/settings/shipping-label-templates') throw new Error(`Test API fixture does not handle ${path}`)
    if (init?.method === 'PUT') {
      server.puts++
      server.templates = (JSON.parse(String(init.body)) as { templates: typeof server.templates }).templates
      server.version++
    }
    return { settings: { templates: structuredClone(server.templates) }, version: server.version }
  })
  return { ...actual, hubApi }
})

import { byText, cleanup, click, key, render, settleWhileBusy } from '../../../test/render'
import { defaultShippingLabelSettings, normalizeShippingLabelSettings, type ShippingLabelSettings } from '../../shipping'
import { ShippingLabelSettingsPanel } from './ShippingLabelSection'

let client: QueryClient
let shown: ShippingLabelSettings
const settle = () => settleWhileBusy(client, 3, 5)
const now = normalizeShippingLabelSettings({ ...defaultShippingLabelSettings, senderName: 'Örnek Gönderici', senderAddress: 'Örnek Adres 1' })

function Panel() {
  const [settings, setSettings] = useState(now)
  const [format, setFormat] = useState<'a4' | 'sticker'>('a4')
  shown = settings
  return <ShippingLabelSettingsPanel section="designer" settings={settings} saved={now} dirty={false} saving={false} loadFailed={false} loading={false} format={format} setFormat={setFormat} onChange={setSettings} onSave={() => undefined} />
}

beforeEach(async () => {
  localStorage.clear()
  Object.assign(server, { version: 1, puts: 0, templates: [{ id: 't1', name: 'A4 şablonu', savedAt: '', settings: { ...now, sectionGapMm: 9, senderName: 'Eski Gönderici', senderAddress: 'Eski Adres' } }] })
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(<QueryClientProvider client={client}><MemoryRouter><Panel /></MemoryRouter></QueryClientProvider>)
  await settle()
})
afterEach(cleanup)

// C3: Alan changed only the field: the block kept the old number's title, and a text block could be turned into a barcode-less one.
describe('Alan in the designer\'s Barkod tab', () => {
  const sheet = () => shown.layout.a4
  const pick = (id: string) => { act(() => { document.querySelector<HTMLElement>(`[data-block-id="${id}"]`)!.dispatchEvent(new MouseEvent('pointerdown', { bubbles: true })) }); click(byText(document, '[role="tab"]', 'Barkod')) }
  const field = () => document.querySelector<HTMLElement>('.ss-fld [aria-label^="Alan"]')
  const choose = (label: string) => { click(field()!); click(byText(document, '[role="option"]', label)) }

  it('is offered on barcode blocks only', () => {
    pick(sheet().find(block => block.kind === 'address')!.id)
    expect(field()).toBeNull()
    expect(document.body.textContent).toContain('Bu blokta barkod yok.')
  })

  it('turns the block into the other barcode, its title with it', () => {
    const { id } = sheet().find(block => block.kind === 'trackingBarcode')!
    pick(id)
    choose('Paket Numarası')
    expect(sheet().find(block => block.id === id)).toMatchObject({ kind: 'packageBarcode', title: 'Paket Barkodu', fields: ['packageNumber'] })
    choose('Takip Numarası')
    expect(sheet().find(block => block.id === id)).toMatchObject({ kind: 'trackingBarcode', title: 'Takip Barkodu', fields: ['trackingNumber'] })
  })
})

describe('kargo etiketi şablonları', () => {
  it('a chosen template brings its design, never its old sender name and address (L54-06)', () => {
    click(document.querySelector<HTMLElement>('[aria-label^="Kayıtlı şablon seçin"]')!)
    click(byText(document, '[role="option"]', 'A4 şablonu'))
    expect(shown.sectionGapMm).toBe(9)
    expect([shown.senderName, shown.senderAddress]).toEqual(['Örnek Gönderici', 'Örnek Adres 1'])
  })

  it('says that a name is taken before the template of that name is replaced, and Enter alone does not (L54-05)', async () => {
    click(byText(document, 'button', 'Şablon Kaydet'))
    const modal = document.querySelector<HTMLElement>('.ss-modal')!
    expect(modal.querySelector('[role="alert"]')?.textContent).toContain('Bu adda bir şablon var.')
    key(modal.querySelector('input')!, 'Enter')
    await settle()
    expect(server.puts).toBe(0)
    click(byText(modal, 'button', 'Üzerine Yaz'))
    await settle()
    expect(server.templates.map(item => item.name)).toEqual(['A4 şablonu'])
    expect(server.templates[0].id).not.toBe('t1')
  })
})
