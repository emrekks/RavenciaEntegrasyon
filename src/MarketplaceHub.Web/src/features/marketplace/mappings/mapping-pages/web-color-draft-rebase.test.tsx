import { act, useMemo, useState } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, expect, it, vi } from 'vitest'

vi.mock('../../../../shared/api', async importOriginal => ({ ...await importOriginal<typeof import('../../../../shared/api')>(), hubApi: vi.fn(async () => null), hubPoll: vi.fn(async () => null) }))

import { cleanup, click, render, until } from '../../../../test/render'
import { valueListQuery, valueMappingsQuery } from '../value-field-queries'
import { valueDraftOperations, type ValueDraft } from '../value-drafts'
import { ValueDraftContext, type CatalogMapping, type LocalAttribute, type ReferenceData, type ReferenceItem } from './mapping-shared'
import { WebColorMappingCard } from './ValueMappingEditors'

afterEach(cleanup)

const drafts = new Map<string, ValueDraft>()
function Window({ client }: { client: QueryClient }) {
  const [, redraw] = useState(0)
  const store = useMemo(() => ({
    generation: 0, drafts,
    put: (draft: ValueDraft) => { drafts.set(draft.valueScope, draft); redraw(count => count + 1) },
    drop: (scope: string) => { if (drafts.delete(scope)) redraw(count => count + 1) }
  }), [])
  const color = { id: 'renk', name: 'Renk', isActive: true, values: ['Ekru', 'Siyah', 'Lacivert'].map(value => ({ id: value, value, isActive: true })) } as unknown as LocalAttribute
  const mapping = { localId: 'renk', externalId: '348', version: 1 } as unknown as CatalogMapping
  return <QueryClientProvider client={client}><MemoryRouter><ValueDraftContext.Provider value={store as never}>
    <WebColorMappingCard connectionId="c" categoryScope="598" snapshotId="s1" localAttribute={color} localAttributes={[]} categoryOptionIds={new Set()} remoteAttribute={{ externalId: '348', name: 'Web Color' } as unknown as ReferenceItem} existingMapping={mapping} existingMappings={[mapping]} onNotice={() => undefined} />
  </ValueDraftContext.Provider></MemoryRouter></QueryClientProvider>
}

// Scan of 1 Jan 2027: with one Web Color choice open, "Tüm Değerleri Eşle" (or another window) saved more colours; the window's Kaydet then
// read those as removed by hand and deleted them.
it('keeps the colours saved meanwhile when an open Web Color choice is saved', async () => {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity } } })
  const saved = (localId: string, externalId: string) => ({ localId, externalId, version: 1, snapshotId: 's1' }) as unknown as CatalogMapping
  const list = valueListQuery<ReferenceData>('c', '598', '348').queryKey; const mappings = valueMappingsQuery<CatalogMapping[]>('c', '598/348').queryKey
  client.setQueryData(list, { snapshotId: 's1', items: [{ externalId: '1', name: 'Bej', isActive: true }, { externalId: '2', name: 'Siyah', isActive: true }] } as unknown as ReferenceData)
  client.setQueryData(mappings, [saved('Siyah', '2')])
  render(<Window client={client} />)
  const box = (name: string) => [...document.querySelectorAll<HTMLLabelElement>('.web-color-panel-value')].find(label => label.textContent === name)!.querySelector('input')!
  // Bej is the chosen Web Color: Lacivert is ticked under it, unsaved.
  click(box('Lacivert'))
  expect(drafts.get('598/348')?.selections).toEqual({ 1: ['Lacivert'], 2: ['Siyah'] })

  await act(async () => { client.setQueryData(mappings, [saved('Siyah', '2'), saved('Ekru', '1')]) })
  await until(() => drafts.get('598/348')?.saved.length === 2, 'the pair saved meanwhile')

  const draft = drafts.get('598/348')!
  expect(valueDraftOperations(draft).map(item => `${item.kind}:${item.localId}:${item.externalId}`)).toEqual(['PUT:Lacivert:1'])
})
