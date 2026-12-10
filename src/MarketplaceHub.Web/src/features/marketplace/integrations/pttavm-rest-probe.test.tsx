import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { queryKeys } from '../../../shared/api/query-keys'

// PttAVM REST okuma denemesi (6 Dec 2026): the button is the owner's and administrators', it posts once without a body of
// its own, and the window names the verdict, each attempt and the sample barcodes. Made-up store and numbers.
const state = vi.hoisted(() => ({ calls: [] as { path: string; method?: string }[] }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const answer = async (path: string, init?: RequestInit) => {
    state.calls.push({ path, method: init?.method })
    return {
      verdict: 'AUTH_REFUSED', summary: 'PttAVM REST, kayıtlı API kullanıcı adı ve şifresini 3 denemede de reddetti.', modelBarcode: 'MDL-1', variantBarcode: 'MDL-1-S', startedAt: '2026-12-06T10:00:00Z',
      attempts: [
        {
          label: 'A1',
          description: 'Belgelenen başlıklar',
          method: 'POST',
          host: 'integration-api.pttavm.com',
          path: '/api/v1/products/get-by-barcodes',
          httpStatus: 401,
          outcome: 'AUTH_REFUSED',
          responseBytes: 42,
          elapsedMs: 120,
          fields: ['message'],
          note: 'Unauthorized'
        }
      ],
      samples: []
    }
  }
  return { ...original, hubApi: vi.fn(answer) }
})

import { attemptLine, canRunPttAvmRestProbe, outcomeLabel, PttAvmRestProbeButton, sampleLine } from './pttavm-rest-probe'

describe('PttAVM REST probe texts', () => {
  it('names every outcome and keeps an unknown one as it came', () => {
    expect(outcomeLabel('OK_WITH_VARIANTS')).toBe('Varyant stoğu geldi')
    expect(outcomeLabel('AUTH_REFUSED')).toBe('Kimlik reddedildi')
    expect(outcomeLabel('SOMETHING')).toBe('SOMETHING')
  })

  it('writes an attempt and a sample on one line each', () => {
    expect(attemptLine({
      label: 'A2',
      description: 'HTTP Basic',
      method: 'POST',
      host: 'integration-api.pttavm.com',
      path: '/api/v1/products/get-by-barcodes',
      httpStatus: null,
      outcome: 'TIMEOUT',
      responseBytes: 0,
      elapsedMs: 20000,
      fields: [],
      note: null
    }))
      .toBe('A2 · HTTP Basic · integration-api.pttavm.com/api/v1/products/get-by-barcodes · HTTP yanıtı yok · Zaman aşımı · 0 bayt')
    const sample = {
      kind: 'VARIANT',
      barcode: 'MDL-1-S',
      found: true,
      matchedAs: 'VARIANT',
      rowBarcode: 'MDL-1',
      quantity: 14,
      priceWithVat: 249.9,
      priceWithoutVat: null,
      active: true,
      variantCount: 2,
      variantsWithCodeAndStock: 2,
      variantsWithPrice: 2,
      variantQuantity: 4,
      variantPrice: 0
    }
    expect(sampleLine(sample)).toBe("Varyant MDL-1-S: stok 14, KDV'li fiyat 249,9, kodu ve stoğu olan varyant 2/2, varyant stoğu 4, varyant fiyatı 0")
    expect(sampleLine({ ...sample, kind: 'MODEL', found: false })).toBe('Model MDL-1-S: yanıtta yok')
  })

  it('is for the owner and administrators only', () => {
    expect(canRunPttAvmRestProbe('OWNER')).toBe(true)
    expect(canRunPttAvmRestProbe('administrator')).toBe(true)
    expect(canRunPttAvmRestProbe('OPERATOR')).toBe(false)
    expect(canRunPttAvmRestProbe(null)).toBe(false)
  })
})

describe('PttAvmRestProbeButton', () => {
  let container: HTMLDivElement
  let root: Root
  beforeEach(() => { state.calls = []; container = document.createElement('div'); document.body.appendChild(container) })
  afterEach(() => { act(() => root.unmount()); container.remove(); document.body.innerHTML = '' })

  async function render(role: string) {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    client.setQueryData(queryKeys.me(), { role })
    root = createRoot(container)
    await act(async () => { root.render(<QueryClientProvider client={client}><PttAvmRestProbeButton connectionId="c1" /></QueryClientProvider>) })
  }

  it('posts the probe once and shows the verdict, the attempt and where the result is kept', async () => {
    await render('OWNER')
    const button = container.querySelector('button')!
    expect(button.textContent).toBe('REST Okumasını Dene')
    await act(async () => { button.click() })
    expect(state.calls).toEqual([{ path: '/connections/c1/pttavm-rest-probe', method: 'POST' }])
    const text = document.body.textContent ?? ''
    expect(text).toContain('Kimlik reddedildi')
    expect(text).toContain('A1 · Belgelenen başlıklar · integration-api.pttavm.com/api/v1/products/get-by-barcodes · HTTP 401')
    expect(text).toContain('Örnek barkodlar: model MDL-1, varyant MDL-1-S')
    expect(text).toContain('PTTAVM_REST_PROBE')
  })

  it('is not shown to other roles', async () => {
    await render('OPERATOR')
    expect(container.querySelector('button')).toBeNull()
  })
})
