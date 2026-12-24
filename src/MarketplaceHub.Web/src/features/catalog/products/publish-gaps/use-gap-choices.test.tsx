import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { act } from 'react'
import { afterEach, expect, it, vi } from 'vitest'
import { cleanup, render } from '../../../../test/render'
import { noGaps } from './collect-gaps'
import type { ConnectionGap, FieldMappingGap } from './gap-types'
import { useGapChoices, type GapWork } from './use-gap-choices'

afterEach(cleanup)

const brand = (connectionId: string, brandId: string): ConnectionGap => ({ kind: 'connection', key: `refusal:${connectionId}:${brandId}`, connectionId, title: 'Marka Eşlemesi', detail: '', brandId, models: [] })
const field = (connectionId: string): FieldMappingGap => ({ kind: 'field', key: `field:${connectionId}`, connectionId, categoryId: 'bluz', categoryName: 'Bluz', fieldName: 'Yaka', stale: false, detail: '', models: [], issues: [] })

// L44-6: five brands a store lacks are five rows, and its check is one.
it('checks a store with several connection gaps once, and no category of it besides', async () => {
  const readiness = { byConnection: new Map(), recheck: vi.fn(async () => undefined), recheckStore: vi.fn(async () => undefined), recheckProducts: vi.fn(async () => undefined) }
  let work: GapWork
  function Probe() { work = useGapChoices(noGaps, readiness); return null }
  render(<QueryClientProvider client={new QueryClient()}><Probe /></QueryClientProvider>)
  await act(() => work.recheckListed({ ...noGaps, connections: [brand('ty', 'b1'), brand('ty', 'b2'), brand('ty', 'b3')], fields: [field('ty'), field('hb')] }))
  expect(readiness.recheckStore.mock.calls).toEqual([['ty']])
  expect(readiness.recheck.mock.calls).toEqual([[[{ connectionId: 'hb', categoryIds: ['bluz'] }]]])
})
