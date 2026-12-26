import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

const apiState = vi.hoisted(() => ({ calls: [] as Array<{ path: string; body: Record<string, unknown> }>, overwriteModels: 2, previewFails: false, leftFilled: 0, listFails: false }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  return {
    ...original,
    hubApi: vi.fn(async (path: string, init?: RequestInit) => {
      const body = JSON.parse(String(init?.body ?? '{}')) as Record<string, unknown>
      apiState.calls.push({ path, body })
      if (path === '/products/bulk-field/preview') {
        if (apiState.previewFails) throw new Error('Sayılamadı.')
        return { models: 3, emptyModels: 1, overwriteModels: apiState.overwriteModels }
      }
      if (path === '/products/bulk-field') return { updatedCount: (body.productIds as string[]).length, unchangedCount: 0, variantCount: 6, failures: [], leftFilledModels: apiState.leftFilled }
      throw new Error(`Test API fixture does not handle ${path}`)
    }),
    loadAllPages: vi.fn(async (path: string) => {
      if (apiState.listFails) throw new Error('Sunucu yanıt vermedi.')
      if (path === '/catalog/brands') return { items: [{ id: 'b1', version: 1, name: 'Ravencia', isActive: true }, { id: 'b2', version: 1, name: 'Eski Marka', isActive: false }] }
      if (path === '/catalog/categories') return { items: [{ id: 'c1', version: 1, name: 'Bluz', path: 'Giyim > Bluz', depth: 1, isLeaf: true, isActive: true }] }
      throw new Error(`Test API fixture does not handle ${path}`)
    })
  }
})

import { BulkFieldDialog } from './BulkFieldDialog'
import { settleWhileBusy } from '../../../test/render'

let busyClient: QueryClient | null = null

let container: HTMLDivElement
let root: Root

async function settle() {
  await settleWhileBusy(busyClient, 1, 15)
}

async function renderDialog(onDone = vi.fn()) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  busyClient = client
  root = createRoot(container)
  await act(async () => { root.render(<QueryClientProvider client={client}><BulkFieldDialog groups={[['p1', 'p2'], ['p3']]} cardCount={2} variantCount={6} onClose={vi.fn()} onDone={onDone} /></QueryClientProvider>) })
  await settle()
  return onDone
}

const trigger = (label: string) => document.body.querySelector<HTMLButtonElement>(`.pm-trigger[aria-label^="${label}:"]`)!
async function pick(label: string, option: string) {
  await act(async () => { trigger(label).click() })
  const row = [...document.body.querySelectorAll<HTMLButtonElement>('[role="option"]')].find(item => item.textContent?.trim() === option)
  if (!row) throw new Error(`No option ${option}`)
  await act(async () => { row.click() })
  await settle()
}
const summary = () => document.body.querySelector('.bf-summary')!.textContent
const typeInto = async (input: HTMLInputElement | HTMLTextAreaElement, value: string) => {
  const setter = Object.getOwnPropertyDescriptor(Object.getPrototypeOf(input), 'value')!.set!
  await act(async () => { setter.call(input, value); input.dispatchEvent(new Event('input', { bubbles: true })) })
}
const apply = async () => {
  const button = [...document.body.querySelectorAll<HTMLButtonElement>('.rr-m-foot button')].find(item => item.textContent === 'Uygula')!
  await act(async () => { button.click() })
  await settle()
}

beforeEach(() => {
  apiState.calls.length = 0
  apiState.overwriteModels = 2
  apiState.previewFails = false
  apiState.leftFilled = 0
  apiState.listFails = false
  container = document.createElement('div')
  document.body.appendChild(container)
})

afterEach(() => {
  act(() => root.unmount())
  container.remove()
  document.body.innerHTML = ''
})

describe('BulkFieldDialog', () => {
  it('opens on KDV Oranı and switches the control with the chosen field', async () => {
    await renderDialog()
    expect(document.body.querySelector('.rr-modal h2')?.textContent).toContain('Toplu Değer Ata')
    expect(trigger('Atanacak Alan').getAttribute('aria-label')).toBe('Atanacak Alan: KDV Oranı')
    expect(trigger('KDV Oranı')).not.toBeNull()

    await pick('Atanacak Alan', 'Desi')
    expect(document.body.querySelector<HTMLInputElement>('input[aria-label="Desi"]')).not.toBeNull()
    expect(document.body.querySelector('.pm-trigger[aria-label^="KDV Oranı:"]')).toBeNull()

    await pick('Atanacak Alan', 'Marka')
    await settle()
    await pick('Marka', 'Ravencia')
    expect(summary()).toBe('2 renk kartı (6 varyant) için Marka = Ravencia yalnız boş olanlara atanacak')
    await act(async () => { trigger('Marka').click() })
    expect([...document.body.querySelectorAll('[role="option"]')].map(item => item.textContent?.trim())).not.toContain('Eski Marka')

    await pick('Atanacak Alan', 'Açıklama')
    expect(document.body.querySelector('textarea[aria-label="Açıklama HTML kodu"]')).not.toBeNull()
  })

  it('names the value in the footer and sends only the chosen field, whole models per request', async () => {
    const onDone = await renderDialog()
    await pick('Atanacak Alan', 'Desi')
    expect(summary()).toBe('2 renk kartı (6 varyant) için Desi = — yalnız boş olanlara atanacak')
    await apply()
    expect(document.body.querySelector('.rr-err')?.textContent).toContain('Desi sıfırdan büyük')
    expect(apiState.calls).toHaveLength(0)

    await typeInto(document.body.querySelector<HTMLInputElement>('input[aria-label="Desi"]')!, '0,5')
    expect(summary()).toBe('2 renk kartı (6 varyant) için Desi = 0,5 yalnız boş olanlara atanacak')
    await apply()
    expect(apiState.calls).toEqual([{ path: '/products/bulk-field', body: { productIds: ['p1', 'p2', 'p3'], field: 'desi', value: '0.5', overwrite: false } }])
    expect(onDone).toHaveBeenCalledTimes(1)
    expect(onDone.mock.calls[0][0]).toMatchObject({ title: 'Desi Atandı', kind: 'success' })
  })

  it('sends the description cleaned as the editor cleans it', async () => {
    await renderDialog()
    await pick('Atanacak Alan', 'Açıklama')
    await typeInto(document.body.querySelector<HTMLTextAreaElement>('textarea[aria-label="Açıklama HTML kodu"]')!, '<p>Yeni <b>bluz</b></p><script>alert(1)</script>')
    expect(document.body.querySelector('.bf-preview-body')?.innerHTML).toBe('<p>Yeni <b>bluz</b></p>')
    await apply()
    expect(apiState.calls[0].body).toEqual({ productIds: ['p1', 'p2', 'p3'], field: 'description', value: '<p>Yeni <b>bluz</b></p>', overwrite: false })
  })

  it('sends Satış Durumu as the bulk sale switch does', async () => {
    await renderDialog()
    await pick('Atanacak Alan', 'Satış Durumu')
    await pick('Satış Durumu', 'Satışa Kapalı')
    expect(summary()).toBe('2 renk kartı (6 varyant) için Satış Durumu = Satışa Kapalı atanacak')
    await apply()
    expect(apiState.calls[0].body).toEqual({ productIds: ['p1', 'p2', 'p3'], field: 'status', value: 'ARCHIVED', overwrite: false })
  })

  // Fill-empty (owner, 17 Dec 2026): the run fills the empty values; writing over a held one is the owner's explicit tick.
  describe('Dolu Olanların da Üstüne Yaz', () => {
    const tick = () => document.body.querySelector<HTMLInputElement>('.bf-overwrite input[type="checkbox"]')!
    const note = () => document.body.querySelector('.bf-overwrite > em')!.textContent
    const previews = () => apiState.calls.filter(call => call.path === '/products/bulk-field/preview')
    const applyButton = () => [...document.body.querySelectorAll<HTMLButtonElement>('.rr-m-foot button')].find(item => item.textContent === 'Uygula')!
    const click = async (input: HTMLInputElement) => { await act(async () => { input.click() }); await settle() }

    it('is unticked at every opening and says that only the empty values are filled', async () => {
      await renderDialog()
      expect(tick()).not.toBeNull()
      expect(tick().checked).toBe(false)
      expect(document.body.querySelector('.bf-overwrite > label')?.textContent).toBe('Dolu Olanların da Üstüne Yaz')
      expect(note()).toBe('Yalnız boş değerler doldurulur; dolu olanlara dokunulmaz.')
      // No count is asked for until the owner ticks it.
      expect(previews()).toHaveLength(0)
    })

    it('sends overwrite false by default, so a value that is held is never written over by accident', async () => {
      await renderDialog()
      await pick('KDV Oranı', '%20')
      await apply()
      expect(apiState.calls).toEqual([{ path: '/products/bulk-field', body: { productIds: ['p1', 'p2', 'p3'], field: 'vatRate', value: '20', overwrite: false } }])
    })

    it('shows how many models would be written over before saving, then sends overwrite true', async () => {
      const onDone = await renderDialog()
      await pick('KDV Oranı', '%20')
      await click(tick())
      expect(tick().checked).toBe(true)
      expect(previews()).toEqual([{ path: '/products/bulk-field/preview', body: { productIds: ['p1', 'p2', 'p3'], field: 'vatRate', value: '20' } }])
      expect(note()).toBe('2 modelin dolu değerinin üzerine yazılacak.')
      expect(document.body.querySelector('.bf-overwrite > em')?.className).toBe('is-warn')
      expect(summary()).toBe('2 renk kartı (6 varyant) için KDV Oranı = %20 atanacak; dolu olanların üzerine yazılacak')
      expect(apiState.calls.filter(call => call.path === '/products/bulk-field')).toHaveLength(0)

      await apply()
      expect(apiState.calls.filter(call => call.path === '/products/bulk-field')).toEqual([{ path: '/products/bulk-field', body: { productIds: ['p1', 'p2', 'p3'], field: 'vatRate', value: '20', overwrite: true } }])
      expect(onDone).toHaveBeenCalledTimes(1)
    })

    it('says so when no model holds a value, and counts without a value while none is chosen', async () => {
      apiState.overwriteModels = 0
      await renderDialog()
      await click(tick())
      expect(previews()[0].body).toEqual({ productIds: ['p1', 'p2', 'p3'], field: 'vatRate', value: null })
      expect(note()).toBe('Üzerine yazılacak dolu model yok.')
      expect(document.body.querySelector('.bf-overwrite > em')?.className).toBe('')
    })

    it('holds Uygula back until the count is there and when it cannot be read', async () => {
      apiState.previewFails = true
      await renderDialog()
      await pick('KDV Oranı', '%20')
      await click(tick())
      expect(note()).toContain('okunamadı')
      expect(applyButton().disabled).toBe(true)
      await apply()
      expect(apiState.calls.filter(call => call.path === '/products/bulk-field')).toHaveLength(0)
      // Unticking goes back to the fill-empty run, which needs no count.
      await click(tick())
      expect(applyButton().disabled).toBe(false)
    })

    it('goes off again when another field is chosen, and is not offered for Satış Durumu', async () => {
      await renderDialog()
      await click(tick())
      expect(tick().checked).toBe(true)
      await pick('Atanacak Alan', 'Garanti Süresi (Ay)')
      expect(tick().checked).toBe(false)
      await pick('Atanacak Alan', 'Satış Durumu')
      expect(document.body.querySelector('.bf-overwrite')).toBeNull()
      await pick('Atanacak Alan', 'Güvenlik Stoğu')
      expect(document.body.querySelector('.bf-overwrite')).toBeNull()
    })

    it('names the models left because they held a value in the result', async () => {
      apiState.leftFilled = 1
      const onDone = await renderDialog()
      await pick('Atanacak Alan', 'Desi')
      await typeInto(document.body.querySelector<HTMLInputElement>('input[aria-label="Desi"]')!, '2')
      await apply()
      expect(onDone.mock.calls[0][0]).toMatchObject({ title: 'Desi Atandı', kind: 'success' })
      expect(onDone.mock.calls[0][0].message).toContain('3 ürün kartı güncellendi (6 varyant); 1 model dolu olduğu için değişmedi.')
    })
  })
})

// L43-12: the box stayed empty and nothing said why.
it.each([['Marka', 'Ravencia'], ['Kategori', 'Giyim > Bluz']])('says that the %s list could not be read, and reads it again', async (label, first) => {
  apiState.listFails = true
  await renderDialog()
  await pick('Atanacak Alan', label)
  const problem = () => document.body.querySelector('.bf-body .rr-error')
  expect(problem()!.textContent).toContain('Sunucu yanıt vermedi.')
  apiState.listFails = false
  await act(async () => { [...problem()!.querySelectorAll('button')].find(button => button.textContent?.includes('Şimdi'))!.click() })
  await settle()
  expect(problem()).toBeNull()
  await pick(label, first)
})
