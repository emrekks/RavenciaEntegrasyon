import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, expect, it, vi } from 'vitest'
import { byText, cleanup, click, render, type, waitFor } from '../../../test/render'

const server = vi.hoisted(() => ({ fails: false }))
vi.mock('../../../shared/api', async importOriginal => ({
  ...await importOriginal<typeof import('../../../shared/api')>(),
  hubApi: vi.fn(async (path: string) => {
    if (!path.endsWith('/generate')) return { sizes: ['S'], measurements: null, aiReady: true, aiIssue: null, lastGeneratedUrl: null }
    if (server.fails) throw Object.assign(new Error('Yapay zekâ bakiyesi yetersiz.'), { status: 422, code: 'AI_X' })
    return { url: '/ilk.png', fileAssetId: 'a', inputTokens: null, outputTokens: null, costUsd: null }
  })
}))

import { SizeChartDialog } from './SizeChartDialog'

afterEach(cleanup)

it('keeps the picture already drawn usable when drawing it again fails', async () => {
  const onUse = vi.fn()
  render(<QueryClientProvider client={new QueryClient()}><SizeChartDialog productId="p1" sizes={['S']} onClose={() => {}} onUse={onUse} /></QueryClientProvider>)
  await waitFor(() => document.querySelector('.size-chart-table input'))
  for (const box of document.querySelectorAll<HTMLInputElement>('.size-chart-table input')) type(box, '60')
  click(byText(document.body, 'button', 'Oluştur'))
  await waitFor(() => document.querySelector('.size-chart-preview img'))
  server.fails = true
  click(byText(document.body, 'button', 'Yeniden Oluştur'))
  await waitFor(() => document.querySelector('.size-chart-error'))
  expect(document.querySelector('.size-chart-error')?.textContent).toContain('bakiyesi yetersiz')
  expect(document.querySelector('.size-chart-preview img')?.getAttribute('src')).toBe('/ilk.png')
  click(byText(document.body, 'button', 'Kullan'))
  expect(onUse).toHaveBeenCalledWith('/ilk.png')
})
