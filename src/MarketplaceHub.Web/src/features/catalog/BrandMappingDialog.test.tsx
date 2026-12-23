import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { ApiRequestError } from '../../shared/api'
import { BrandMappingDialog } from './BrandMappingDialog'

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

const api = vi.hoisted(() => ({ listError: null as unknown }))
vi.mock('../../shared/api', async importOriginal => ({
  ...await importOriginal<typeof import('../../shared/api')>(),
  hubApi: vi.fn(async (path: string) => {
    if (path.includes('/reference-data/brands/summary')) throw api.listError
    return path.startsWith('/catalog/brands/') ? { id: 'b1', name: 'Ravencia' } : null
  })
}))

let root: Root | undefined
afterEach(() => {
  act(() => root?.unmount())
  document.body.innerHTML = ''
})

async function stateText(error: unknown) {
  api.listError = error
  const host = document.body.appendChild(document.createElement('div'))
  root = createRoot(host)
  await act(async () => root!.render(<QueryClientProvider client={new QueryClient()}><BrandMappingDialog connectionId="c1" platformName="Trendyol" brandId="b1" onClose={vi.fn()} onSaved={vi.fn()} /></QueryClientProvider>))
  await act(async () => { await new Promise(resolve => setTimeout(resolve, 0)) })
  return document.querySelector('.missing-value-mapping-state.is-error')?.textContent
}

describe('BrandMappingDialog list read errors', () => {
  it('says the list was never fetched only when the server says so', async () => {
    expect(await stateText(new ApiRequestError('Liste yok.', 422, 'REFERENCE_SNAPSHOT_UNAVAILABLE')))
      .toBe('Trendyol marka listesi henüz alınmamış. Eşleştirmeler sayfasının Marka Eşleme sekmesinden listeyi yenileyin.')
  })

  it('says a failed read is a failed read', async () => {
    expect(await stateText(new ApiRequestError('Sunucu hatası.', 503, 'REFERENCE_LIST_UNAVAILABLE')))
      .toBe('Trendyol marka listesi okunamadı; birkaç dakika sonra pencereyi yeniden açın.')
  })
})
