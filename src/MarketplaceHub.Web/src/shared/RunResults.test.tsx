import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { RunResults } from './RunResults'
import { hubPoll } from './api'

vi.mock('./api', async load => ({ ...await load<typeof import('./api')>(), hubPoll: vi.fn() }))
;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

let root: Root | undefined
let host: HTMLDivElement
afterEach(() => { act(() => root?.unmount()); host.remove(); vi.clearAllMocks() })

async function render(answer: () => Promise<unknown>, onOpen = vi.fn()) {
  vi.mocked(hubPoll).mockImplementation(answer as typeof hubPoll)
  host = document.createElement('div'); document.body.append(host)
  root = createRoot(host)
  await act(async () => root?.render(<QueryClientProvider client={new QueryClient()}><RunResults runId="run-fixture-1" onOpen={onOpen} fallback={<p>kayıtlı liste</p>} /></QueryClientProvider>))
  await vi.waitFor(() => expect(host.textContent).not.toContain('yükleniyor'))
  return onOpen
}
const items = Array.from({ length: 16 }, (_, index) => ({ id: `i${index}`, subjectId: `s${index}`, label: `104000000${10 + index}`, platformCode: 'TRENDYOL', status: index === 12 ? 'FAILED' : 'SUCCEEDED', jobId: `j${index}`,
  invoice: { outcome: index === 12 ? 'NOT_ISSUED' : 'DELIVERED', settledLater: false, deliveryOnly: false, amount: 100, currency: 'TRY', reason: index === 12 ? 'Fatura kesilmedi.' : null } }))
const press = (find: (button: HTMLButtonElement) => boolean) => act(() => Array.from(host.querySelectorAll('button')).find(find)?.click())

describe('RunResults', () => {
  it('opens on the first problem, filters by outcome and shows them all on a press', async () => {
    const onOpen = await render(async () => ({ run: { id: 'r', kind: 'INVOICE_ISSUE' }, items }))
    expect(Array.from(host.querySelectorAll('.rv-run-tabs button')).map(button => button.textContent)).toEqual(['Tümü16', 'Başarısız1', 'Başarılı15'])
    expect(host.querySelectorAll('.rv-run-rows > li')).toHaveLength(10)
    expect(host.querySelector('li.is-open')?.textContent).toContain('#10400000022')
    press(button => button.textContent === 'İşe Git')
    expect(onOpen).toHaveBeenCalledWith('/jobs?ara=j12')
    press(button => button.textContent === 'Hepsini Göster (16)')
    expect(host.querySelectorAll('.rv-run-rows > li')).toHaveLength(16)
    press(button => button.textContent === 'Başarılı15')
    expect(host.textContent).not.toContain('#10400000022')
    expect(host.querySelectorAll('.rv-run-rows > li')).toHaveLength(10)
  })

  it('falls back to what the notice keeps when the run is gone', async () => {
    await render(async () => { throw new Error('404') })
    expect(host.textContent).toBe('kayıtlı liste')
  })
})
